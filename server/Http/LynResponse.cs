using System.Text;
using LynServer.Json;

namespace LynServer.Http;

/// <summary>
/// Framework-agnostic HTTP response with JSON/HTML/Text/Redirect helpers, multi-Set-Cookie support, and CRLF header sanitization.
/// </summary>
public sealed class LynResponse
{
    public int Status { get; set; }
    public Dictionary<string, string> Headers { get; }
    public List<string> SetCookies { get; } = new();
    public byte[] BodyBytes { get; set; }
    public Func<Stream, CancellationToken, Task>? StreamHandler { get; set; }

    public LynResponse(int status, Dictionary<string, string>? headers, byte[]? bodyBytes)
    {
        Status = status;
        Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (headers is not null)
        {
            foreach (var kv in headers) Headers[kv.Key] = kv.Value;
        }
        BodyBytes = bodyBytes ?? Array.Empty<byte>();
    }

    public string Body() => Encoding.UTF8.GetString(BodyBytes);

    public string? Header(string name) => Headers.TryGetValue(name, out var v) ? v : null;

    public LynResponse WithHeader(string name, string value)
    {
        Headers[name] = Written(name, value);
        return this;
    }

    public LynResponse HeaderIfAbsent(string name, string value)
    {
        if (!Headers.ContainsKey(name)) Headers[name] = Written(name, value);
        return this;
    }

    public LynResponse WithCookie(string name, string value, int? maxAgeSeconds = null, string path = "/", bool httpOnly = true, bool secure = false, string sameSite = "Lax")
    {
        var sb = new StringBuilder();
        // A ";" in the name, value or path would start an attribute of its own (Domain=, Path=, Max-Age=...)
        if (!IsToken(name)) throw new ArgumentException($"Invalid cookie name '{LogSafe(name)}'", nameof(name));
        sb.Append(name).Append('=').Append(CookiePart(value));
        sb.Append("; Path=").Append(CookiePart(path));
        if (maxAgeSeconds.HasValue) sb.Append("; Max-Age=").Append(maxAgeSeconds.Value);
        if (httpOnly) sb.Append("; HttpOnly");
        if (secure) sb.Append("; Secure");
        if (!string.IsNullOrEmpty(sameSite)) sb.Append("; SameSite=").Append(CookiePart(sameSite));
        SetCookies.Add(sb.ToString());
        return this;
    }

    /// <summary>
    /// Sets an app session cookie the safe way: HttpOnly, SameSite=Lax, a bounded lifetime, and Secure in
    /// production or when the request came over HTTPS. Pair with LynAuth.EncodeSession, and revoke the token
    /// with LynAuth.RevokeToken on logout.
    /// </summary>
    public LynResponse WithSessionCookie(string name, string token, int maxAgeSeconds = 8 * 3600, LynRequest? req = null) =>
        WithCookie(name, token, Math.Max(0, maxAgeSeconds), "/", httpOnly: true, secure: SecureCookieFor(req), sameSite: "Lax");

    /// <summary>Whether a cookie should carry Secure: always in production, and on any HTTPS request.</summary>
    public static bool SecureCookieFor(LynRequest? req) => LynConfig.IsProductionEnv() || req?.IsHttps == true;

    public LynResponse SanitizeHeaders()
    {
        var keys = Headers.Keys.ToList();
        foreach (var k in keys)
        {
            if (IsToken(k)) { Headers[k] = Written(k, Headers[k]); continue; }
            // "X-A: 1\r\nSet-Cookie" as a name would write a header of its own
            Headers.Remove(k);
            Console.Error.WriteLine($"[lyn] response header dropped, invalid name: {LogSafe(k)}");
        }
        for (int i = 0; i < SetCookies.Count; i++) SetCookies[i] = Ascii(SanitizeHeaderValue(SetCookies[i]));
        return this;
    }

    /// <summary>
    /// A header's value as it is sent, in ASCII: any other character is percent-encoded as UTF-8, never cut to one byte (of
    /// "\u010a" that would be a line break, of "\u012f" a slash). An address keeps its control characters too, encoded.
    /// </summary>
    private static string Written(string name, string? value) =>
        Ascii(name.Equals("Location", StringComparison.OrdinalIgnoreCase) ? PlainUrl(value ?? "") : SanitizeHeaderValue(value));

    public static string SanitizeHeaderValue(string? value) =>
        (value ?? "").AsSpan().IndexOfAnyInRange('\0', '\x1f') < 0 && !(value ?? "").Contains('\x7f')
            ? value ?? ""
            : string.Concat((value ?? "").Where(c => c == '\t' || (c >= 0x20 && c != 0x7f)));

    private static string CookiePart(string? value) => SanitizeHeaderValue(value).Replace(";", "%3B");

    /// <summary>An RFC 9110 token: what a header or cookie name may be made of.</summary>
    public static bool IsToken(string? name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        foreach (char c in name)
            if (!char.IsAsciiLetterOrDigit(c) && !"!#$%&'*+-.^_`|~".Contains(c)) return false;
        return true;
    }

