using System.Collections.Concurrent;
using System.Text;
using LynServer.Auth;
using LynServer.Env;
using LynServer.Http;
using LynServer.Json;

namespace LynServer.Service;

/// <summary>
/// Microservices RPC mesh client &amp; verifier supporting HMAC-SHA256 V2 signatures with replay protection,
/// multi-replica round-robin load balancing, automatic failover, and LYN_SERVICE / LYN_SPLIT_SERVICES wiring.
/// </summary>
public static class LynService
{
    public sealed class Target
    {
        public List<string> BaseUrls { get; }
        public string? Secret { get; }
        public string RpcPath { get; }
        private int _rr;

        public Target(List<string> baseUrls, string? secret, string rpcPath)
        {
            BaseUrls = baseUrls;
            Secret = secret;
            RpcPath = rpcPath;
        }

        public List<string> OrderedUrls()
        {
            if (BaseUrls.Count <= 1) return BaseUrls;
            int start = Math.Abs(Interlocked.Increment(ref _rr)) % BaseUrls.Count;
            var ordered = new List<string>(BaseUrls.Count);
            for (int i = 0; i < BaseUrls.Count; i++)
                ordered.Add(BaseUrls[(start + i) % BaseUrls.Count]);
            return ordered;
        }
    }

    /// <summary>Header carrying the V3 signature (timestamp, method, path and body).</summary>
    public const string HeaderV3 = "X-Lyn-Service-Sig-V3";

    private const int TimeoutSeconds = 10;

    // No redirects: a signed call must never be forwarded somewhere else with its headers
    private static readonly HttpClient Http = LynServer.Util.OutboundHttp.Create(TimeSpan.FromSeconds(TimeoutSeconds));
    private static readonly ConcurrentDictionary<string, Target> Registry = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, long> Seen = new(StringComparer.Ordinal);
    private const int MaxSeen = 100_000;

    public static void RegisterService(string name, string baseUrlOrCsv, string? secret = null, string rpcPath = "/_lyn/rpc")
    {
        var urls = baseUrlOrCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(u => u.TrimEnd('/'))
            .ToList();
        Registry[name] = new Target(urls, secret ?? ServiceSecret(), rpcPath);
    }

    public static bool HasService(string name) => Registry.ContainsKey(name);

    public static bool IsLocalService(string name)
    {
        string? local = LynEnv.Get("LYN_SERVICE");
        return !string.IsNullOrEmpty(local) && local.Equals(name, StringComparison.OrdinalIgnoreCase);
    }

    public static string? ServiceSecret()
    {
        string? s = LynEnv.Get("LYN_SERVICE_SECRET");
        return string.IsNullOrEmpty(s) ? null : s;
    }

    public static Dictionary<string, string> Services() =>
        Registry.ToDictionary(kv => kv.Key, kv => string.Join(",", kv.Value.BaseUrls), StringComparer.Ordinal);

    /// <summary>This node's own name in the mesh: LYN_SERVICE, or "app".</summary>
    public static string SelfName() => LynEnv.Get("LYN_SERVICE")?.Trim() is { Length: > 0 } name ? name : "app";

