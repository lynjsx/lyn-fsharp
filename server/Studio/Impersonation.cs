using System.Collections.Concurrent;
using LynServer.Auth;
using LynServer.Http;

namespace LynServer.Studio;

/// <summary>
/// Studio's "sign in as": the developer's browser gets a signed cookie, good for an hour, that says whose account to
/// act as. LynApp honours it only while Studio itself may be used, and looks the account up again for each request. It
/// ends with "Stop", and when the app signs somebody in or out.
/// </summary>
internal static class Impersonation
{
    public const string Cookie = "lyn_studio_as";
    private const string Purpose = "studio-impersonation";
    private const int Seconds = 3600;

    /// <summary>Cookies in which the app keeps who is signed in: an answer that sets one ends the impersonation.</summary>
    internal static readonly ConcurrentDictionary<string, bool> SessionCookies = new(StringComparer.Ordinal) { ["lyn_session"] = true };

    /// <summary>The account this browser acts as, or null.</summary>
    public static Dictionary<string, object?>? User(LynRequest req) =>
        req.Cookie(Cookie) is { Length: > 0 } token && LynAuth.VerifyToken(Purpose, token)?.GetValueOrDefault("of") is string id
            ? LynAuth.FindAccount(id) : null;

    public static LynResponse Start(LynRequest req, LynResponse res, string id)
    {
        LynAuth.RevokeToken(req.Cookie(Cookie));
        return res.WithCookie(Cookie, LynAuth.SignToken(Purpose, new() { ["of"] = id }, Seconds), Seconds, httpOnly: true, secure: req.IsHttps, sameSite: "Strict");
    }

    public static LynResponse End(LynRequest req, LynResponse res)
    {
        LynAuth.RevokeToken(req.Cookie(Cookie));
        return res.WithCookie(Cookie, "", 0, httpOnly: true, secure: req.IsHttps, sameSite: "Strict");
    }

    /// <summary>Ends the app's own session of this browser: its tokens are revoked and its cookies removed.</summary>
    public static void SignOut(LynRequest req, LynResponse res)
    {
        foreach (string name in SessionCookies.Keys)
        {
            if (req.Cookie(name) is not { Length: > 0 } token) continue;
            LynAuth.RevokeToken(token);
            res.WithCookie(name, "", 0, httpOnly: true, secure: req.IsHttps, sameSite: "Lax");
        }
    }

    /// <summary>Whether this answer signs somebody in or out of the app.</summary>
    public static bool ChangesSession(LynResponse res) =>
        res.SetCookies.Any(c => SessionCookies.ContainsKey(c[..Math.Max(0, c.IndexOf('='))]));
}
