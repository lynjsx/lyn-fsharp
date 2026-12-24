using System.Globalization;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using LynServer.Admin;
using LynServer.Auth;
using LynServer.Json;
using LynServer.Runtime;
using LynServer.Service;
using LynServer.Studio;

namespace LynServer.Http;

/// <summary>
/// Full-stack Lyn F# HTTP Application handling pages, RPCs, live() SSE/ETag, Studio, Admin Console, uploads, and middleware.
/// </summary>
public sealed class LynApp
{
    private const int MaxBatch = 50;
    private const int MaxLiveChannels = 50;

    private static readonly Dictionary<string, string> MimeTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".html"] = "text/html; charset=utf-8",
        [".css"] = "text/css; charset=utf-8",
        [".js"] = "application/javascript; charset=utf-8",
        [".mjs"] = "application/javascript; charset=utf-8",
        [".json"] = "application/json; charset=utf-8",
        [".svg"] = "image/svg+xml",
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".gif"] = "image/gif",
        [".webp"] = "image/webp",
        [".ico"] = "image/x-icon",
        [".txt"] = "text/plain; charset=utf-8",
        [".xml"] = "application/xml; charset=utf-8",
        [".csv"] = "text/csv; charset=utf-8",
        [".woff2"] = "font/woff2",
        [".pdf"] = "application/pdf"
    };

    private static readonly Regex AssetRe = new(@"^/_lyn/assets/([A-Za-z0-9_-]+)\.js\z", RegexOptions.Compiled);

    public LynConfig Config { get; }
    public LynProject Project { get; }
    public Profiler Profiler { get; } = new();
    public LynStudio Studio { get; }
    /// <summary>UseStudio(guard) turned Studio on, whatever the environment.</summary>
    private volatile bool _studioOpened;
    public AdminPanel? AdminPanel { get; private set; }

    private readonly List<LynMiddleware> _middlewares = new();
    /// <summary>What Studio calls the middlewares that are made here: a lambda has no name of its own.</summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<LynMiddleware, string> MiddlewareNames = new();
    private int _liveStreams;

    public LynApp(LynConfig config) : this(config, new LynProject(config).Load()) { }

    public LynApp(LynConfig config, LynProject project)
    {
        // Production (LYN_ENV / APP_ENV / ASPNETCORE_ENVIRONMENT / DOTNET_ENVIRONMENT = production) always wins:
        // no dev error pages, exception text, versions or Studio, however the config was built
        if (LynConfig.IsProductionEnv())
        {
            config.Dev = false;
            config.Studio = false;
        }
        Config = config;
        Project = project;
        Queue.LynQueue.AppFolder = Path.Combine(config.Root, "storage", "queue");
        Profiler.RecordCompile(project.LastBuildMs, project.CompiledFiles.Count, project.CompiledFiles.Count);
        Studio = new LynStudio(project, Profiler)
        {
            GlobalMiddlewares = () => _middlewares.Select(NameOf).ToList(),
            CurrentUser = FindUser,
            SignOutAdmin = (req, res) => AdminPanel.EndSession(req, res)
        };
        if (config.Dev && !LynConfig.IsProductionEnv())
        {
            AdminPanel = new AdminPanel(project, new AdminPanel.Config
            {
                DefaultTitle = AdminTitle,
                AllowLoopbackDev = true,
                RpcPath = config.RpcPath,
                StudioUrl = () => StudioOn ? LynStudio.Prefix : null
            });
        }
    }

    public static LynApp FromDir(string dir) => new(LynConfig.Load(dir));

    /// <summary>"&lt;name&gt; Admin" when lyn.json names the app.</summary>
    private string AdminTitle => string.IsNullOrWhiteSpace(Config.Name) ? "Lyn Admin" : Config.Name.Trim() + " Admin";

    /// <summary>
    /// Opens Lyn Studio at <c>/_lyn/studio</c> to the requests <paramref name="guard"/> returns true for, wherever they come
    /// from and in production too. Studio runs SQL, signs in as other users and writes files, so the guard must ask for more
    /// than a signed-in user: <c>app.UseStudio(req =&gt; LynAuth.Can("studio"))</c>. With
    /// <paramref name="allowedHosts"/>, it answers only at those host names.
    /// </summary>
    public LynApp UseStudio(Func<LynRequest, bool> guard, params string[] allowedHosts)
    {
        ArgumentNullException.ThrowIfNull(guard);
        Studio.Guard = guard;
        Studio.AllowedHosts = allowedHosts.ToList();
        _studioOpened = true;
        return this;
    }

    private bool StudioOn => _studioOpened || Config.StudioEnabled();

    private int _served;

    /// <summary>A server serves this app from now on: see <see cref="Activity.ServerStarts"/>.</summary>
    internal void ServerStarts()
    {
        if (StudioOn && Interlocked.Exchange(ref _served, 1) == 0) LynServer.Studio.Activity.ServerStarts(Config.CacheDir);
    }

    private int _databaseChecked;

    /// <summary>
    /// lyn.json's "database", when the app connected none: the SQLite file becomes LynDb's default connection, opened on the
    /// first query. Looked at once: before AppSetup.configure runs, or at the first request in an app of its own.
    /// </summary>
    private void ConnectProjectDatabase()
    {
        if (Interlocked.Exchange(ref _databaseChecked, 1) != 0 || Config.Database is not { } file || LynServer.Db.LynDb.HasConnection()) return;
        if (!LynServer.Db.LynDb.SqliteAvailable())
        {
            Console.Error.WriteLine("[lyn] lyn.json names a \"database\", but the sqlite3 program isn't installed: no database is connected (install it, or connect one with LynDb.ConnectAdo in AppSetup.configure)");
            return;
        }
        LynServer.Db.LynDb.Register(() =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            return new LynServer.Db.LynDb.Conn(file, false, null);
        }, "default", LynServer.Db.LynDb.SqlDialect.Sqlite);
    }

    /// <summary>
    /// Runs the project's startup module: the function configure (app: LynApp) of the module lyn.json "bootstrap"
    /// names (default AppSetup), in the project's app/**/*.fs. lynfs serve calls it once, before the first request,
    /// so session middleware, LynAuth users and gates, LiveHub.Allow and storage disks are set up as they would be in
    /// a Program.cs. Returns whether there was one. A "bootstrap" naming no such class is an error.
    /// </summary>
    public bool RunStartup()
    {
        ConnectProjectDatabase(); // (in front of it, so that configure can make its tables; another connection takes its place)
        return RunStartupClass();
    }

    private bool RunStartupClass()
    {
        string? named = string.IsNullOrWhiteSpace(Config.Bootstrap) ? null : Config.Bootstrap.Trim();
        string cls = named is null ? "AppSetup"
            : named.EndsWith(".fs", StringComparison.OrdinalIgnoreCase) ? Path.GetFileNameWithoutExtension(named) : named;
        Type? type = Project.FindCompiledType(cls);
        var configure = type?.GetMethod("configure", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static,
            null, new[] { typeof(LynApp) }, null);
        if (configure is null)
        {
            if (named is null) return false;
            throw new InvalidOperationException(
                $"lyn.json \"bootstrap\": \"{named}\" names no module {cls} with a function configure (app: LynApp) in app/");
        }
        try { configure.Invoke(null, new object?[] { this }); }
        catch (System.Reflection.TargetInvocationException tie) when (tie.InnerException is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(tie.InnerException);
            throw;
        }
        return true;
    }

    public LynApp Admin(AdminPanel.Config? cfg = null)
    {
        var c = cfg ?? new AdminPanel.Config();
        bool hasExplicitAuth = c.Guard is not null || !string.IsNullOrWhiteSpace(c.Ability)
            || c.Authenticate is not null || AdminPanel.HasEnvCredentials();
        if (!hasExplicitAuth && LynConfig.IsProductionEnv())
        {
            throw new InvalidOperationException(
                "Unguarded Lyn Admin (app.Admin() without Guard, Ability, Authenticate, or LYN_ADMIN_PASSWORD) is refused in production");
        }
        if (!hasExplicitAuth) c.AllowLoopbackDev = true;
        c.RpcPath = Config.RpcPath;
        c.StudioUrl = () => StudioOn ? LynStudio.Prefix : null;
        c.DefaultTitle = AdminTitle;
        AdminPanel = new AdminPanel(Project, c);
        return this;
    }

    public LynApp Admin(string ability, string? title = null) =>
        Admin(new AdminPanel.Config { Ability = ability, Title = title });

    public LynApp DisableAdmin()
    {
        AdminPanel = null;
        return this;
    }

    public LynApp Use(LynMiddleware mw)
    {
        _middlewares.Add(mw);
        return this;
    }

    public LynApp Use(params ILynMiddleware[] mws)
    {
        foreach (var mw in mws) _middlewares.Add(mw.Handle);
        return this;
    }

    /// <summary>For Studio's list: the class of an ILynMiddleware, the name of a method, or where a lambda is written.</summary>
    private static string NameOf(LynMiddleware mw)
    {
        if (MiddlewareNames.TryGetValue(mw, out string? known)) return known;
        if (mw.Target is ILynMiddleware own) return own.GetType().Name;
        var type = mw.Method.DeclaringType;
        while (type?.DeclaringType is not null && type.Name.StartsWith('<')) type = type.DeclaringType;
        bool lambda = mw.Method.Name.StartsWith('<');
        return (type?.Name ?? "") + (lambda ? " (lambda)" : "." + mw.Method.Name);
    }

    private static LynMiddleware Named(string name, LynMiddleware mw)
    {
        MiddlewareNames.Add(mw, name);
        return mw;
    }

    public static LynMiddleware SessionMiddleware(string cookieName = "lyn_session")
    {
        Impersonation.SessionCookies[cookieName] = true;
        return Named(cookieName == "lyn_session" ? "LynApp.SessionMiddleware" : $"LynApp.SessionMiddleware(\"{cookieName}\")", (req, next) =>
        {
            string? token = req.Cookie(cookieName);
            if (!string.IsNullOrEmpty(token))
            {
                var data = LynAuth.DecodeSession(token);
                if (data is not null) req.User = data;
            }
            return next(req);
        });
    }

    public static LynMiddleware BearerTokenMiddleware()
    {
        return Named("LynApp.BearerTokenMiddleware", (req, next) =>
        {
            if (req.User is null)
            {
                string? auth = req.Header("authorization");
                if (!string.IsNullOrEmpty(auth) && auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                {
                    var data = LynAuth.VerifyToken(auth[7..].Trim());
                    if (data is not null) req.User = data;
                }
            }
            return next(req);
        });
    }

    /// <summary>
    /// Answers one request. Runs in its own execution context: who a request signed in (LynAuth.Login / Attempt) or
    /// what it granted (Permissions.Grant) doesn't reach the next request handled by the same caller.
    /// </summary>
    public LynResponse Handle(LynRequest req)
    {
        var flow = ExecutionContext.Capture();
        if (flow is null) return HandleCore(req);
        LynResponse res = null!;
        ExecutionContext.Run(flow, _ =>
        {
            res = HandleCore(req);
            if (res.StreamHandler is { } handler && ExecutionContext.Capture() is { } inner)
            {
                // The body is written after Handle returned: still as the user of this request
                res.StreamHandler = (stream, ct) =>
                {
                    Task task = Task.CompletedTask;
                    ExecutionContext.Run(inner, _ => task = handler(stream, ct), null);
                    return task;
                };
            }
        }, null);
        return res;
    }

    private LynResponse HandleCore(LynRequest req)
    {
        var sw = Stopwatch.StartNew();
        ConnectProjectDatabase();
        Session.Begin(req);
        req.HotReload = IsDeveloper(req);
        bool recorded = StudioOn && !IsStudio(req.Path) && !req.Path.StartsWith("/_lyn/admin", StringComparison.Ordinal)
            && !req.Path.StartsWith("/_lyn/assets", StringComparison.Ordinal) && req.Path != "/_lyn/hmr";
        if (recorded) LynServer.Db.LynDb.RecordQueries((req.Trace = new Profiler.Details()).Queries);
        // Answered before the project builds: a file with a mistake has to reach the page as a change
        bool hotReload = req.Path == "/_lyn/hmr" && req.HotReload;

        Func<LynRequest, LynResponse> chain = Dispatch;
        for (int i = _middlewares.Count - 1; i >= 0; i--)
        {
            var mw = _middlewares[i];
            var nextFn = chain;
            chain = r => mw(r, nextFn);
        }

        TrustedProxies.Apply(req, Config.TrustedProxies);

        LynResponse res;
        try
        {
            long limit = Config.BodyLimitFor(req.Path, req.Header("content-type"));
            if (limit > 0 && req.RawBytes.LongLength > limit)
            {
                res = LynResponse.Json(new Dictionary<string, object?> { ["ok"] = false, ["error"] = "Request body too large" }, 413);
            }
            else if (hotReload)
            {
                res = HotReload(req);
            }
            else
            {
                // Studio stays open while a file doesn't compile: it is where one looks what is wrong
                if (Config.Dev && !IsStudio(req.Path) && !req.Path.StartsWith("/_lyn/assets/", StringComparison.Ordinal) && Project.ReloadIfChanged())
                    Profiler.RecordCompile(Project.LastBuildMs, Project.CompiledFiles.Count, Project.CompiledFiles.Count);
                res = chain(req);
            }
        }
        catch (Exception err)
        {
            TraceError(req, err);
            res = HandleError(err, req);
        }

        if (res is not null) Session.Apply(res);

        // Who signs in or out while acting as another user has chosen their own account again
        if (req.Impersonated is not null && !IsStudio(req.Path) && res is not null && Impersonation.ChangesSession(res)) res = Impersonation.End(req, res);

        // Dev tools are never shared cross-origin, whatever app-wide CORS middleware added
        if (IsDevToolPath(req.Path) && res is not null)
        {
            foreach (string k in res.Headers.Keys.Where(k => k.StartsWith("Access-Control-", StringComparison.OrdinalIgnoreCase)).ToList())
                res.Headers.Remove(k);
        }

        res = HardenResponse(res, req);
        sw.Stop();
        if (recorded)
        {
            LynServer.Db.LynDb.RecordQueries(null);
            Profiler.Record(req, res, sw.Elapsed.TotalMilliseconds, req.Trace!, Project.ServerRegistry);
        }
        return res;
    }

    /// <summary>Notes an unexpected error for the profiler; a 404 or a failed validation is an answer, not an error.</summary>
    private static void TraceError(LynRequest req, Exception err)
    {
        if (req.Trace is null || err is LynErrors.ValidationError || err is LynErrors.HttpError { Status: < 500 }) return;
        req.Trace.Error = err.Message;
    }

    private static void TraceRoute(LynRequest req, string kind, string pattern, string handler, Dictionary<string, string>? values = null)
    {
        if (req.Trace is not null)
            req.Trace.Route = new() { ["kind"] = kind, ["pattern"] = pattern, ["handler"] = handler, ["params"] = values ?? new Dictionary<string, string>() };
    }

    private static void TraceContext(LynRequest req, ComponentContext ctx)
    {
        if (req.Trace is not null) req.Trace.Context = ctx.ContextStore.All();
    }

    /// <summary>
    /// What changed, for hmr.js. A browser asks for a stream first: its answer is one "poll" event, and the page then
    /// asks for the fingerprint twice a second.
    /// </summary>
    private LynResponse HotReload(LynRequest req)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Cache-Control"] = "no-store" };
        if (!IsSafeMethod(req.Method))
        {
            headers["Allow"] = "GET, HEAD";
            return LynResponse.Json(new Dictionary<string, object?> { ["ok"] = false, ["error"] = "Method not allowed" }, 405, headers);
        }
        if (!(req.Header("accept") ?? "").Contains("text/event-stream", StringComparison.OrdinalIgnoreCase))
            return LynResponse.Json(Project.HmrFingerprint(), 200, headers);
        headers["Content-Type"] = "text/event-stream; charset=utf-8";
        return new LynResponse(200, headers, Encoding.UTF8.GetBytes("event: poll\ndata: {}\n\n"));
    }

    private static bool IsStudio(string path) => path == LynStudio.Prefix || path.StartsWith(LynStudio.Prefix + "/", StringComparison.Ordinal);

    private bool IsDevToolPath(string path) =>
        IsStudio(path)
        || (AdminPanel is not null && AdminPanel.Handles(path));

    private LynResponse HardenResponse(LynResponse? res, LynRequest req)
    {
        res ??= LynResponse.Text("", 204);
        res.HeaderIfAbsent("X-Content-Type-Options", "nosniff");
        res.HeaderIfAbsent("X-Frame-Options", "SAMEORIGIN");
        // Pages and endpoints depend on who asks (permissions, per-user data): a shared cache or CDN must not keep
        // them. Static files, assets and anything that sets its own Cache-Control are unaffected.
        res.HeaderIfAbsent("Cache-Control", "private, no-cache");
        res.HeaderIfAbsent("Referrer-Policy", "strict-origin-when-cross-origin");
        res.HeaderIfAbsent("Cross-Origin-Opener-Policy", "same-origin");
        if (Config.HstsMaxAge > 0 && req.IsHttps)
            res.HeaderIfAbsent("Strict-Transport-Security", $"max-age={Config.HstsMaxAge}; includeSubDomains");
        return res.SanitizeHeaders();
    }

    /// <summary>Whether an address is this computer's. It doesn't say where a request's visitor is: a tunnel or proxy on
    /// this computer connects from 127.0.0.1 too.</summary>
    public static bool IsLoopback(string? ip) => LocalVisitor.IsLoopback(ip);

    public static bool IsLocalHostHeader(string? hostHeader, List<string>? extra = null)
    {
        if (hostHeader is null) return true;
        return LocalVisitor.IsLocalHost(hostHeader) || (extra is not null && extra.Contains(LocalVisitor.HostName(hostHeader)));
    }

    private bool IsCrossSite(LynRequest req)
    {
        if (!Config.Csrf) return false;
        string? site = req.Header("sec-fetch-site");
        if (site is not null) return site.Trim().Equals("cross-site", StringComparison.OrdinalIgnoreCase);
        string? origin = req.Header("origin");
        if (origin is null) return false;
        origin = origin.Trim();
        if (origin.Equals("null", StringComparison.OrdinalIgnoreCase)) return true;
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var u) || string.IsNullOrEmpty(u.Host)) return true;
        string originHost = u.Host.ToLowerInvariant() + (u.IsDefaultPort ? "" : ":" + u.Port);
        bool sawHost = false;
        // X-Forwarded-Host counts only from a trusted proxy: anyone else could name the attacker's origin
        string? fwdHost = TrustedProxies.IsTrusted(req.RemoteAddr, Config.TrustedProxies) ? req.Header("x-forwarded-host") : null;
        foreach (string? h in new[] { fwdHost, req.Header("host") })
        {
            if (h is null) continue;
            sawHost = true;
            string first = h.Split(',')[0].Trim().ToLowerInvariant();
            if (first == originHost || StripDefaultPort(first) == StripDefaultPort(originHost)) return false;
        }
        return sawHost;
    }

    private static string StripDefaultPort(string hostPort) =>
        hostPort.EndsWith(":80", StringComparison.Ordinal) || hostPort.EndsWith(":443", StringComparison.Ordinal)
            ? hostPort[..hostPort.LastIndexOf(':')]
            : hostPort;

    private static bool IsSafeMethod(string m) => m is "GET" or "HEAD" or "OPTIONS";

    private static LynResponse Forbidden(string msg) =>
        LynResponse.Json(new Dictionary<string, object?> { ["ok"] = false, ["error"] = msg }, 403);

    /// <summary>
    /// Whether the developer at this computer asks (see LocalVisitor), under a local name (DNS rebinding sends the other
    /// site's) and not through another site's page.
    /// </summary>
    private bool IsDeveloper(LynRequest req)
    {
        if (!Config.Dev || LynConfig.IsProductionEnv() || !LocalVisitor.IsLocal(req)) return false;
        if (!IsLocalHostHeader(req.Header("host"), Config.StudioHosts)) return false;
        // Another site's page (a fetch, an <img>, a form) never gets there, GETs included
        string? site = req.Header("sec-fetch-site");
        if (site is not null && site.Trim().Equals("cross-site", StringComparison.OrdinalIgnoreCase)) return false;
        string? origin = req.Header("origin");
        if (origin is not null)
        {
            if (!Uri.TryCreate(origin.Trim(), UriKind.Absolute, out var o) || !IsLocalHostHeader(o.Authority, Config.StudioHosts))
                return false;
        }
        return true;
    }

    private LynResponse Dispatch(LynRequest req)
    {
        bool studio = IsStudio(req.Path);
        if (StudioOn && (studio || req.Cookie(Impersonation.Cookie) is not null))
        {
            // Studio's guard is asked about the user behind a "sign in as", who may not use Studio, or they couldn't stop
            if (Studio.Refusal(req) is { } refused)
            {
                if (studio) return refused;
            }
            else
            {
                req.Impersonated = Impersonation.User(req);
                if (studio) return Studio.Answer(req);
                if (req.Impersonated is { } user) return LynAuth.WithUser(user, () => Route(req));
            }
        }
        return Route(req);
    }

    private LynResponse Route(LynRequest req)
    {
        string path = req.Path;
        string method = req.Method;

        if (path == "/_lyn/health")
        {
            var h = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["ok"] = true,
                ["framework"] = "lyn-fsharp"
            };
            if (Config.Dev)
            {
                h["version"] = LynConfig.Version;
                h["dotnet"] = Environment.Version.ToString();
            }
            h["hash"] = Project.VersionHash;
            return LynResponse.Json(h);
        }

        if (AdminPanel is not null && AdminPanel.Handles(path))
            return AdminPanel.Handle(req);

        var am = AssetRe.Match(path);
        if (method == "GET" && am.Success)
        {
            string js = BrowserRuntime.AssetJs(am.Groups[1].Value);
            if (js.Length == 0) return LynResponse.Text("Not found", 404);
            return new LynResponse(200, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Content-Type"] = "application/javascript; charset=utf-8",
                ["Cache-Control"] = Config.Dev ? "no-cache" : "public, max-age=31536000, immutable"
            }, Encoding.UTF8.GetBytes(js));
        }

        if (path == Config.RpcPath)
        {
            if (method != "POST")
                return LynResponse.Json(new Dictionary<string, object?> { ["ok"] = false, ["error"] = "Method not allowed" }, 405);
            if (Config.Csrf && (IsCrossSite(req) || req.Header("x-lyn-rpc") is null))
                return Forbidden("RPC requests require the X-Lyn-Rpc header from the same site");
            var meshDenied = CheckServiceSignature(req);
            if (meshDenied is not null) return meshDenied;
            return HandleRpc(req, EffectiveUser(req));
        }

        if (path == Config.LivePath)
            return HandleLive(req, EffectiveUser(req));

        var epMatch = Project.MatchEndpoint(method, path);
        if (epMatch is not null)
        {
            if (!IsSafeMethod(method) && IsCrossSite(req)) return Forbidden("Cross-site request refused");
            req.RouteParams = epMatch.Params;
            TraceRoute(req, "endpoint", epMatch.Route.Pattern, epMatch.Route.Name, epMatch.Params);
            return HandleEndpoint(epMatch.Route, epMatch.Params, req, EffectiveUser(req));
        }

        if (method is "GET" or "HEAD")
        {
            var staticRes = ServeStatic(path);
            if (staticRes is not null) return staticRes;
        }

        if (method is "GET" or "HEAD")
        {
            var pm = Project.MatchPage(path);
            if (pm is not null)
            {
                TraceRoute(req, "page", pm.Route.Pattern, pm.Route.Comp, pm.Params);
                object? activeUser = EffectiveUser(req);
                var denied = CheckPageAuth(pm.Route, req, activeUser);
                if (denied is not null) return denied;
                return (LynResponse)ServerRegistry.Wrap(PageMiddlewares(pm.Route), req, r =>
                {
                    var rendered = Project.RenderPage(pm.Route, pm.Params, path, req.Query(), activeUser, r ?? req);
                    TraceContext(req, rendered.Context);
                    if (rendered.RedirectUrl is not null)
                        return LynResponse.Redirect(SafeRedirectTarget(rendered.RedirectUrl, rendered.RedirectExternal, req), rendered.RedirectStatus);
                    return LynResponse.Html(rendered.Html, rendered.Status, rendered.Headers);
                })!;
            }
        }

        // A [Route] endpoint's path with a method it doesn't take: 405 and the methods it does, as JSON (as /_lyn/rpc)
        var allowed = Project.EndpointMethodsAt(path);
        if (allowed.Count > 0 && !allowed.Contains("*"))
        {
            if (allowed.Contains("GET")) allowed.Add("HEAD");
            return LynResponse.Json(new Dictionary<string, object?> { ["ok"] = false, ["error"] = $"Method {method} not allowed: {path} takes {string.Join(", ", allowed)}" }, 405,
                new Dictionary<string, string> { ["Allow"] = string.Join(", ", allowed), ["Cache-Control"] = "no-store" });
        }

        if (Project.NotFoundRoute is not null)
        {
            var rendered = Project.RenderPage(
                Project.NotFoundRoute,
                new Dictionary<string, string> { ["path"] = path },
                path, req.Query(), EffectiveUser(req), req);
            return LynResponse.Html(rendered.Html, 404, rendered.Headers);
        }

        return LynResponse.Html($"<h1>404 Not Found</h1><p>No route matches <code>{LynProject.EscHtml(path)}</code></p>", 404);
    }

    private object? EffectiveUser(LynRequest req)
    {
        object? user = FindUser(req);
        if (req.Trace is not null) (req.Trace.User, req.Trace.Impersonating) = (user, req.Impersonated is not null);
        return user;
    }

    private object? FindUser(LynRequest req)
    {
        if (req.User is not null) return req.User;
        if (AdminPanel is not null)
        {
            var adminUser = AdminPanel.ResolveAdminSessionUser(req);
            if (adminUser is not null) return adminUser;
        }
        return LynAuth.User();
    }

    /// <summary>
    /// Where a page's redirect may go: local paths, and absolute URLs for this request's host or a host in
    /// "redirect_hosts". Any other host (unless Page.redirectExternal) becomes "/", with a log line.
    /// </summary>
    private string SafeRedirectTarget(string url, bool external, LynRequest req)
    {
        if (external || (url.StartsWith('/') && !url.StartsWith("//", StringComparison.Ordinal))) return url;
        if (Uri.TryCreate(url, UriKind.Absolute, out var u))
        {
            string reqHost = (req.Header("host") ?? "").Trim().ToLowerInvariant();
            string authority = u.IsDefaultPort ? u.Host.ToLowerInvariant() : u.Authority.ToLowerInvariant();
            if (authority == reqHost || u.Authority.ToLowerInvariant() == reqHost || Config.RedirectHosts.Contains(u.Host.ToLowerInvariant()))
                return url;
            Console.Error.WriteLine($"[lyn] Page.redirect to another host refused ({LynResponse.LogSafe(u.Host)}): use Page.redirectExternal or lyn.json \"redirect_hosts\"");
            return "/";
        }
        return url;
    }

    // The layouts' middleware, outermost first, then the page's own
    private List<ILynMiddleware>? PageMiddlewares(LynProject.PageRoute route)
    {
        List<ILynMiddleware>? all = null;
        foreach (string name in route.Layouts.Append(route.Comp))
            if (Project.Components.TryGetValue(name, out var ce) && ce.Middlewares is not null)
                (all ??= new List<ILynMiddleware>()).AddRange(ce.Middlewares);
        return all;
    }

    /// <summary>The guards of the page and of every layout around it: a guard on a layout covers the pages in it.</summary>
    private LynResponse? CheckPageAuth(LynProject.PageRoute route, LynRequest req, object? activeUser)
    {
        foreach (string name in route.Layouts.Append(route.Comp))
            if (Project.Components.TryGetValue(name, out var ce) && CheckComponentGuards(ce, name, req, activeUser) is { } denied)
                return denied;
        return null;
    }

    private LynResponse? CheckComponentGuards(LynProject.CompEntry ce, string name, LynRequest req, object? activeUser)
    {
        if (ce.RateLimit is not null)
        {
            try { ServerRegistry.CheckRateLimit("page:" + name, req.ClientIp, ce.RateLimit.Max, ce.RateLimit.PerSeconds); }
            catch (LynErrors.HttpError he)
            {
                return LynResponse.Html($"<!doctype html><title>{he.Status}</title><h1>{he.Status} Too Many Requests</h1>", he.Status,
                    new Dictionary<string, string> { ["Cache-Control"] = "no-store", ["Retry-After"] = (he.RetryAfter ?? ce.RateLimit.PerSeconds).ToString(CultureInfo.InvariantCulture) });
            }
        }
        int status = ce.Auth is not null ? Project.ServerRegistry.AuthStatus(ce.Auth, activeUser) : 0;
        if (status == 0 && ce.Permissions.Count > 0)
        {
            foreach (var p in ce.Permissions)
            {
                if (!p.Enforce || !string.IsNullOrEmpty(p.Fallback)) continue;
                if (!Permissions.Allowed(p.Key, activeUser))
                {
                    status = activeUser is null ? 401 : 403;
                    break;
                }
            }
        }
        if (status == 0) return null;
        if (status == 401 && !string.IsNullOrEmpty(Config.LoginPath))
        {
            string next = req.Path + (req.QueryString.Length == 0 ? "" : "?" + req.QueryString);
            string sep = Config.LoginPath.Contains('?') ? "&" : "?";
            return LynResponse.Redirect($"{Config.LoginPath}{sep}next={Uri.EscapeDataString(next)}", 302);
        }
        string title = status == 401 ? "401 Authentication required" : "403 Forbidden";
        return LynResponse.Html($"<!doctype html><title>{title}</title><h1>{title}</h1>", status,
            new Dictionary<string, string> { ["Cache-Control"] = "no-store" });
    }

    private LynResponse? CheckServiceSignature(LynRequest req)
    {
        // V3 signs method, path, timestamp and body. V2 (timestamp + body) is still checked when present on app
        // nodes for older callers; a service node accepts V3 only. The body-only legacy header proves nothing
        // (no timestamp, no replay check) and is ignored.
        bool signed = req.Header(LynService.HeaderV3) is not null || req.Header("x-lyn-service-sig-v2") is not null;
        if (!signed && !Config.ServiceOnly) return null;
        string? secret = LynService.ServiceSecret();
        if (string.IsNullOrEmpty(secret))
        {
            return Config.ServiceOnly
                ? LynResponse.Json(new Dictionary<string, object?> { ["ok"] = false, ["error"] = "Service node has no LYN_SERVICE_SECRET" }, 503)
                : null;
        }
        bool ok = LynService.VerifyRequest(req, secret, 300, allowV2: !Config.ServiceOnly);
        if (!ok)
            return LynResponse.Json(new Dictionary<string, object?> { ["ok"] = false, ["error"] = "Invalid or replayed service signature" }, 401);
        return null;
    }

    private LynResponse HandleRpc(LynRequest req, object? activeUser)
    {
        Dictionary<string, object?> payload;
        try { payload = req.JsonMap(); }
        catch (LynErrors.HttpError he)
        {
            // Not JSON, or nested too deep: said as such (not as a wrong envelope)
            return LynResponse.Json(new Dictionary<string, object?> { ["ok"] = false, ["error"] = he.Message }, he.Status);
        }
        if (payload.Count == 0 || (!payload.ContainsKey("fn") && payload.GetValueOrDefault("batch") is not List<object?>))
        {
            return LynResponse.Json(new Dictionary<string, object?> { ["ok"] = false, ["error"] = "Expected JSON {\"fn\": ..., \"args\": [...]}" }, 400);
        }
        // args is a list when it is there ({"args": {...}} would call the function with nothing)
        if (payload.TryGetValue("args", out var argsVal) && argsVal is not null and not List<object?>)
            return LynResponse.Json(new Dictionary<string, object?> { ["ok"] = false, ["error"] = "Expected JSON {\"fn\": ..., \"args\": [...]}: args must be a list" }, 400);

        if (payload.TryGetValue("batch", out var batchObj) && batchObj is List<object?> batch)
        {
            TraceRoute(req, "rpc", Config.RpcPath, $"batch of {batch.Count}");
            if (batch.Count > MaxBatch)
                return LynResponse.Json(new Dictionary<string, object?> { ["ok"] = false, ["error"] = $"Batch limit ({MaxBatch}) exceeded" }, 400);

            var results = new List<Dictionary<string, object?>>();
            foreach (object? item in batch)
            {
                if (item is not Dictionary<string, object?> call)
                {
                    results.Add(new Dictionary<string, object?> { ["ok"] = false, ["error"] = "Invalid batch entry" });
                    continue;
                }
                string fn = call.TryGetValue("fn", out var fnv) ? fnv?.ToString() ?? "" : "";
                if (call.TryGetValue("args", out var rawArgs) && rawArgs is not null and not List<object?>)
                {
                    results.Add(new Dictionary<string, object?> { ["ok"] = false, ["error"] = "args must be a list", ["_status"] = 400 });
                    continue;
                }
                var args = rawArgs as List<object?> ?? new List<object?>();
                var one = ExecuteSingleRpc(fn, args, activeUser, req);
                one.Remove("_retryAfter");
                results.Add(one);
            }
            return LynResponse.Json(new Dictionary<string, object?> { ["ok"] = true, ["results"] = results }, 200,
                new Dictionary<string, string> { ["Cache-Control"] = "no-store" });
        }

        string singleFn = payload.TryGetValue("fn", out var sfv) ? sfv?.ToString() ?? "" : "";
        TraceRoute(req, "rpc", Config.RpcPath, singleFn);
        var singleArgs = payload.TryGetValue("args", out var sav) && sav is List<object?> sal ? sal : new List<object?>();
        var result = ExecuteSingleRpc(singleFn, singleArgs, activeUser, req);
        int status = result.TryGetValue("_status", out var st) && st is int si ? si : 200;
        result.Remove("_status");
        var headers = new Dictionary<string, string> { ["Cache-Control"] = "no-store" };
        // A [RateLimit] says when to come back, as on pages
        if (result.Remove("_retryAfter", out var retry) && retry is int secs) headers["Retry-After"] = secs.ToString(CultureInfo.InvariantCulture);
        return LynResponse.Json(result, status, headers);
    }

    private Dictionary<string, object?> ExecuteSingleRpc(string fn, List<object?> args, object? activeUser, LynRequest req)
    {
        var ctx = new ComponentContext(new ContextStore(), Project.LiveHub, activeUser) { Request = req };
        long liveBefore = Project.LiveHub.Cursor;
        try
        {
            object? val = ComponentContext.WithContext(ctx, () =>
                Project.ServerRegistry.InvokeRpc(fn, args, activeUser, req.ClientIp, req));
            var res = new Dictionary<string, object?>(StringComparer.Ordinal) { ["ok"] = true, ["result"] = val };
            long liveAfter = Project.LiveHub.Cursor;
            if (liveAfter > liveBefore) res["liveCursor"] = liveAfter;
            return res;
        }
        catch (LynErrors.ValidationError ve)
        {
            return new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["ok"] = false,
                ["error"] = ve.Message,
                ["errors"] = ve.Errors,
                ["_status"] = 422
            };
        }
        catch (LynErrors.HttpError he)
        {
            TraceError(req, he);
            var err = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["ok"] = false,
                ["error"] = he.Message,
                ["_status"] = he.Status
            };
            if (he.Data is not null) err["data"] = he.Data;
            if (he.RetryAfter is int ra) err["_retryAfter"] = ra;
            return err;
        }
        catch (Exception ex)
        {
            TraceError(req, ex);
            string refId = LogUnexpected(ex, req);
            return new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["ok"] = false,
                ["error"] = PublicErrorMessage(ex, req),
                ["ref"] = refId,
                ["_status"] = 500
            };
        }
        finally { TraceContext(req, ctx); }
    }

    private LynResponse HandleEndpoint(
        LynProject.EndpointRoute ep,
        Dictionary<string, string> routeParams,
        LynRequest req,
        object? activeUser)
    {
        var merged = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var kv in req.Query()) merged[kv.Key] = kv.Value;
        // A list parameter takes every value of a query key given more than once (?tag=a&tag=b)
        foreach (var p in ep.FnParams)
        {
            string t = p.Type.Trim().TrimEnd('?');
            if ((t.StartsWith("List<", StringComparison.Ordinal) || t.EndsWith("[]", StringComparison.Ordinal)) && req.QueryAll(p.Name) is { Count: > 0 } all)
                merged[p.Name] = all.Cast<object?>().ToList();
        }
        foreach (var kv in req.Form()) merged[kv.Key] = kv.Value;
        Dictionary<string, object?> json;
        try { json = req.JsonMap(); }
        catch (LynErrors.HttpError he)
        {
            // A body that isn't JSON (or is nested too deep) is no empty one: the endpoint doesn't run
            return LynResponse.Json(new Dictionary<string, object?> { ["ok"] = false, ["error"] = he.Message }, he.Status,
                new Dictionary<string, string> { ["Cache-Control"] = "no-store" });
        }
        foreach (var kv in json) merged[kv.Key] = kv.Value;
        foreach (var kv in routeParams) merged[kv.Key] = kv.Value;
        // An endpoint with one record to fill takes the whole body for it: send(order), not send({ order: order })
        if (json.Count > 0 && Compiler.Host.Values is { } values)
        {
            var open = ep.Method.GetParameters().Select((p, i) => (p.ParameterType, Name: i < ep.FnParams.Count ? ep.FnParams[i].Name : p.Name ?? "")).Where(p => !routeParams.ContainsKey(p.Name)).ToList();
            if (open.Count == 1 && !merged.ContainsKey(open[0].Name) && values.TakesWhole(open[0].ParameterType)) merged[open[0].Name] = json;
        }

        var ctx = new ComponentContext(new ContextStore(), Project.LiveHub, activeUser) { Request = req };
        try
        {
            object? res = ComponentContext.WithContext(ctx, () =>
                Project.ServerRegistry.InvokeNamed(
                    ep.Name, ep.Instance, ep.Method, ep.FnParams,
                    ep.Auth, ep.Permissions, ep.RateLimit,
                    merged, activeUser, req.ClientIp, req, ep.Middlewares));

            if (res is LynResponse lr) return lr;
            if (res is LynNode node) return LynResponse.Html(node.Html);
            return LynResponse.Json(res);
        }
        catch (LynErrors.ValidationError ve)
        {
            return LynResponse.Json(new Dictionary<string, object?>
            {
                ["ok"] = false, ["error"] = ve.Message, ["errors"] = ve.Errors
            }, 422);
        }
        catch (LynErrors.HttpError he)
        {
            return LynResponse.Json(new Dictionary<string, object?> { ["ok"] = false, ["error"] = he.Message }, he.Status);
        }
        finally { TraceContext(req, ctx); }
    }

    private LynResponse HandleLive(LynRequest req, object? activeUser)
    {
        string rawCh = req.Query("channels") ?? req.Query("channel") ?? "";
        var channels = rawCh.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (channels.Count > MaxLiveChannels)
            return LynResponse.Json(new Dictionary<string, object?> { ["ok"] = false, ["error"] = $"Too many live channels (max {MaxLiveChannels})" }, 400);

        foreach (string ch in channels)
        {
            if (!Project.LiveHub.IsAllowed(ch) || !Project.LiveHub.IsAuthorized(ch, activeUser))
                return LynResponse.Json(new Dictionary<string, object?> { ["ok"] = false, ["error"] = $"Channel '{ch}' not allowed" }, 403);
        }

        long afterCursor = long.TryParse(req.Query("since") ?? req.Query("cursor") ?? req.Query("after") ?? "0", out long c) ? c : 0;

        // Native SSE streaming (`/_lyn/live?stream=1&channels=...`)
        if (req.Query("stream") == "1" || (req.Header("accept") ?? "").Contains("text/event-stream", StringComparison.OrdinalIgnoreCase))
        {
            var (cur, initialEvents) = Project.LiveHub.Read(afterCursor, channels);
            var ssePayload = new StringBuilder();
            ssePayload.Append($"id: {cur}\nevent: init\ndata: {LynJson.Stringify(new Dictionary<string, object?> { ["cursor"] = cur, ["events"] = initialEvents })}\n\n");

            if (req.Query("oneshot") == "1")
            {
                return new LynResponse(200, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Content-Type"] = "text/event-stream; charset=utf-8",
                    ["Cache-Control"] = "no-store",
                    ["X-Accel-Buffering"] = "no"
                }, Encoding.UTF8.GetBytes(ssePayload.ToString()));
            }

            if (Config.MaxLiveStreams > 0 && Volatile.Read(ref _liveStreams) >= Config.MaxLiveStreams)
            {
                return LynResponse.Json(new Dictionary<string, object?> { ["ok"] = false, ["error"] = "Too many live streams" }, 503,
                    new Dictionary<string, string> { ["Cache-Control"] = "no-store", ["Retry-After"] = "5" });
            }

            return LynResponse.Stream("text/event-stream; charset=utf-8", async (stream, outerCt) =>
            {
                Interlocked.Increment(ref _liveStreams);
                using var open = Project.LiveHub.Follow(channels);
                // Also ends a write that blocks because the client stopped reading
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(outerCt);
                limit.CancelAfter(TimeSpan.FromSeconds(30));
                var ct = limit.Token;
                try
                {
                    byte[] initBytes = Encoding.UTF8.GetBytes(ssePayload.ToString());
                    await stream.WriteAsync(initBytes, ct);
                    await stream.FlushAsync(ct);

                    long lastCur = cur;
                    var deadline = DateTime.UtcNow.AddSeconds(25);
                    while (!ct.IsCancellationRequested && DateTime.UtcNow < deadline)
                    {
                        await Task.Delay(250, ct);
                        var (newest, evs) = Project.LiveHub.Read(lastCur, channels);
                        if (evs.Count > 0)
                        {
                            lastCur = newest;
                            string frame = $"id: {lastCur}\nevent: update\ndata: {LynJson.Stringify(new Dictionary<string, object?> { ["cursor"] = lastCur, ["events"] = evs })}\n\n";
                            byte[] fb = Encoding.UTF8.GetBytes(frame);
                            await stream.WriteAsync(fb, ct);
                            await stream.FlushAsync(ct);
                        }
                    }
                }
                catch (OperationCanceledException) when (!outerCt.IsCancellationRequested) { /* time is up */ }
                finally { Interlocked.Decrement(ref _liveStreams); }
            }, 200, new Dictionary<string, string>
            {
                ["Cache-Control"] = "no-store",
                ["X-Accel-Buffering"] = "no"
            });
        }

        var (upTo, events) = Project.LiveHub.Read(afterCursor, channels);
        string etag = LiveHub.EtagFor(channels, upTo); // (of this answer: with a newer one, an event that came since would be a 304)
        string? inm = req.Header("if-none-match");
        if (!string.IsNullOrEmpty(inm) && inm.Trim() == etag)
        {
            return new LynResponse(304, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["ETag"] = etag,
                ["Cache-Control"] = "private, no-cache"
            }, Array.Empty<byte>());
        }

        return LynResponse.Json(
            new Dictionary<string, object?> { ["cursor"] = upTo, ["events"] = events },
            200,
            new Dictionary<string, string> { ["ETag"] = etag, ["Cache-Control"] = "private, no-cache" });
    }

    private LynResponse? ServeStatic(string path)
    {
        string rel = Uri.UnescapeDataString(path).TrimStart('/'); // (a file's name may have letters that an address writes as %C3%BC)
        if (rel.Length == 0 || rel.Contains("..", StringComparison.Ordinal) || rel.Contains('\0') || rel.Contains('\\')) return null;
        // Dotfiles and dot-directories (.env, .git/...) are never served
        foreach (string seg in rel.Split('/'))
            if (seg.StartsWith('.')) return null;

        string root = Path.GetFullPath(Config.PublicDir);
        string full = Path.GetFullPath(Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar)));
        if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal)) return null;
        if (!File.Exists(full)) return null; // (the one look at the disk that a page costs: a file goes before it, also a new one)

        // No symlink on the way: neither the file nor a directory between it and public/ (one could point outside)
        for (string? cur = full; cur is not null && cur.Length > root.Length; cur = Path.GetDirectoryName(cur))
        {
            FileSystemInfo fsi = cur == full ? new FileInfo(cur) : new DirectoryInfo(cur);
            if (fsi.LinkTarget is not null || (fsi.Attributes & FileAttributes.ReparsePoint) != 0) return null;
        }
        var info = new FileInfo(full);

        string ext = info.Extension;
        string ct = MimeTypes.TryGetValue(ext, out var found) ? found : "application/octet-stream";
        var hdrs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Cache-Control"] = Config.Dev ? "no-cache" : "public, max-age=3600"
        };
        if (ext.Equals(".svg", StringComparison.OrdinalIgnoreCase))
            hdrs["Content-Security-Policy"] = "sandbox";

        return LynResponse.Bytes(File.ReadAllBytes(full), ct, 200, hdrs);
    }

    private LynResponse HandleError(Exception err, LynRequest req)
    {
        if (err is LynErrors.ValidationError ve)
            return LynResponse.Json(new Dictionary<string, object?> { ["ok"] = false, ["error"] = ve.Message, ["errors"] = ve.Errors }, 422);
        if (err is LynErrors.HttpError he)
        {
            if (ExpectsJson(req))
                return LynResponse.Json(new Dictionary<string, object?> { ["ok"] = false, ["error"] = he.Message }, he.Status);
            return LynResponse.Html($"<h1>{he.Status}</h1><p>{LynProject.EscHtml(he.Message)}</p>", he.Status);
        }

        string refId = LogUnexpected(err, req);
        if (ExpectsJson(req))
        {
            return LynResponse.Json(new Dictionary<string, object?>
            {
                ["ok"] = false,
                ["error"] = PublicErrorMessage(err, req),
                ["ref"] = refId
            }, 500);
        }

        if (Config.Dev)
        {
            string page = !MaySeeErrors(req) ? DevErrorPage.Plain(refId)
                : DevErrorPage.Render(err, req, refId, err is LynErrors.CompileError ce ? $"{Project.DisplayPath(ce.File)}:{ce.Line}:{ce.Column}" : LynSourceMap.Location(err));
            return LynResponse.Html(page, 500, new Dictionary<string, string> { ["Cache-Control"] = "no-store" });
        }

        return LynResponse.Html($"<h1>500 Internal Server Error</h1><p>Reference: <code>{refId}</code></p>", 500);
    }

    private static bool ExpectsJson(LynRequest req)
    {
        string accept = req.Header("accept") ?? "";
        return accept.Contains("application/json", StringComparison.OrdinalIgnoreCase)
            || req.Path.StartsWith("/api/", StringComparison.Ordinal)
            || req.Path.StartsWith("/_lyn/", StringComparison.Ordinal);
    }

    /// <summary>
    /// Whether an answer may tell what went wrong: in development, to a visitor at this computer. <c>--host 0.0.0.0</c> and
    /// tunnels let others in too; for them the details are in the terminal only.
    /// </summary>
    private bool MaySeeErrors(LynRequest req) => Config.Dev && LocalVisitor.IsLocal(req);

    private string PublicErrorMessage(Exception err, LynRequest req) =>
        err is LynErrors.HttpError or LynErrors.ValidationError ? err.Message
            : (MaySeeErrors(req) ? Mask.Secrets(err.Message) : "Internal server error");

    public static string LogUnexpected(Exception err, LynRequest req)
    {
        string refId = Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant();
        string? where = LynSourceMap.Location(err);
        Console.Error.WriteLine($"[lyn] error ref={refId} {LynResponse.LogSafe(req.Method, 20)} {LynResponse.LogSafe(req.Path)}"
            + (where is not null ? $" at {where}" : "") + "\n  | " + LynResponse.LogBlock(err.ToString()));
        return refId;
    }
}
