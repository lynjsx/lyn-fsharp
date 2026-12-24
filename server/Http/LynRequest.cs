using System.Text;
using LynServer.Json;

namespace LynServer.Http;

/// <summary>
/// Framework-agnostic HTTP request supporting query params, headers, cookies, JSON, URL-encoded forms, and RFC 7578 multipart uploads.
/// </summary>
public sealed class LynRequest
{
    public string Method { get; }
    public string Path { get; }
    public string QueryString { get; }
    public Dictionary<string, string> Headers { get; }
    public byte[] RawBytes { get; }
    public string RemoteAddr { get; set; }

    /// <summary>
    /// The client's address: the socket peer, or with a trusted proxy in front (lyn.json "trusted_proxies" /
    /// LYN_TRUSTED_PROXIES) the address that proxy reports in X-Forwarded-For. Rate limits key on this.
    /// RemoteAddr stays the one that connected.
    /// </summary>
    public string ClientIp
    {
        get => _clientIp ?? RemoteAddr;
        set => _clientIp = value;
    }

    /// <summary>
    /// The address that connected, whatever RemoteAddr and ClientIp are set to later: Studio and the other tools for the
    /// developer at this computer start from this one (LocalVisitor). "unknown" when there is none.
    /// </summary>
    internal string PeerAddr { get; set; }

