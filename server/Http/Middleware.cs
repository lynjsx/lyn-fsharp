namespace LynServer.Http;

public delegate LynResponse LynMiddleware(LynRequest req, Func<LynRequest, LynResponse> next);

public interface ILynMiddleware
{
    LynResponse Handle(LynRequest req, Func<LynRequest, LynResponse> next);
}

/// <summary>
/// Configurable CORS middleware for JSON APIs and cross-origin clients.
/// </summary>
public sealed class CorsMiddleware : ILynMiddleware
{
    public HashSet<string> AllowedOrigins { get; }
    public string AllowedMethods { get; set; } = "GET, POST, PUT, PATCH, DELETE, OPTIONS";
    public string AllowedHeaders { get; set; } = "Content-Type, Authorization, X-Lyn-Rpc, X-Requested-With";
    public bool AllowCredentials { get; set; }
    public int MaxAgeSeconds { get; set; } = 600;

    public CorsMiddleware(params string[] origins)
    {
        AllowedOrigins = origins is { Length: > 0 }
            ? new HashSet<string>(origins, StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "*" };
    }

    public LynResponse Handle(LynRequest req, Func<LynRequest, LynResponse> next)
    {
        string? origin = req.Header("origin");
        bool wildcard = AllowedOrigins.Contains("*") && !AllowCredentials;
        string? allowOrigin = wildcard ? "*" : (origin is not null && AllowedOrigins.Contains(origin) ? origin : null);

        if (req.Method == "OPTIONS" && origin is not null)
        {
            var preflight = LynResponse.Text("", 204);
            if (!wildcard) AddVary(preflight, "Origin");
            ApplyHeaders(preflight, allowOrigin);
            return preflight;
        }

        var res = next(req);
        // Also when this origin gets no CORS headers: a cache must not hand that answer to an allowed one
        if (!wildcard) AddVary(res, "Origin");
        if (allowOrigin is not null) ApplyHeaders(res, allowOrigin);
        return res;
    }

    private void ApplyHeaders(LynResponse res, string? allowOrigin)
    {
        if (allowOrigin is null) return;
        res.WithHeader("Access-Control-Allow-Origin", allowOrigin);
        res.WithHeader("Access-Control-Allow-Methods", AllowedMethods);
        res.WithHeader("Access-Control-Allow-Headers", AllowedHeaders);
        res.WithHeader("Access-Control-Max-Age", MaxAgeSeconds.ToString());
        if (AllowCredentials) res.WithHeader("Access-Control-Allow-Credentials", "true");
    }

    private static void AddVary(LynResponse res, string name)
    {
        string? cur = res.Header("Vary");
        if (string.IsNullOrWhiteSpace(cur)) { res.WithHeader("Vary", name); return; }
        if (cur.Split(',').Any(v => v.Trim() == "*" || v.Trim().Equals(name, StringComparison.OrdinalIgnoreCase))) return;
        res.WithHeader("Vary", cur + ", " + name);
    }
}

/// <summary>
/// Configurable HTTP security headers middleware (CSP, HSTS, Permissions-Policy, X-Frame-Options, etc.).
/// </summary>
public sealed class SecurityHeadersMiddleware : ILynMiddleware
{
    public string? ContentSecurityPolicy { get; set; }
    public string FrameOptions { get; set; } = "SAMEORIGIN";
    public string ReferrerPolicy { get; set; } = "strict-origin-when-cross-origin";
    public string? StrictTransportSecurity { get; set; }
    public string PermissionsPolicy { get; set; } = "geolocation=(), camera=(), microphone=()";

    public LynResponse Handle(LynRequest req, Func<LynRequest, LynResponse> next)
    {
        var res = next(req);
        res.HeaderIfAbsent("X-Content-Type-Options", "nosniff");
        res.HeaderIfAbsent("X-Frame-Options", FrameOptions);
        res.HeaderIfAbsent("Referrer-Policy", ReferrerPolicy);
        res.HeaderIfAbsent("Permissions-Policy", PermissionsPolicy);
        if (!string.IsNullOrEmpty(ContentSecurityPolicy))
            res.HeaderIfAbsent("Content-Security-Policy", ContentSecurityPolicy);
        // HSTS means nothing over plain HTTP (browsers ignore it there): only on HTTPS, as seen directly or from a
        // trusted proxy's X-Forwarded-Proto (lyn.json "trusted_proxies")
        if (!string.IsNullOrEmpty(StrictTransportSecurity) && req.IsHttps)
            res.HeaderIfAbsent("Strict-Transport-Security", StrictTransportSecurity);
        return res;
    }
}
