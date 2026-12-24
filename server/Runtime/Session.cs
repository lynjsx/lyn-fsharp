using LynServer.Auth;
using LynServer.Http;

namespace LynServer.Runtime;

/// <summary>Signing in and out in a page, an endpoint or a server function: the request's answer gets the cookie.</summary>
public static class Session
{
    public const string Cookie = "lyn_session";
    private const int Seconds = 8 * 3600;

    internal sealed class Box { public LynRequest Request = null!; public Action<LynResponse>? Change; }
    private static readonly AsyncLocal<Box?> Current = new();

    internal static void Begin(LynRequest req) => Current.Value = new Box { Request = req };

    internal static void Apply(LynResponse res) => Current.Value?.Change?.Invoke(res);

    public static void SignIn(Dictionary<string, object?> user)
    {
        var clean = LynAuth.StripPassword(user)!;
        LynAuth.Login(clean);
        if (Current.Value is not { } box) return;
        string? before = box.Request.Cookie(Cookie);
        box.Change = res =>
        {
            if (!string.IsNullOrEmpty(before)) LynAuth.RevokeToken(before);
            res.WithSessionCookie(Cookie, LynAuth.EncodeSession(clean, Seconds), Seconds, box.Request);
        };
    }

    public static void SignOut()
    {
        LynAuth.Login(null);
        if (Current.Value is not { } box) return;
        string? token = box.Request.Cookie(Cookie);
        box.Change = res =>
        {
            if (!string.IsNullOrEmpty(token)) LynAuth.RevokeToken(token); // a copied cookie stops working too
            res.WithSessionCookie(Cookie, "", 0, box.Request);
        };
    }
}