    /// <summary>True when the request came over HTTPS: set by the host (ASP.NET Core), or from
    /// X-Forwarded-Proto: https sent by a trusted proxy.</summary>
    public bool IsHttps { get; set; }
    public Dictionary<string, string> RouteParams { get; set; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Who is signed in: set by the app's own middleware (LynApp.SessionMiddleware). While the developer acts as another
    /// user (Studio's "sign in as"), that user.
    /// </summary>
    public object? User
    {
        get => Impersonated ?? OwnUser;
        set => OwnUser = value;
    }

    /// <summary>The user the browser itself is signed in as, also while Studio's "sign in as" is on.</summary>
    internal object? OwnUser { get; private set; }

    /// <summary>The account Studio's "sign in as" chose for this browser.</summary>
    internal Dictionary<string, object?>? Impersonated { get; set; }

    /// <summary>What Studio's profiler records about this request; null while it records nothing.</summary>
    internal Studio.Profiler.Details? Trace { get; set; }

    public bool? ServiceVerified { get; set; }

    /// <summary>Set by DevServer when Content-Length is over the limit and the body was not read (answered 413).</summary>
    internal bool DeclaredBodyTooLarge { get; set; }

    /// <summary>The developer at this computer asks, in development: pages load hot reload for them (LynApp sets it).</summary>
    internal bool HotReload { get; set; }

    private Dictionary<string, string>? _query;
    private Dictionary<string, string>? _cookies;
    private Dictionary<string, object?>? _jsonMap;
    private Dictionary<string, string>? _formFields;
    private Dictionary<string, UploadedFile>? _files;
    private bool _multipartParsed;
    private string? _clientIp;

    /// <summary>Most multipart parts (fields + files) one request may carry (413 beyond it).</summary>
    public const int MaxMultipartParts = 1000;

    /// <summary>Most fields an application/x-www-form-urlencoded body may carry (413 beyond it).</summary>
    public const int MaxFormFields = 10_000;

    // RFC 2046: a boundary is at most 70 characters. A longer one only makes the search expensive.
    private const int MaxBoundaryLength = 70;
    private const int MaxPartHeaderBytes = 16 * 1024;

    /// <param name="remoteAddr">The address that connected. A server that passes requests on to LynApp must give it: the
    /// default is for requests made in this process (tests), and null or "" means nobody knows it, which isn't local.</param>
    public LynRequest(
        string method,
        string path,
        string? queryString = null,
        Dictionary<string, string>? headers = null,
        byte[]? rawBytes = null,
        string remoteAddr = "127.0.0.1",
        object? user = null)
    {
        Method = (method ?? "GET").Trim().ToUpperInvariant();
        string rawPath = path ?? "/";
        int qIdx = rawPath.IndexOf('?');
        if (qIdx >= 0)
        {
            Path = rawPath[..qIdx];
            QueryString = queryString ?? rawPath[(qIdx + 1)..];
        }
        else
        {
            Path = rawPath;
            QueryString = queryString ?? "";
        }
        if (Path.Length == 0) Path = "/";

        Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (headers is not null)
        {
            foreach (var kv in headers) Headers[kv.Key] = kv.Value;
        }
        RawBytes = rawBytes ?? Array.Empty<byte>();
        RemoteAddr = PeerAddr = string.IsNullOrWhiteSpace(remoteAddr) ? "unknown" : remoteAddr;
        User = user;
    }

    public string RawBody() => Encoding.UTF8.GetString(RawBytes);

    public string? Header(string name) => Headers.TryGetValue(name, out string? v) ? v : null;

    public Dictionary<string, string> Query()
    {
        if (_query is not null) return _query;
        _query = ParseUrlEncoded(QueryString);
        return _query;
    }

    public string? Query(string name) => Query().TryGetValue(name, out string? v) ? v : null;

    /// <summary>
    /// Every value of a query key, in order: ?tag=a&amp;tag=b gives ["a", "b"] (Query() keeps the last one). Empty
    /// when the key isn't there.
    /// </summary>
    public List<string> QueryAll(string name)
    {
        var values = new List<string>();
        if (string.IsNullOrEmpty(QueryString)) return values;
        foreach (string pair in QueryString.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = pair.IndexOf('=');
            string key = DecodeQueryPart(eq < 0 ? pair : pair[..eq]);
            if (key == name || key == name + "[]") values.Add(eq < 0 ? "" : DecodeQueryPart(pair[(eq + 1)..]));
        }
        return values;
    }

    private static string DecodeQueryPart(string s) => Uri.UnescapeDataString(s.Replace('+', ' '));

    public Dictionary<string, string> Cookies()
    {
        if (_cookies is not null) return _cookies;
        _cookies = new Dictionary<string, string>(StringComparer.Ordinal);
        string? hdr = Header("cookie");
        if (!string.IsNullOrEmpty(hdr))
        {
            foreach (string part in hdr.Split(';'))
            {
                int eq = part.IndexOf('=');
                // The first of two cookies with one name wins: browsers send the more specific one first, so a
                // cookie planted later in the header (another path, a sibling subdomain) can't replace it
                if (eq > 0)
                    _cookies.TryAdd(part[..eq].Trim(), part[(eq + 1)..].Trim());
            }
        }
        return _cookies;
    }

    public string? Cookie(string name) => Cookies().TryGetValue(name, out string? v) ? v : null;

    /// <summary>The deepest JSON body (objects and arrays inside each other) a request may send.</summary>
    public const int MaxJsonDepth = 64;

    /// <summary>
    /// The JSON body as a map. An empty body, or a form or multipart body, is an empty map. A body that is sent as
    /// JSON (a JSON content type, or text starting with { or [) and isn't valid JSON, is nested deeper than
    /// MaxJsonDepth, holds a number out of range or isn't an object throws HttpError 400, which answers the request
    /// with that status.
    /// </summary>
    public Dictionary<string, object?> JsonMap()
    {
        if (_jsonMap is not null) return _jsonMap;
        string body = RawBody().TrimStart('\uFEFF').Trim();
        string ct = Header("content-type") ?? "";
        bool jsonType = ct.Contains("json", StringComparison.OrdinalIgnoreCase);
        bool formType = ct.Contains("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase)
            || ct.Contains("multipart/form-data", StringComparison.OrdinalIgnoreCase);
        if (body.Length == 0 || formType || (!jsonType && !body.StartsWith('{') && !body.StartsWith('[')))
        {
            _jsonMap = new Dictionary<string, object?>(StringComparer.Ordinal);
            return _jsonMap;
        }
        object? parsed;
        try { parsed = LynJson.Parse(body); }
        catch (System.Text.Json.JsonException ex)
        {
            if (ex.Message.Contains("maximum configured depth", StringComparison.OrdinalIgnoreCase))
                throw new LynErrors.HttpError($"JSON body nested deeper than {MaxJsonDepth} levels", 400);
            throw new LynErrors.HttpError(
                $"Invalid JSON body (line {(ex.LineNumber ?? 0) + 1}, byte {(ex.BytePositionInLine ?? 0) + 1})", 400);
        }
        if (parsed is not Dictionary<string, object?> map)
            throw new LynErrors.HttpError("JSON body must be an object", 400);
        // 1e999 parses as Infinity, which passes most checks of an amount
        if (!AllFinite(map))
            throw new LynErrors.HttpError("Number out of range in the JSON body", 400);
        _jsonMap = map;
        return _jsonMap;
    }

    private static bool AllFinite(object? v) => v switch
    {
        double d => double.IsFinite(d),
        Dictionary<string, object?> m => m.Values.All(AllFinite),
        List<object?> l => l.TrueForAll(AllFinite),
        _ => true
    };

    public Dictionary<string, string> Form()
    {
        EnsureFormAndMultipart();
        return _formFields!;
    }

    public Dictionary<string, UploadedFile> Files
    {
        get
        {
            EnsureFormAndMultipart();
            return _files!;
        }
    }

    public UploadedFile? File(string name) => Files.TryGetValue(name, out var f) ? f : null;

    private void EnsureFormAndMultipart()
    {
        if (_multipartParsed) return;
        _multipartParsed = true;
        _formFields = new Dictionary<string, string>(StringComparer.Ordinal);
        _files = new Dictionary<string, UploadedFile>(StringComparer.Ordinal);

        string ct = Header("content-type") ?? "";
        if (ct.Contains("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase))
        {
            if (RawBytes.AsSpan().Count((byte)'&') >= MaxFormFields)
                throw new LynErrors.HttpError($"Too many form fields (max {MaxFormFields})", 413);
            _formFields = ParseUrlEncoded(RawBody());
            return;
        }

        if (ct.Contains("multipart/form-data", StringComparison.OrdinalIgnoreCase))
        {
            string? boundary = ExtractBoundary(ct);
            if (boundary is { Length: > MaxBoundaryLength })
                throw new LynErrors.HttpError("Invalid multipart boundary", 400);
            if (!string.IsNullOrEmpty(boundary))
                ParseMultipart(RawBytes, boundary, _formFields, _files);
        }
    }

    private static Dictionary<string, string> ParseUrlEncoded(string raw)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(raw)) return map;
        foreach (string pair in raw.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = pair.IndexOf('=');
            if (eq >= 0)
            {
                string k = Uri.UnescapeDataString(pair[..eq].Replace('+', ' '));
                string v = Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' '));
                map[k] = v;
            }
            else
            {
                map[Uri.UnescapeDataString(pair.Replace('+', ' '))] = "";
            }
        }
        return map;
    }