    /// <summary>The registered services as Studio lists them, by name; never their secrets.</summary>
    internal static List<(string Name, List<string> Urls, bool Signed, int TimeoutSeconds)> Describe() =>
        Registry.OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => (kv.Key, kv.Value.BaseUrls.Select(u => u + kv.Value.RpcPath).ToList(), !string.IsNullOrEmpty(kv.Value.Secret), TimeoutSeconds))
            .ToList();

    public static string Sign(string body, string secret) => LynAuth.HmacHex(body, secret);

    public static bool VerifySignature(string body, string? providedSig, string? secret) =>
        !string.IsNullOrEmpty(providedSig) && !string.IsNullOrEmpty(secret)
        && LynAuth.SecureCompare(providedSig, Sign(body, secret));

    public static string SignV2(string timestamp, string body, string secret) =>
        LynAuth.HmacHex($"{timestamp}.{body}", secret);

    /// <summary>
    /// V3 signature: HMAC over "&lt;unix-seconds&gt;.&lt;METHOD&gt;.&lt;path&gt;.&lt;body&gt;" (the same format as lyn-java), so a
    /// captured call can't be replayed later, sent to another path or re-sent with another method. The path is the
    /// receiver's RPC path (e.g. /_lyn/rpc), so a proxy prefix in the caller's base URL doesn't change it.
    /// </summary>
    public static string SignV3(string timestamp, string method, string path, string body, string secret) =>
        LynAuth.HmacHex($"{timestamp}.{method.ToUpperInvariant()}.{path}.{body}", secret);

    /// <summary>
    /// Verifies a service request: X-Lyn-Service-Sig-V3 (or, when <paramref name="allowV2"/> and no V3 header is
    /// sent, the older X-Lyn-Service-Sig-V2) over X-Lyn-Service-Ts, with the timestamp within
    /// <paramref name="maxSkewSeconds"/> of now and each signature accepted once. Service-only nodes pass
    /// allowV2: false. The body-only legacy header is never accepted here.
    /// </summary>
    public static bool VerifyRequest(LynRequest? req, string? secret, long maxSkewSeconds = 300, bool allowV2 = true)
    {
        if (req is null || string.IsNullOrEmpty(secret)) return false;
        if (req.ServiceVerified.HasValue) return req.ServiceVerified.Value;
        bool ok = CheckSigned(req, secret, maxSkewSeconds, allowV2);
        req.ServiceVerified = ok;
        return ok;
    }

    private static bool CheckSigned(LynRequest req, string secret, long maxSkewSeconds, bool allowV2)
    {
        string? ts = req.Header("x-lyn-service-ts");
        string? sig = req.Header("x-lyn-service-sig-v3");
        bool v3 = !string.IsNullOrEmpty(sig);
        if (!v3 && allowV2) sig = req.Header("x-lyn-service-sig-v2");
        if (string.IsNullOrEmpty(ts) || string.IsNullOrEmpty(sig)) return false;
        if (!long.TryParse(ts.Trim(), out long t)) return false;

        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        long skew = Math.Max(1, maxSkewSeconds);
        if (Math.Abs(now - t) > skew) return false;
        string expected = v3
            ? SignV3(ts.Trim(), req.Method, req.Path, req.RawBody(), secret)
            : SignV2(ts.Trim(), req.RawBody(), secret);
        if (!LynAuth.SecureCompare(sig, expected)) return false;

        if (Seen.Count > MaxSeen)
        {
            foreach (var kv in Seen)
                if (kv.Value < now) Seen.TryRemove(kv.Key, out _);
        }
        if (Seen.Count > MaxSeen) return false;
        string nonce = sig.ToLowerInvariant();
        // With a shared cache store a signature counts once for all processes, not once for each
        return Seen.TryAdd(nonce, t + skew)
            && Cache.SharedCounters.Claim("lyn:service-sig:" + nonce, (int)Math.Clamp(t + skew - now + 1, 1, int.MaxValue));
    }

    public static object? Call(string serviceName, string fnName, List<object?>? args = null)
    {
        if (!Registry.TryGetValue(serviceName, out var target) || target.BaseUrls.Count == 0)
            throw new ArgumentException($"Unknown Lyn service '{serviceName}'");

        string body = LynJson.Stringify(new Dictionary<string, object?>
        {
            ["fn"] = fnName,
            ["args"] = args ?? new List<object?>(),
            // Each signature is accepted once, and the time in it is in seconds: without this, the same call made twice
            // within a second would be refused as a replay
            ["nonce"] = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)).ToLowerInvariant()
        });

        Exception? lastError = null;
        foreach (string baseUrl in target.OrderedUrls())
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, baseUrl + target.RpcPath);
                req.Headers.TryAddWithoutValidation("Accept", "application/json");
                req.Headers.TryAddWithoutValidation("X-Lyn-Rpc", "1");
                if (!string.IsNullOrEmpty(target.Secret))
                {
                    string ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
                    req.Headers.TryAddWithoutValidation("X-Lyn-Service-Sig", Sign(body, target.Secret));
                    req.Headers.TryAddWithoutValidation("X-Lyn-Service-Ts", ts);
                    req.Headers.TryAddWithoutValidation("X-Lyn-Service-Sig-V2", SignV2(ts, body, target.Secret)); // older receivers
                    req.Headers.TryAddWithoutValidation(HeaderV3, SignV3(ts, "POST", target.RpcPath, body, target.Secret));
                }
                req.Content = new StringContent(body, Encoding.UTF8, "application/json");

                using var res = Http.Send(req);
                string resText = res.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                var parsed = LynJson.ParseObject(resText);
                if (!res.IsSuccessStatusCode || Equals(parsed.GetValueOrDefault("ok"), false))
                {
                    string err = parsed.GetValueOrDefault("error")?.ToString() ?? $"Service RPC failed ({(int)res.StatusCode})";
                    throw new LynErrors.HttpError(err, (int)res.StatusCode);
                }
                return parsed.GetValueOrDefault("result");
            }
            catch (LynErrors.HttpError) { throw; }
            catch (Exception ex) { lastError = ex; }
        }
        throw new LynErrors.HttpError($"Service '{serviceName}' unavailable: {lastError?.Message}", 503);
    }

    public static void Reset()
    {
        Registry.Clear();
        Seen.Clear();
    }
}
