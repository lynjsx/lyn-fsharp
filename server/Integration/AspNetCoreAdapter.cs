using System.Reflection;
using LynServer.Http;
using LynServer.Runtime;

namespace LynServer.Integration;

/// <summary>
/// Zero-NuGet-dependency ASP.NET Core (Minimal APIs, MVC, Razor Pages) bridge using reflection.
/// Embed .lynfs islands inside Razor views with `@Html.Raw(lyn.Render("TaskBoard"))` + `@Html.Raw(lyn.Scripts())`
/// and dispatch /_lyn/* or full-stack requests straight into LynApp.
/// </summary>
public sealed class AspNetCoreAdapter
{
    public LynApp App { get; }

    public AspNetCoreAdapter(LynApp app) => App = app;

    public static AspNetCoreAdapter FromDir(string dir) => new(LynApp.FromDir(dir));

    public ViewHelper NewViewHelper(object? currentUser = null) =>
        new(App, new ComponentContext(new ContextStore(), App.Project.LiveHub, currentUser));

    /// <summary>
    /// Reflection-based dispatch of an ASP.NET Core Microsoft.AspNetCore.Http.HttpContext to LynApp.
    /// Returns true if Lyn handled the request (/_lyn/*, pages, or endpoints); false to fall through to next middleware.
    /// </summary>
    public async Task<bool> TryHandleHttpContextAsync(object httpContext, object? currentUser = null, bool handleOnlyLynPrefix = false)
    {
        Type ctxType = httpContext.GetType();
        object request = ctxType.GetProperty("Request")!.GetValue(httpContext)!;
        object response = ctxType.GetProperty("Response")!.GetValue(httpContext)!;
        object? connection = ctxType.GetProperty("Connection")?.GetValue(httpContext);

        Type reqType = request.GetType();
        string method = reqType.GetProperty("Method")?.GetValue(request)?.ToString() ?? "GET";
        string path = reqType.GetProperty("Path")?.GetValue(request)?.ToString() ?? "/";
        string rawQs = reqType.GetProperty("QueryString")?.GetValue(request)?.ToString() ?? "";
        if (rawQs.StartsWith('?')) rawQs = rawQs[1..];

        if (handleOnlyLynPrefix && !path.StartsWith("/_lyn/", StringComparison.Ordinal))
            return false;

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (reqType.GetProperty("Headers")?.GetValue(request) is System.Collections.IEnumerable reqHeaders)
        {
            foreach (object kv in reqHeaders)
            {
                Type kvType = kv.GetType();
                string? k = kvType.GetProperty("Key")?.GetValue(kv)?.ToString();
                string? v = kvType.GetProperty("Value")?.GetValue(kv)?.ToString();
                if (!string.IsNullOrEmpty(k) && v is not null) headers[k] = v;
            }
        }

        byte[] bodyBytes = Array.Empty<byte>();
        if (reqType.GetProperty("Body")?.GetValue(request) is Stream bodyStream && bodyStream.CanRead)
        {
            // Bounded copy: at most the route's limit plus one byte, so LynApp answers 413 without buffering the rest
            headers.TryGetValue("content-type", out var ctype);
            long limit = App.Config.BodyLimitFor(path, ctype);
            bodyBytes = await ReadBoundedAsync(bodyStream, limit > 0 ? limit + 1 : long.MaxValue);
        }

        // No address (a Unix socket, a test host) is not the local machine: "127.0.0.1" would open the dev tools to it
        string remoteIp = connection?.GetType().GetProperty("RemoteIpAddress")?.GetValue(connection)?.ToString() ?? "unknown";
        var lynReq = new LynRequest(method, path, rawQs, headers, bodyBytes, remoteIp, currentUser);
        lynReq.PeerAddr = ConnectedAddress(ctxType.GetProperty("Features")?.GetValue(httpContext)) ?? lynReq.RemoteAddr;
        App.ServerStarts();
        if (reqType.GetProperty("IsHttps")?.GetValue(request) is bool https && https) lynReq.IsHttps = true;
        var lynRes = App.Handle(lynReq);

        Type resType = response.GetType();
        resType.GetProperty("StatusCode")?.SetValue(response, lynRes.Status);
        object resHeaders = resType.GetProperty("Headers")?.GetValue(response)
            ?? throw new InvalidOperationException("The ASP.NET Core response has no Headers collection");
        var setHeader = HeaderSetter(resHeaders);
        foreach (var kv in lynRes.Headers)
        {
            // The server frames the body itself
            if (kv.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)
                || kv.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)) continue;
            setHeader(kv.Key, new[] { kv.Value });
        }
        if (lynRes.SetCookies.Count > 0)
            setHeader("Set-Cookie", lynRes.SetCookies.ToArray());

        var aborted = ctxType.GetProperty("RequestAborted")?.GetValue(httpContext) as CancellationToken? ?? CancellationToken.None;
        if (resType.GetProperty("Body")?.GetValue(response) is Stream outStream)
        {
            if (lynRes.StreamHandler is not null)
                await lynRes.StreamHandler(outStream, aborted);
            else if (lynRes.BodyBytes.Length > 0)
                await outStream.WriteAsync(lynRes.BodyBytes, aborted);
        }
        return true;
    }

    /// <summary>
    /// The address of the socket, which Kestrel knows whatever a middleware has put in Connection.RemoteIpAddress since
    /// (forwarded headers, an app's own X-Real-IP code). "unknown" for a Unix socket; null on a server that doesn't tell.
    /// </summary>
    private static string? ConnectedAddress(object? features)
    {
        const string name = "Microsoft.AspNetCore.Connections.Features.IConnectionEndPointFeature";
        Type? feature = Type.GetType(name + ", Microsoft.AspNetCore.Connections.Abstractions");
        var indexer = features?.GetType().GetInterfaces()
            .FirstOrDefault(i => i.FullName == "Microsoft.AspNetCore.Http.Features.IFeatureCollection")?.GetProperty("Item");
        object? found = feature is null ? null : indexer?.GetValue(features, new object[] { feature });
        if (found is null) return null;
        return feature!.GetProperty("RemoteEndPoint")?.GetValue(found) is System.Net.IPEndPoint peer ? peer.Address.ToString() : "unknown";
    }

    /// <summary>
    /// How to set a response header through reflection. ASP.NET Core's collection is an IHeaderDictionary, whose
    /// indexer takes StringValues: it is found on the interface, since Kestrel's own class has no string indexer and no
    /// Append. Anything else throws: a response without its headers has no Content-Type, nosniff, CSP, Cache-Control or
    /// cookies.
    /// </summary>
    private static Action<string, string[]> HeaderSetter(object headers)
    {
        Type type = headers.GetType();
        var iface = type.GetInterfaces().FirstOrDefault(i => i.FullName == "Microsoft.AspNetCore.Http.IHeaderDictionary");
        PropertyInfo? indexer = (iface ?? type).GetProperty("Item", new[] { typeof(string) });
        if (indexer?.CanWrite == true)
        {
            Type vt = indexer.PropertyType;
            if (vt.IsAssignableFrom(typeof(string)))
                return (k, v) => indexer.SetValue(headers, string.Join(", ", v), new object[] { k });
            var ctor = vt.GetConstructor(new[] { typeof(string[]) });
            if (ctor is not null)
                return (k, v) => indexer.SetValue(headers, ctor.Invoke(new object[] { v }), new object[] { k });
        }
        throw new InvalidOperationException($"Can't set response headers on {type.FullName}: not an ASP.NET Core header collection");
    }

    internal static async Task<byte[]> ReadBoundedAsync(Stream body, long max)
    {
        using var ms = new MemoryStream();
        byte[] buf = new byte[16384];
        while (ms.Length < max)
        {
            int want = (int)Math.Min(buf.Length, max - ms.Length);
            int n = await body.ReadAsync(buf.AsMemory(0, want));
            if (n <= 0) break;
            ms.Write(buf, 0, n);
        }
        return ms.ToArray();
    }

    public sealed class ViewHelper
    {
        private readonly LynApp _app;
        private readonly ComponentContext _ctx;

        internal ViewHelper(LynApp app, ComponentContext ctx)
        {
            _app = app;
            _ctx = ctx;
        }

        public string Render(string componentName, Dictionary<string, object?>? props = null)
        {
            if (_app.Config.Dev) _app.Project.ReloadIfChanged();
            return _app.Project.RenderFragment(componentName, props, _ctx).Html;
        }

        public string Scripts() => _app.Project.RuntimeScriptsForCtx(_ctx, false, null);

        public string RenderWithScripts(string componentName, Dictionary<string, object?>? props = null)
        {
            string html = Render(componentName, props);
            string js = Scripts();
            return string.IsNullOrEmpty(js) ? html : html + "\n" + js;
        }
    }
}