    private static string? ExtractBoundary(string contentType)
    {
        foreach (string part in contentType.Split(';'))
        {
            string t = part.Trim();
            if (t.StartsWith("boundary=", StringComparison.OrdinalIgnoreCase))
                return t[9..].Trim().Trim('"');
        }
        return null;
    }

    private static void ParseMultipart(
        byte[] body, string boundary,
        Dictionary<string, string> fields,
        Dictionary<string, UploadedFile> files)
    {
        byte[] sep = Encoding.ASCII.GetBytes("--" + boundary);
        byte[] crlfCrlf = { 13, 10, 13, 10 };
        int pos = IndexOfBytes(body, sep, 0);
        if (pos < 0) return;

        int parts = 0;
        while (pos >= 0)
        {
            if (++parts > MaxMultipartParts)
                throw new LynErrors.HttpError($"Too many multipart parts (max {MaxMultipartParts})", 413);
            pos += sep.Length;
            if (pos + 2 <= body.Length && body[pos] == '-' && body[pos + 1] == '-') break;
            if (pos + 2 <= body.Length && body[pos] == 13 && body[pos + 1] == 10) pos += 2;
            else if (pos < body.Length && body[pos] == 10) pos += 1;

            int next = IndexOfBytes(body, sep, pos);
            if (next < 0) break;

            int partEnd = next;
            if (partEnd >= 2 && body[partEnd - 2] == 13 && body[partEnd - 1] == 10) partEnd -= 2;
            else if (partEnd >= 1 && body[partEnd - 1] == 10) partEnd -= 1;

            // Look for the end of the headers inside this part only: searching on to the end of the body for every
            // part without one is quadratic
            int hdrRel = body.AsSpan(pos, Math.Max(0, Math.Min(partEnd - pos, MaxPartHeaderBytes))).IndexOf(crlfCrlf);
            int hdrEnd = hdrRel < 0 ? -1 : pos + hdrRel;
            if (hdrEnd >= 0)
            {
                string hdrText = Encoding.UTF8.GetString(body, pos, hdrEnd - pos);
                int dataStart = hdrEnd + 4;
                int dataLen = Math.Max(0, partEnd - dataStart);

                string? fieldName = null;
                string? fileName = null;
                string partCt = "application/octet-stream";

                foreach (string line in hdrText.Split("\r\n"))
                {
                    int colon = line.IndexOf(':');
                    if (colon <= 0) continue;
                    string hName = line[..colon].Trim();
                    string hVal = line[(colon + 1)..].Trim();
                    if (hName.Equals("Content-Disposition", StringComparison.OrdinalIgnoreCase))
                    {
                        fieldName = ExtractDispParam(hVal, "name");
                        fileName = ExtractDispParam(hVal, "filename");
                    }
                    else if (hName.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
                    {
                        partCt = hVal;
                    }
                }

                if (!string.IsNullOrEmpty(fieldName))
                {
                    byte[] data = new byte[dataLen];
                    Buffer.BlockCopy(body, dataStart, data, 0, dataLen);
                    if (fileName is not null)
                        files[fieldName] = new UploadedFile(fieldName, fileName, partCt, data);
                    else
                        fields[fieldName] = Encoding.UTF8.GetString(data);
                }
            }
            pos = next;
        }
    }

    private static string? ExtractDispParam(string headerVal, string paramName)
    {
        string needle = paramName + "=";
        foreach (string seg in headerVal.Split(';'))
        {
            string t = seg.Trim();
            if (t.StartsWith(needle, StringComparison.OrdinalIgnoreCase))
                return t[needle.Length..].Trim().Trim('"');
        }
        return null;
    }

    private static int IndexOfBytes(byte[] haystack, byte[] needle, int start)
    {
        if (start >= haystack.Length) return -1;
        int at = haystack.AsSpan(start).IndexOf(needle);
        return at < 0 ? -1 : start + at;
    }
}
