using System.Text;
using LynServer.Http;
using LynServer.Json;

namespace LynServer.Testing;

/// <summary>
/// Fluent in-process HTTP / RPC / Multipart / Studio / Admin tester for Lyn F# apps (zero server socket needed).
/// </summary>
public sealed class LynAppTester
{
    public sealed class TestResponse
    {
        public LynResponse Raw { get; }
        public int Status => Raw.Status;
        public string Body => Raw.Body();
        public Dictionary<string, string> Headers => Raw.Headers;

        public TestResponse(LynResponse raw) => Raw = raw;

        public Dictionary<string, object?> Json() => LynJson.ParseObject(Body);
        public List<object?> JsonArray() => LynJson.ParseArray(Body);

        public TestResponse AssertStatus(int expected)
        {
            if (Status != expected)
                throw new InvalidOperationException($"Expected HTTP {expected}, got {Status}. Body: {Body[..Math.Min(Body.Length, 400)]}");
            return this;
        }

        public TestResponse AssertOk() => AssertStatus(200);

        public TestResponse AssertSee(string needle)
        {
            if (!Body.Contains(needle, StringComparison.Ordinal))
                throw new InvalidOperationException($"Expected response body to contain '{needle}'. Body: {Body[..Math.Min(Body.Length, 400)]}");
            return this;
        }

        public TestResponse AssertDontSee(string needle)
        {
            if (Body.Contains(needle, StringComparison.Ordinal))
                throw new InvalidOperationException($"Expected response body NOT to contain '{needle}'.");
            return this;
        }

        public TestResponse AssertHeader(string name, string expectedContains)
        {
            string? val = Raw.Header(name);
            if (val is null || !val.Contains(expectedContains, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Expected header '{name}' to contain '{expectedContains}', got '{val ?? "<missing>"}'");
            return this;
        }
    }

    private readonly LynApp _app;
    private object? _user;
    private readonly Dictionary<string, string> _cookies = new(StringComparer.Ordinal);
    private string _remoteAddr = "127.0.0.1";

    public LynAppTester(LynApp app) => _app = app;

    public LynAppTester ActingAs(object? user) { _user = user; return this; }
    public LynAppTester FromIp(string ip) { _remoteAddr = ip; return this; }
    public LynAppTester WithCookie(string name, string value) { _cookies[name] = value; return this; }

    public TestResponse Send(string method, string path, byte[]? body = null, Dictionary<string, string>? headers = null)
    {
        var hdrs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (_cookies.Count > 0)
            hdrs["Cookie"] = string.Join("; ", _cookies.Select(kv => $"{kv.Key}={kv.Value}"));
        if (headers is not null)
            foreach (var kv in headers) hdrs[kv.Key] = kv.Value;

        var req = new LynRequest(method, path, null, hdrs, body, _remoteAddr, _user);
        var res = _app.Handle(req);
        foreach (string sc in res.SetCookies)
        {
            string first = sc.Split(';')[0];
            int eq = first.IndexOf('=');
            if (eq > 0)
            {
                string cn = first[..eq].Trim();
                string cv = first[(eq + 1)..].Trim();
                if (cv.Length == 0 || sc.Contains("Max-Age=0", StringComparison.OrdinalIgnoreCase)) _cookies.Remove(cn);
                else _cookies[cn] = cv;
            }
        }
        return new TestResponse(res);
    }

    public TestResponse Get(string path, Dictionary<string, string>? headers = null) => Send("GET", path, null, headers);

    public TestResponse PostJson(string path, object payload, Dictionary<string, string>? headers = null)
    {
        var hdrs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Content-Type"] = "application/json", ["Accept"] = "application/json" };
        if (headers is not null) foreach (var kv in headers) hdrs[kv.Key] = kv.Value;
        return Send("POST", path, Encoding.UTF8.GetBytes(LynJson.Stringify(payload)), hdrs);
    }

    public TestResponse DeleteJson(string path, object? payload = null, Dictionary<string, string>? headers = null)
    {
        var hdrs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Content-Type"] = "application/json", ["Accept"] = "application/json" };
        if (headers is not null) foreach (var kv in headers) hdrs[kv.Key] = kv.Value;
        byte[]? body = payload is null ? null : Encoding.UTF8.GetBytes(LynJson.Stringify(payload));
        return Send("DELETE", path, body, hdrs);
    }

    public TestResponse Rpc(string fn, params object?[] args) =>
        PostJson(_app.Config.RpcPath, new Dictionary<string, object?> { ["fn"] = fn, ["args"] = args.ToList() },
            new Dictionary<string, string> { ["X-Lyn-Rpc"] = "1" });

    public TestResponse StudioGet(string subPath) =>
        Get("/_lyn/studio" + subPath, new Dictionary<string, string> { ["X-Lyn-Studio"] = "1" });

    public TestResponse StudioPost(string subPath, object payload) =>
        PostJson("/_lyn/studio" + subPath, payload, new Dictionary<string, string> { ["X-Lyn-Studio"] = "1" });

    public TestResponse AdminGet(string subPath) =>
        Get((_app.AdminPanel?.Prefix ?? "/_lyn/admin") + subPath, new Dictionary<string, string> { ["X-Lyn-Admin"] = "1" });

    public TestResponse AdminPost(string subPath, object payload) =>
        PostJson((_app.AdminPanel?.Prefix ?? "/_lyn/admin") + subPath, payload, new Dictionary<string, string> { ["X-Lyn-Admin"] = "1" });

    public TestResponse AdminDelete(string subPath, object? payload = null) =>
        DeleteJson((_app.AdminPanel?.Prefix ?? "/_lyn/admin") + subPath, payload, new Dictionary<string, string> { ["X-Lyn-Admin"] = "1" });

    public TestResponse PostMultipart(
        string path,
        Dictionary<string, string>? fields = null,
        Dictionary<string, (string FileName, string ContentType, byte[] Content)>? files = null,
        Dictionary<string, string>? headers = null)
    {
        string boundary = "----LynCsBoundary" + Guid.NewGuid().ToString("N")[..10];
        using var ms = new MemoryStream();
        void WriteAscii(string s) { byte[] b = Encoding.UTF8.GetBytes(s); ms.Write(b, 0, b.Length); }

        if (fields is not null)
        {
            foreach (var kv in fields)
            {
                WriteAscii($"--{boundary}\r\nContent-Disposition: form-data; name=\"{kv.Key}\"\r\n\r\n{kv.Value}\r\n");
            }
        }
        if (files is not null)
        {
            foreach (var kv in files)
            {
                WriteAscii($"--{boundary}\r\nContent-Disposition: form-data; name=\"{kv.Key}\"; filename=\"{kv.Value.FileName}\"\r\nContent-Type: {kv.Value.ContentType}\r\n\r\n");
                ms.Write(kv.Value.Content, 0, kv.Value.Content.Length);
                WriteAscii("\r\n");
            }
        }
        WriteAscii($"--{boundary}--\r\n");

        var hdrs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Content-Type"] = $"multipart/form-data; boundary={boundary}"
        };
        if (headers is not null) foreach (var kv in headers) hdrs[kv.Key] = kv.Value;
        return Send("POST", path, ms.ToArray(), hdrs);
    }
}