    /// <summary>
    /// Text safe to put on one log line: control characters (line breaks, terminal escapes) become \xNN, so request
    /// data can't forge a log entry or drive the terminal showing it.
    /// </summary>
    public static string LogSafe(string? text, int max = 500)
    {
        string s = text ?? "";
        if (s.Length > max) s = s[..max] + "...";
        if (!s.Any(IsLogUnsafe)) return s;
        var sb = new StringBuilder(s.Length + 16);
        foreach (char c in s)
        {
            if (IsLogUnsafe(c)) sb.Append("\\x").Append(((int)c).ToString("x2"));
            else sb.Append(c);
        }
        return sb.ToString();
    }

    private static bool IsLogUnsafe(char c) => char.IsControl(c) || c is '\u2028' or '\u2029';

    /// <summary>
    /// Several lines (an exception with its stack) for the log: each line made safe, and every line after the first
    /// indented with "  | ", so a line break inside an exception message can't start what looks like a new entry.
    /// </summary>
    public static string LogBlock(string? text)
    {
        string[] lines = RedactSecrets(text ?? "").Replace("\r\n", "\n").Split('\n');
        return string.Join("\n", lines.Select((l, i) => (i == 0 ? "" : "  | ") + LogSafe(l, 4000)));
    }

    private static readonly System.Text.RegularExpressions.Regex UrlPasswordRe =
        new(@"([A-Za-z][A-Za-z0-9+.-]{0,30}://[^\s/:@]{0,200}:)[^\s@/]{1,500}@", System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    private static readonly System.Text.RegularExpressions.Regex DsnPasswordRe =
        new(@"\b(password|pwd)\s{0,5}=\s{0,5}[^;\s'""]{1,500}", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>Blanks passwords in URLs (redis://user:pass@host) and connection strings (Password=...;).</summary>
    public static string RedactSecrets(string text) =>
        DsnPasswordRe.Replace(UrlPasswordRe.Replace(text, "$1***@"), "$1=***");

    public static LynResponse Html(string html, int status = 200, Dictionary<string, string>? extraHeaders = null)
    {
        var hdrs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Content-Type"] = "text/html; charset=utf-8"
        };
        if (extraHeaders is not null) foreach (var kv in extraHeaders) hdrs[kv.Key] = kv.Value;
        return new LynResponse(status, hdrs, Encoding.UTF8.GetBytes(html ?? ""));
    }

    public static LynResponse Json(object? data, int status = 200, Dictionary<string, string>? extraHeaders = null)
    {
        var hdrs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Content-Type"] = "application/json; charset=utf-8"
        };
        if (extraHeaders is not null) foreach (var kv in extraHeaders) hdrs[kv.Key] = kv.Value;
        return new LynResponse(status, hdrs, Encoding.UTF8.GetBytes(LynJson.Stringify(data)));
    }

    public static LynResponse Text(string text, int status = 200, Dictionary<string, string>? extraHeaders = null)
    {
        var hdrs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Content-Type"] = "text/plain; charset=utf-8"
        };
        if (extraHeaders is not null) foreach (var kv in extraHeaders) hdrs[kv.Key] = kv.Value;
        return new LynResponse(status, hdrs, Encoding.UTF8.GetBytes(text ?? ""));
    }

    /// <summary>
    /// Sends the browser to <paramref name="location"/>, wherever that is: unlike Page.redirect it doesn't check the site. For
    /// an address that came with the request use <see cref="LynServer.Runtime.Page.SanitizeLocalPath"/> first.
    /// </summary>
    public static LynResponse Redirect(string location, int status = 302)
    {
        return new LynResponse(status, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Location"] = Written("Location", location)
        }, Array.Empty<byte>());
    }

    // Browsers drop tabs and line breaks in a URL and read "\" as "/": "/<tab>/evil.example" and "/\evil.example" would
    // lead away from a path that looked local to the app. Percent-encoded they stay what they are, part of the path.
    private static string PlainUrl(string url) =>
        string.Concat(url.Trim().Select(c => c <= 0x20 || c == 0x7f || (c == '\\' && url.TrimStart().StartsWith('/')) ? "%" + ((int)c).ToString("X2") : c.ToString()));

    private static string Ascii(string text) =>
        text.All(char.IsAscii) ? text : string.Concat(text.EnumerateRunes().Select(r => r.IsAscii ? r.ToString() : Uri.EscapeDataString(r.ToString())));

    public static LynResponse Bytes(byte[] content, string contentType, int status = 200, Dictionary<string, string>? extraHeaders = null)
    {
        var hdrs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Content-Type"] = contentType
        };
        if (extraHeaders is not null) foreach (var kv in extraHeaders) hdrs[kv.Key] = kv.Value;
        return new LynResponse(status, hdrs, content);
    }

    public static LynResponse Stream(string contentType, Func<Stream, CancellationToken, Task> writer, int status = 200, Dictionary<string, string>? extraHeaders = null)
    {
        var res = new LynResponse(status, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Content-Type"] = contentType
        }, Array.Empty<byte>())
        {
            StreamHandler = writer
        };
        if (extraHeaders is not null) foreach (var kv in extraHeaders) res.Headers[kv.Key] = kv.Value;
        return res;
    }
}
