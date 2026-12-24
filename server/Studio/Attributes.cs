using System.Text;
using LynServer.Compiler;
using LynServer.Http;
using LynServer.Runtime;

namespace LynServer.Studio;

/// <summary>The attributes of pages, endpoints and server functions as Studio and the Admin Console show them.</summary>
internal static class Attributes
{
    public static List<string> Of(LynProject.CompEntry? c) => c is null ? new() : Of(c.Auth, c.RateLimit, c.Middlewares, null, c.Permissions);

    public static List<string> Of(LynProject.EndpointRoute ep) => Of(ep.Auth, ep.RateLimit, ep.Middlewares, ep.Admin, ep.Permissions);

    public static List<string> Of(ServerRegistry.Entry fn) => Of(fn.Auth, fn.RateLimit, fn.Middlewares, fn.Admin, fn.Permissions);

    public static List<string> Of(Analyzer.AuthAnn? auth, Analyzer.RateLimitAnn? limit, IReadOnlyList<ILynMiddleware>? middlewares, AdminMeta? admin, List<Analyzer.PermissionAnn>? permissions)
    {
        var shown = new List<string>();
        if (auth is not null) shown.Add(string.IsNullOrEmpty(auth.Ability) ? "[<Auth>]" : $"[<Auth \"{auth.Ability}\">]");
        if (limit is not null) shown.Add($"[<RateLimit({limit.Max}, {limit.PerSeconds})>]");
        foreach (var m in middlewares ?? Array.Empty<ILynMiddleware>()) shown.Add($"[<Middleware(typeof<{m.GetType().Name}>)>]");
        if (admin is { Hidden: false }) shown.Add($"[<Admin({admin.Group}:{admin.Type})>]");
        foreach (var p in permissions ?? new()) shown.Add($"[<Permission \"{p.Key}\">]");
        return shown;
    }

    /// <summary>Only signed-in visitors, or those with a permission, get through.</summary>
    public static bool IsProtected(Analyzer.AuthAnn? auth, List<Analyzer.PermissionAnn>? permissions) =>
        auth is not null || permissions?.Any(p => p.Enforce) == true;

    /// <summary><c>saveTask (title: string) (priority: int option)</c>, as F# writes it.</summary>
    public static string Signature(string name, IEnumerable<Analyzer.Param> parameters)
    {
        string given = string.Join(" ", parameters.Select(p => $"({p.Name}: {p.Type})"));
        return $"{name} {(given.Length == 0 ? "()" : given)}";
    }
}
