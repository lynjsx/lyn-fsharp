using System.Collections;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using LynServer.Auth;
using LynServer.Cache;
using LynServer.Compiler;
using LynServer.Db;
using LynServer.Env;
using LynServer.Http;
using LynServer.Json;
using LynServer.Queue;
using LynServer.Service;
using LynServer.Studio;
using LynServer.Ui;

namespace LynServer;

/// <summary>
/// Lyn Studio at <c>/_lyn/studio</c>: the page every Lyn port serves and the API behind it, which reads the project and can
/// run SQL, sign in as another user and write files. So it answers only the developer at this computer: see
/// <see cref="Refusal"/>. LynApp serves it in development, or where the app asks for it with <see cref="LynApp.UseStudio"/>.
/// </summary>
public sealed class LynStudio
{
    public const string Prefix = "/_lyn/studio";
    /// <summary>Environment variable (or .env): more host names Studio answers to, separated by commas.</summary>
    public const string HostsEnv = "LYN_STUDIO_HOSTS";

    private static readonly Regex Commit = new(@"\A(?:[0-9a-f]{40}|[0-9a-f]{64})\z", RegexOptions.CultureInvariant);

    private readonly LynProject _project;
    private readonly Profiler _profiler;
    private readonly StudioActivity _activity;

    /// <summary>Opens Studio to the requests it returns true for, instead of to this computer only.</summary>
    internal Func<LynRequest, bool>? Guard { get; set; }
    /// <summary>Host names Studio answers to besides localhost, as LYN_STUDIO_HOSTS and lyn.json's "studio_hosts".</summary>
    internal List<string> AllowedHosts { get; set; } = new();
    /// <summary>What the app's Use() middlewares are called.</summary>
    internal Func<List<string>> GlobalMiddlewares { get; set; } = () => new();
    /// <summary>Who is signed in to the app.</summary>
    internal Func<LynRequest, object?> CurrentUser { get; set; } = req => req.User ?? LynAuth.User();
    /// <summary>Signs the browser out of the Admin Console, adding its cookie to the answer.</summary>
    internal Action<LynRequest, LynResponse> SignOutAdmin { get; set; } = (_, _) => { };

    public LynStudio(LynProject project, Profiler profiler)
    {
        _project = project;
        _profiler = profiler;
        _activity = new StudioActivity(project);
    }

    private static readonly Dictionary<string, string> PageHeaders = new()
    {
        ["Cache-Control"] = "no-store", ["X-Content-Type-Options"] = "nosniff", ["X-Frame-Options"] = "DENY", ["Referrer-Policy"] = "no-referrer"
    };

    public LynResponse Handle(LynRequest req) => Refusal(req) ?? Answer(req);

    /// <summary>The answer to a request that <see cref="Refusal"/> had nothing against.</summary>
    internal LynResponse Answer(LynRequest req)
    {
        _activity.Renew();
        string sub = req.Path.StartsWith(Prefix, StringComparison.Ordinal) ? req.Path[Prefix.Length..] : "";
        LynResponse res;
        if (sub is "" or "/") res = LynResponse.Html(SharedUi.StudioPage());
        else if (!sub.StartsWith("/api/", StringComparison.Ordinal)) res = LynResponse.Text("Not Found", 404);
        else
        {
            try { res = Api(sub[5..], req); }
            catch (LynErrors.HttpError e) { res = Error(e.Message, e.Status); }
            catch (Exception e) { res = Error(Mask.Message(e), 500); }
        }
        foreach (var kv in PageHeaders) res.HeaderIfAbsent(kv.Key, kv.Value);
        return res;
    }

    // -----------------------------------------------------------------------------------------------------------------
    // Who may use it

    private static Dictionary<string, object?> Map(params (string Key, object? Value)[] fields) => fields.ToDictionary(f => f.Key, f => f.Value, StringComparer.Ordinal);

    private static LynResponse Ok(params (string Key, object? Value)[] fields) => LynResponse.Json(Map(fields));

    /// <summary>A refusal too can repeat what it was given: every message goes through <see cref="Mask"/>.</summary>
    private static LynResponse Error(string message, int status)
    {
        var res = LynResponse.Json(Map(("error", Mask.Message(message))), status);
        foreach (var kv in PageHeaders) res.HeaderIfAbsent(kv.Key, kv.Value);
        return res;
    }

    /// <summary>
    /// Why a request isn't answered, or null. In order: a Host name that DNS rebinding could use (only localhost,
    /// *.localhost, 127.x, [::1] and the allowed names are answered), a request that another site's page sent, and a visitor
    /// who isn't at this computer (<see cref="LocalVisitor"/>). A <see cref="Guard"/>, or lyn.json's "studio_remote", replaces
    /// the rules about this computer.
    /// </summary>
    internal LynResponse? Refusal(LynRequest req)
    {
        var names = AllowedNames();
        string host = (req.Header("host") ?? "").Trim();
        bool local = Guard is null && !_project.Config.StudioRemote;
        if (host.Length > 0 && !names.Contains(LocalVisitor.HostName(host)) && (local || names.Count > 0) && (Guard is not null || !LocalVisitor.IsLocalHost(host)))
        {
            string shown = LocalVisitor.HostName(host);
            return Error($"Lyn Studio doesn't answer to the host name '{shown}': only to localhost, *.localhost and the names you allow, so that a page on another site"
                + $" can't reach it through DNS rebinding. To open Studio at this name, add {HostsEnv}={shown} to .env.", 403);
        }
        // cross-site, or what no browser sends
        if (req.Header("sec-fetch-site") is { } site && site.Trim().ToLowerInvariant() is not ("same-origin" or "same-site" or "none"))
            return Error("Lyn dev tools do not answer requests from other sites. Open the URL directly.", 403);
        if (ForeignOrigin(req)) return Error("Cross-origin requests to Lyn Studio are not allowed", 403);
        if (Guard is { } guard) return LynAuth.WithUser(CurrentUser(req), () => guard(req)) ? null : Error("Forbidden", 403);
        if (!local || LocalVisitor.IsLocal(req)) return null;
        return Error("Lyn Studio is restricted to localhost unless an explicit guard is configured" + LocalVisitor.Reason(req), 403);
    }

    private HashSet<string> AllowedNames() =>
        AllowedHosts.Concat(_project.Config.StudioHosts).Concat((LynEnv.Get(HostsEnv) ?? "").Split(','))
            .Where(h => !string.IsNullOrWhiteSpace(h)).Select(LocalVisitor.HostName).ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// An Origin that isn't this host. A browser may send "null" for Studio's own POST (its page has the referrer policy
    /// no-referrer); that is accepted only with the X-Lyn-Studio header, which another site can't send without a preflight
    /// Lyn never answers.
    /// </summary>
    internal static bool ForeignOrigin(LynRequest req, string header = "x-lyn-studio")
    {
        if (req.Header("origin")?.Trim() is not { } origin || (origin == "null" && req.Header(header) == "1")) return false;
        return !Uri.TryCreate(origin, UriKind.Absolute, out var o) || o.Host.Length == 0
            || !Uri.TryCreate($"{o.Scheme}://{(req.Header("host") ?? "").Trim()}", UriKind.Absolute, out var here)
            || o.Port != here.Port || !o.IdnHost.TrimEnd('.').Equals(here.IdnHost.TrimEnd('.'), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>What changes something or answers with a secret: a POST, made by Studio's own page.</summary>
    private static LynResponse Mutation(LynRequest req, Func<LynResponse> action) =>
        req.Method != "POST" ? LynResponse.Json(Map(("error", "Method Not Allowed")), 405, new Dictionary<string, string> { ["Allow"] = "POST" }) : StudioCall(req, action);

    /// <summary>A request of Studio's own page: it has the X-Lyn-Studio header, and nothing says that another site sent it.</summary>
    private static LynResponse StudioCall(LynRequest req, Func<LynResponse> action)
    {
        if (req.Header("x-lyn-studio") != "1") return Error("Missing X-Lyn-Studio header", 403);
        if (req.Header("sec-fetch-site") is { } site && site.Trim().ToLowerInvariant() is not ("same-origin" or "none"))
            return Error("Cross-site requests to Lyn Studio are not allowed", 403);
        return action();
    }

    /// <summary>A page Studio shows in a frame, which can't send a header: the browser must say the request is Studio's own.</summary>
    private static LynResponse Frame(LynRequest req, Func<LynResponse> action) =>
        req.Header("sec-fetch-site")?.Trim().Equals("same-origin", StringComparison.OrdinalIgnoreCase) == true ? action()
            : LynResponse.Text("Lyn Studio only shows this page inside Studio itself (it needs a browser that sends Sec-Fetch-Site: same-origin).", 403);

    // -----------------------------------------------------------------------------------------------------------------
    // The API

    private LynResponse Api(string action, LynRequest req) => action switch
    {
        "overview" => LynResponse.Json(Overview()),
        "routes" => LynResponse.Json(Routes()),
        "graph" => LynResponse.Json(_project.Graph()),
        "services" => LynResponse.Json(Services()),
        "middlewares" => LynResponse.Json(Middlewares()),
        "impersonation" => LynResponse.Json(Accounts(req)),
        "impersonation/start" => Mutation(req, () => Impersonate(req)),
        "impersonation/stop" => Mutation(req, () => StopImpersonating(req)),
        "env/reveal" => Mutation(req, () => RevealEnv(req)),
        "db/connections" => LynResponse.Json(Connections()),
        "db/tables" => LynResponse.Json(DbTables(req)),
        "db/rows" => DbRows(req),
        "db/query" => Mutation(req, () => DbQuery(req)),
        "migrations" => LynResponse.Json(Migrations(req)),
        "migrations/run" => Mutation(req, () => Migrate(req, "applied", m => m.Up())),
        "migrations/rollback" => Mutation(req, () => Migrate(req, "rolledBack", m => m.DownBatch())),
        "queue" => LynResponse.Json(Queue()),
        "queue/work" => Mutation(req, () => QueueWork(req)),
        "queue/retry" => Mutation(req, () => QueueRetry(req)),
        "queue/forget" => Mutation(req, () => QueueForget(req)),
        "cache" => LynResponse.Json(Cache()),
        "cache/forget" => Mutation(req, () => CacheForget(req)),
        "cache/flush" => Mutation(req, () =>
        {
            LynCache.Flush();
            return Ok(("ok", true));
        }),
        "profiler" => Ok(("entries", _profiler.Entries())),
        "profiler/clear" => Mutation(req, () =>
        {
            _profiler.Clear();
            return Ok(("ok", true));
        }),
        "ui/catalog" => LynResponse.Json(UiCatalog()),
        // These fetch code from GitHub (and the demo runs it): another site's <img> or <script> must not start one
        "ui/remote" => StudioCall(req, () => UiRemote(req)),
        "ui/remote/preview" => StudioCall(req, () => UiPreview(req)),
        "ui/remote/demo" => Frame(req, () => UiDemo(req)),
        "ui/remote/install" => Mutation(req, () => UiRemoteInstall(req)),
        "ui/add" => Mutation(req, () => UiAdd(req)),
        "ui/crud" => Mutation(req, () => UiCrud(req)),
        "ui/export" => Mutation(req, () => UiExport(req)),
        "ui/install" => Mutation(req, () => UiInstall(req)),
        "diagnostics" => LynResponse.Json(Diagnostics()),
        // What the app sent to people: only for Studio's own page
        "live" => StudioCall(req, () => LynResponse.Json(_activity.Live())),
        "live/send" => Mutation(req, () => LynResponse.Json(_activity.Send(Body(req)))),
        "schedules" => LynResponse.Json(_activity.Schedules()),
        "schedules/run" => Mutation(req, () => LynResponse.Json(_activity.Run(Body(req)))),
        "mail" when PortInfo.KeepsMail => StudioCall(req, () => LynResponse.Json(_activity.Mail())),
        "mail/message" when PortInfo.KeepsMail => StudioCall(req, () => LynResponse.Json(_activity.Message(req.Query("id")))),
        "mail/clear" when PortInfo.KeepsMail => Mutation(req, () => LynResponse.Json(_activity.ClearMail())),
        _ => Error("Unknown studio endpoint", 404)
    };

    /// <summary>The JSON object a call sends; an empty body has no fields.</summary>
    internal static Dictionary<string, object?> Body(LynRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.RawBody())) return new();
        try { return LynJson.Parse(req.RawBody()) as Dictionary<string, object?> ?? throw new LynErrors.HttpError("Send a JSON object", 400); }
        catch (System.Text.Json.JsonException) { throw new LynErrors.HttpError("Send a JSON object", 400); }
    }

    /// <summary>A text field of a JSON body, trimmed; "" when it isn't there. A list, an object or a boolean isn't converted: 422.</summary>
    internal static string Text(Dictionary<string, object?> body, string key) => body.GetValueOrDefault(key) switch
    {
        null => "",
        string s => s.Trim(),
        (int or long or double or decimal) and var n => LynJson.NumberText(n) ?? Convert.ToString(n, CultureInfo.InvariantCulture)!,
        _ => throw new LynErrors.HttpError($"\"{key}\" must be text", 422)
    };

    /// <summary>On only for true, or 1: what switches something on (overwriting a file) must not do so by its type.</summary>
    internal static bool Flag(Dictionary<string, object?> body, string key) => body.GetValueOrDefault(key) switch
    {
        true or 1 or "1" => true,
        null or false or 0 or "" or "0" => false,
        _ => throw new LynErrors.HttpError($"\"{key}\" must be true or false", 422)
    };

    private static int WholeNumber(Dictionary<string, object?> body, string key, int def, int min, int max)
    {
        if (body.GetValueOrDefault(key) is null) return def;
        return long.TryParse(Text(body, key), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long n) ? (int)Math.Clamp(n, min, max)
            : throw new LynErrors.HttpError($"\"{key}\" must be a whole number", 422);
    }

    private static int Number(string? v, int def, int min, int max) =>
        double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out double n) && !double.IsNaN(n) ? (int)Math.Clamp(n, min, max) : def;

    private string RelPath(string? file) => string.IsNullOrEmpty(file) ? "" : _project.DisplayPath(file);

    /// <summary>Compiles the project again when a file changed. Its errors go to the caller.</summary>
    private double Refresh()
    {
        var clock = Stopwatch.StartNew();
        if (_project.ReloadIfChanged()) RecordCompile();
        return clock.Elapsed.TotalMilliseconds;
    }

    private void RecordCompile() => _profiler.RecordCompile(_project.LastBuildMs, _project.CompiledFiles.Count, _project.CompiledFiles.Count);

    private Dictionary<string, object?> Overview()
    {
        double refreshMs = 0;
        // The page needs this answer to start: what doesn't compile is under Diagnostics
        try { refreshMs = Refresh(); } catch (LynErrors.CompileError) { /* the last good build is described */ }
        var comps = _project.Components.Values.ToList();
        int interactive = comps.Count(c => c.Meta?.Interactive == true);
        var entries = _profiler.Entries();
        var tables = Tables();
        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["root"] = _project.Config.Root,
            ["navigation"] = _project.Config.Navigation,
            ["filesCount"] = _project.Config.SourceFiles().Count,
            ["componentsCount"] = comps.Count,
            ["interactiveComponentsCount"] = interactive,
            ["staticComponentsCount"] = comps.Count - interactive,
            ["pagesCount"] = _project.PageRoutes.Count,
            ["endpointsCount"] = _project.Endpoints.Count,
            ["serverFunctionsCount"] = Functions().Count,
            ["dbConnected"] = tables is not null,
            // Also of one that is down: what is wrong with it is said where its tables are
            ["dbDriver"] = Driver(LynDb.Registered().FirstOrDefault(c => c.Name == Default).Dialect),
            ["tablesCount"] = tables?.Count ?? 0,
            ["recentRequests"] = entries.Count,
            ["recentErrors"] = entries.Count(e => (int)e["status"]! >= 500 || e["error"] is not null),
            ["lastCompile"] = _profiler.LastCompile(),
            ["refreshMs"] = Profiler.Round(refreshMs),
            ["env"] = EnvRows(),
            ["framework"] = PortInfo.Framework(_project.Config.Extension),
            ["features"] = PortInfo.StudioFeatures(),
            ["text"] = PortInfo.StudioText()
        };
    }

    /// <summary>The server functions that a browser can call, by name.</summary>
    private List<Runtime.ServerRegistry.Entry> Functions() => _project.ServerRegistry.All().Where(f => f.CalledFromBrowser).OrderBy(f => f.Name, StringComparer.Ordinal).ToList();

    /// <summary>The database's tables; null without a database, or when it doesn't answer (the Database tab says why).</summary>
    private static List<string>? Tables()
    {
        try { return Open(null)?.TableNames(); }
        catch (Exception) { return null; }
    }

    private static string? Driver(LynDb.SqlDialect? of) => of?.ToString().ToLowerInvariant();

    // Environment

    /// <summary>
    /// What .env gave the app, by name. A secret's value has its middle hidden (<see cref="LynEnv.MaskMiddle"/>); a URL's
    /// password in another value is hidden as in <see cref="RedactValue"/>. The full value of a masked one is never here, only
    /// in <c>env/reveal</c>.
    /// </summary>
    internal static List<Dictionary<string, object?>> EnvRows() => LynEnv.FromFiles().Select(kv =>
    {
        bool secret = Mask.IsSecretName(kv.Key);
        string shown = secret ? LynEnv.MaskMiddle(kv.Value) : RedactValue(kv.Value);
        return Map(("key", kv.Key), ("value", shown), ("masked", secret || shown != kv.Value));
    }).ToList();

    private static LynResponse RevealEnv(LynRequest req)
    {
        string key = Text(Body(req), "key");
        return LynEnv.LoadedValue(key) is { } value ? Ok(("key", key), ("value", value)) : Error("Unknown .env variable", 404);
    }

    /// <summary>Masks the secrets in a value whose name looks harmless (MIRROR=postgres://u:p@db/x).</summary>
    public static string RedactValue(string? v) => Mask.Secrets(v);

    // Routes, services, middleware

    private Dictionary<string, object?> Routes()
    {
        Refresh();
        return Map(
            ("pages", _project.PageRoutes.Select(r => Map(("method", "GET"), ("path", r.Pattern), ("component", r.Comp), ("layouts", r.Layouts),
                ("attributes", Attributes.Of(_project.Components.GetValueOrDefault(r.Comp))))).ToList()),
            ("endpoints", _project.Endpoints.Select(ep => Map(("method", string.Join("|", ep.Methods)), ("path", ep.Pattern), ("function", ep.Name),
                ("params", Params(ep.FnParams)), ("attributes", Attributes.Of(ep)))).ToList()),
            ("serverFunctions", Functions().Select(fn => Map(("function", fn.Name), ("path", RelPath(fn.File)), ("line", fn.Line),
                ("callers", _project.CompiledFiles.Where(f => f.Value.BrowserCalls.Contains(fn.Name)).Select(f => _project.DisplayPath(f.Key)).ToList()),
                ("params", Params(fn.Params)), ("signature", Attributes.Signature(fn.Name, fn.Params)), ("attributes", Attributes.Of(fn)))).ToList()));
    }

    private static List<Dictionary<string, object?>> Params(IEnumerable<Analyzer.Param> of) =>
        of.Select(p => Map(("name", p.Name), ("type", p.Type), ("optional", p.DefaultExpr is not null))).ToList();

    private static Dictionary<string, object?> Services() => Map(("self", LynService.SelfName()), ("services", LynService.Describe().Select(s =>
    {
        var urls = s.Urls.Select(RedactValue).ToList();
        return Map(("name", s.Name), ("url", urls.FirstOrDefault() ?? ""), ("urls", urls), ("replicas", urls.Count), ("prefixes", new[] { s.Name }),
            ("timeoutSeconds", s.TimeoutSeconds), ("retries", Math.Max(0, urls.Count - 1)), ("signed", s.Signed));
    }).ToList()));

    private Dictionary<string, object?> Middlewares()
    {
        Refresh();
        var matrix = new List<Dictionary<string, object?>>();
        void Row(string kind, string method, string target, string symbol, List<string> names, bool guarded) =>
            matrix.Add(Map(("kind", kind), ("method", method), ("target", target), ("symbol", symbol), ("middlewares", names), ("protected", guarded)));
        foreach (var r in _project.PageRoutes)
        {
            var c = _project.Components.GetValueOrDefault(r.Comp);
            // A layout's guards cover the pages in it
            var names = new List<string>();
            bool guarded = c is not null && Attributes.IsProtected(c.Auth, c.Permissions);
            foreach (string layout in r.Layouts)
            {
                if (_project.Components.GetValueOrDefault(layout) is not { } l) continue;
                names.AddRange(Attributes.Of(l).Select(a => $"{a} on {layout}"));
                guarded |= Attributes.IsProtected(l.Auth, l.Permissions);
            }
            names.AddRange(Attributes.Of(c));
            Row("page", "GET", r.Pattern, r.Comp, names, guarded);
        }
        foreach (var ep in _project.Endpoints) Row("endpoint", string.Join("|", ep.Methods), ep.Pattern, ep.Name, Attributes.Of(ep), Attributes.IsProtected(ep.Auth, ep.Permissions));
        foreach (var fn in Functions()) Row("rpc", "RPC", fn.Name + "()", fn.Name, Attributes.Of(fn), Attributes.IsProtected(fn.Auth, fn.Permissions));
        return Map(("global", GlobalMiddlewares()), ("builtin", PortInfo.BuiltinMiddlewares()), ("routes", matrix));
    }

    // Sign in as

    private Dictionary<string, object?> Accounts(LynRequest req)
    {
        var shown = Who(req);
        AccountsCanBeRead();
        // The page sends an account back by its "id", whatever the table calls that column
        shown["accounts"] = LynAuth.ImpersonatableAccounts(50).Select(LynAuth.WithId).Where(a => a.GetValueOrDefault("id") is not (null or "" or DBNull)).ToList();
        return shown;
    }

    /// <summary>A database that doesn't answer isn't one without accounts.</summary>
    private static void AccountsCanBeRead()
    {
        if (!LynAuth.HasAccountsResolver) Open(null);
    }

    private Dictionary<string, object?> Who(LynRequest req)
    {
        object? user = req.Impersonated ?? CurrentUser(req);
        return Map(
            ("currentUser", user is null ? null : LynAuth.WithId(LynAuth.StripPassword(user as Dictionary<string, object?> ?? Map((LynAuth.IdColumn, user.ToString()))))),
            ("isImpersonating", req.Impersonated is not null),
            ("impersonatorId", req.Impersonated is null ? null : IdOf(req.OwnUser)));
    }

    private static object? IdOf(object? user) => (user is Dictionary<string, object?> u ? u.GetValueOrDefault(LynAuth.IdColumn) : user) switch
    {
        null => null,
        (int or long) and var n => n,
        var id => Convert.ToString(id, CultureInfo.InvariantCulture)
    };

    private LynResponse Impersonate(LynRequest req)
    {
        string id = Text(Body(req), "id"), email = Text(Body(req), "email");
        if (id.Length == 0 && email.Length == 0) return Error("Specify an account id or email to impersonate", 400);
        AccountsCanBeRead();
        // Ids are compared as texts; an account past the listed ones is found too
        var account = id.Length > 0 ? LynAuth.FindAccount(id)
            : LynAuth.AccountByEmail(email);
        if (account?.GetValueOrDefault(LynAuth.IdColumn) is not { } of) return Error($"No account has this {(id.Length == 0 ? "email" : "id")}", 404);
        object? own = req.Impersonated is null ? CurrentUser(req) : req.OwnUser;
        req.Impersonated = account;
        req.User = own;
        return Impersonation.Start(req, SignedInAs(req), Convert.ToString(of, CultureInfo.InvariantCulture)!);
    }

    /// <summary>Gives the browser its own user back. Without a "sign in as" to stop, the button is a sign-out.</summary>
    private LynResponse StopImpersonating(LynRequest req)
    {
        if (req.Impersonated is not null)
        {
            req.Impersonated = null;
            return LynAuth.WithUser(req.OwnUser, () => Impersonation.End(req, SignedInAs(req)));
        }
        req.User = null;
        var res = LynAuth.WithUser(null, () => Impersonation.End(req, Ok(("ok", true), ("currentUser", null), ("isImpersonating", false), ("impersonatorId", null))));
        Impersonation.SignOut(req, res);
        SignOutAdmin(req, res);
        return res;
    }

    private LynResponse SignedInAs(LynRequest req)
    {
        var shown = Map(("ok", true));
        foreach (var kv in Who(req)) shown[kv.Key] = kv.Value;
        return LynResponse.Json(shown);
    }

    // Database

    private const string NotConnected = "Database is not connected";

    private static List<Dictionary<string, object?>> Columns(IEnumerable<LynDb.Conn.ColumnInfo> of) =>
        of.Select(c => Map(("name", c.Name), ("type", c.Type), ("nullable", c.Nullable), ("default", c.Default), ("pk", c.PrimaryKey))).ToList();

    /// <summary>How long Studio waits for a database to open.</summary>
    internal static TimeSpan OpenWait = TimeSpan.FromSeconds(5);

    private static Dictionary<string, object?> Connections()
    {
        var all = LynDb.Registered().OrderBy(c => c.Name != Default).ThenBy(c => c.Name, StringComparer.Ordinal).ToList();
        return Map(("default", LynDb.HasConnection() ? Default : null),
            ("connections", all.Select(c => Map(("name", c.Name), ("driver", Driver(c.Dialect)))).ToList()));
    }

    private const string Default = "default";

    /// <summary>
    /// The connection of this name, opened; null, "" and "default" are the app's default one, and null comes back when it has
    /// none. Another name must be one of the app's.
    /// </summary>
    private static LynDb.Conn? Open(string? name)
    {
        string wanted = string.IsNullOrEmpty(name) ? Default : name;
        if (!LynDb.HasConnection(wanted))
            return string.IsNullOrEmpty(name) ? null : throw new LynErrors.HttpError($"No connection is called \"{Mask.Cut(name, 100)}\"", 404);
        // On a thread of its own: some drivers wait for minutes, and can't be told to stop
        var opening = Task.Run(() =>
        {
            var conn = LynDb.Connection(wanted);
            conn.Open();
            return conn;
        });
        try
        {
            if (opening.Wait(OpenWait)) return opening.Result;
        }
        catch (AggregateException e) { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(e.InnerException!); }
        _ = opening.ContinueWith(t => t.Exception, TaskScheduler.Default); // (looked at, or it counts as unobserved)
        throw new TimeoutException($"The database didn't open within {OpenWait.TotalSeconds:0.#} seconds");
    }

    /// <summary>The "connection" of a body. Compared exactly, so not trimmed.</summary>
    private static string? Chosen(Dictionary<string, object?> body) => body.GetValueOrDefault("connection") as string ?? Text(body, "connection");

    private static bool IsDefault(string? name) => name is null or "" or Default;

    private static Dictionary<string, object?> DbTables(LynRequest req)
    {
        string? name = req.Query("connection");
        if (Open(name) is not { } db) return Map(("connected", false), ("tables", Array.Empty<object>()));
        return Map(("connected", true), ("driver", Driver(db.Dialect)), ("tables", db.TableNames().Select(table =>
        {
            // Nothing is counted in another database: a reporting one can have tables of billions
            try { return Map(("name", table), ("rows", IsDefault(name) ? db.RowCount(table) : null), ("columns", Columns(db.ColumnDetails(table)))); }
            catch (Exception e) // no permission, a missing extension: the other tables are still shown
            {
                return Map(("name", table), ("rows", null), ("columns", Array.Empty<object>()), ("error", Mask.Message(e)));
            }
        }).ToList()));
    }

    private static LynResponse DbRows(LynRequest req)
    {
        if (Open(req.Query("connection")) is not { } db) return Error(NotConnected, 400);
        if (req.Query("table") is not { } table || !db.TableNames().Contains(table)) return Error("Unknown table", 404);
        int perPage = Number(req.Query("perPage"), 25, 1, 100);
        long total = db.RowCount(table), last = Math.Max(1, (total + perPage - 1) / perPage);
        long page = Math.Min(last, Number(req.Query("page"), 1, 1, int.MaxValue));
        var columns = db.ColumnDetails(table);
        return Ok(("items", Shown(db.PageOf(table, columns, page, perPage), false)), ("total", total), ("page", page), ("perPage", perPage), ("lastPage", last),
            ("hasMore", page < last), ("columns", Columns(columns)));
    }

    private const long MaxSafe = 9007199254740991;

    /// <summary>
    /// Rows as the page can show them: a browser would round a whole number beyond 2^53, so it goes as text, and binary
    /// values as a text that says so.
    /// </summary>
    /// <param name="untyped">The rows are the sqlite3 program's, whose columns have no type to ask for.</param>
    private static List<Dictionary<string, object?>> Shown(List<Dictionary<string, object?>> rows, bool untyped) => rows.Select(row =>
        row.ToDictionary(c => c.Key, c => c.Value switch
        {
            DBNull => null,
            long n and (> MaxSafe or < -MaxSafe) => n.ToString(CultureInfo.InvariantCulture),
            ulong n and > MaxSafe => n.ToString(CultureInfo.InvariantCulture),
            double d when LynJson.NumberText(d) is { } exact && (Math.Abs(d) > MaxSafe || !double.IsFinite(d)) => exact,
            double d when !double.IsFinite(d) => d.ToString(CultureInfo.InvariantCulture),
            float f when !float.IsFinite(f) => f.ToString(CultureInfo.InvariantCulture),
            byte[] bytes => Binary(bytes),
            string s when untyped => BinaryOrText(s),
            null or bool or string or int or long or double or float or short or byte => c.Value,
            DateTime d => d.ToString(d.TimeOfDay == TimeSpan.Zero ? "yyyy-MM-dd" : "yyyy-MM-dd HH:mm:ss.FFFFFF", CultureInfo.InvariantCulture),
            IEnumerable list => LynJson.Stringify(Profiler.Sanitize(list)),
            IFormattable v => v.ToString(null, CultureInfo.InvariantCulture),
            var v => v.ToString()
        }, StringComparer.Ordinal)).ToList();

    private static string Binary(byte[] bytes) =>
        string.Create(CultureInfo.InvariantCulture, $"binary, {bytes.Length} bytes: 0x{Convert.ToHexStringLower(bytes.AsSpan(0, Math.Min(32, bytes.Length)))}{(bytes.Length > 32 ? "..." : "")}");

    /// <summary>
    /// The sqlite3 program writes a BLOB as text. Text with control characters that no text has, or with characters that
    /// weren't UTF-8, is taken for one.
    /// </summary>
    private static string BinaryOrText(string text) =>
        text.Any(c => c < ' ' && c is not ('\t' or '\n' or '\r' or '\f' or '\u001b') || c is >= '\u007f' and < '\u00a0' or '\ufffd')
            ? $"binary, about {text.Length} bytes (SELECT hex(...) shows them)" : text;

    private static LynResponse DbQuery(LynRequest req)
    {
        var body = Body(req);
        if (Open(Chosen(body)) is not { } db) return Error(NotConnected, 400);
        string sql = Text(body, "sql");
        if (sql.Length == 0) return Error("SQL query is required", 400);
        if (body.GetValueOrDefault("allowWrite") is not (null or bool)) return Error("\"allowWrite\" must be true or false", 422);
        string? problem = SqlGuard.Problem(sql, db.Dialect);
        if (problem is not null && body.GetValueOrDefault("allowWrite") is not true)
            return Error($"Not run, because {problem}. To run it anyway, enable \"Allow write queries\"", 403);
        var clock = Stopwatch.StartNew();
        if (problem is not null)
        {
            long affected = db.Statement(sql, out bool leftOpen);
            return leftOpen ? Error("This began a transaction and didn't end it, so what it did since then was rolled back", 422)
                : Ok(("type", "statement"), ("affected", affected), ("durationMs", Profiler.Round(clock.Elapsed.TotalMilliseconds)));
        }
        var (rows, count) = SqlGuard.Select(db, sql, 200);
        return Ok(("type", "select"), ("rows", Shown(rows, !db.IsAdo)), ("count", count), ("durationMs", Profiler.Round(clock.Elapsed.TotalMilliseconds)));
    }

    private Dictionary<string, object?> Migrations(LynRequest req)
    {
        string? name = req.Query("connection");
        return Open(name) is not { } db ? Map(("connected", false), ("migrations", Array.Empty<object>()))
            : Map(("connected", true), ("directory", _project.Config.MigrationsDir), ("runnable", IsDefault(name)), ("migrations", new LynDb.Migrator(db).AddFrom(_project).History()));
    }

    /// <summary>
    /// On the default connection only: a migration may name none (LynDb.Table("...")), and every other request of this moment
    /// uses the default one too, so no other can stand in for it.
    /// </summary>
    private LynResponse Migrate(LynRequest req, string what, Func<LynDb.Migrator, List<string>> run)
    {
        string? name = Chosen(Body(req));
        if (Open(name) is not { } db) return Error(NotConnected, 400);
        if (!IsDefault(name)) return Error("This app's migrations run on the default connection only", 422);
        Refresh(); // a migration written a moment ago
        var migrator = new LynDb.Migrator(db).AddFrom(_project);
        var done = run(migrator);
        return Ok(("ok", true), (what, done), ("migrations", migrator.History()));
    }

    // Jobs

    private static Dictionary<string, object?> Queue()
    {
        var q = LynQueue.Default;
        // A job's payload may hold a password or a token: hidden here, as in the profiler
        List<Dictionary<string, object?>> Readable(List<Dictionary<string, object?>> jobs, bool asText)
        {
            foreach (var j in jobs) j["payload"] = asText ? LynJson.Stringify(Profiler.Sanitize(j["payload"])) : Profiler.Sanitize(j["payload"]);
            return Masked(jobs, "lastError", "error_message", "trace");
        }
        // A job's own message can repeat an address with its password; masked, but whole
        static List<Dictionary<string, object?>> Masked(List<Dictionary<string, object?>> of, params string[] fields)
        {
            foreach (var row in of)
                foreach (string f in fields)
                    if (row.GetValueOrDefault(f) is string text) row[f] = Mask.Secrets(text);
            return of;
        }
        return Map(("connected", true), ("initialized", true), ("stats", q.Counts()), ("jobs", Readable(q.OpenJobs(50), false)),
            ("failed", Readable(q.FailedJobs(50), true)), ("progress", Masked(q.RecentProgress(25), "message", "error")));
    }

    private static LynResponse QueueWork(LynRequest req)
    {
        var q = LynQueue.Default;
        string queue = Text(Body(req), "queue");
        int most = WholeNumber(Body(req), "maxJobs", 25, 1, 100), processed = 0;
        // Lyn F# has one queue, "default"
        if (queue.Length == 0 || queue.Split(',', StringSplitOptions.TrimEntries).Contains("default"))
            while (processed < most && q.WorkNext() is not null) processed++;
        return Ok(("ok", true), ("processed", processed), ("stats", q.Counts()));
    }

    private const string WhichJob = "Specify a failed job id or all=true";

    private static LynResponse QueueRetry(LynRequest req)
    {
        var q = LynQueue.Default;
        if (Flag(Body(req), "all")) return Ok(("ok", true), ("retried", q.RetryAll()), ("stats", q.Counts()));
        string id = Text(Body(req), "id");
        if (id.Length == 0) return Error(WhichJob, 400);
        return q.Retry(id) ? Ok(("ok", true), ("retried", 1), ("jobId", id), ("stats", q.Counts())) : Error($"No failed job has the id {id}", 404);
    }

    private static LynResponse QueueForget(LynRequest req)
    {
        var q = LynQueue.Default;
        if (Flag(Body(req), "all")) return Ok(("ok", true), ("removed", q.ForgetAll()), ("stats", q.Counts()));
        string id = Text(Body(req), "id");
        if (id.Length == 0) return Error(WhichJob, 400);
        return q.Forget(id) ? Ok(("ok", true), ("removed", 1), ("stats", q.Counts())) : Error($"No failed job has the id {id}", 404);
    }

    // Cache

    /// <summary>The keys, never the values: those may be what one visitor saw.</summary>
    private static Dictionary<string, object?> Cache()
    {
        var entries = new List<Dictionary<string, object?>>();
        string? problem = null;
        try { entries.AddRange(((LynCache.Store as LynCache.IListing)?.Entries(200) ?? new()).Select(e => Map(("key", e.Key), ("bytes", e.Bytes), ("expiresAt", e.ExpiresAt)))); }
        catch (Exception e) { problem = Mask.Message(e); }
        return Map(("store", LynCache.Store.GetType().Name), ("listed", LynCache.Store is LynCache.IListing), ("entries", entries),
            ("now", DateTimeOffset.UtcNow.ToUnixTimeSeconds()), ("error", problem));
    }

    private static LynResponse CacheForget(LynRequest req)
    {
        // Not trimmed: the key is what the list showed
        if (Body(req).GetValueOrDefault("key") is not (null or string)) return Error("\"key\" must be text", 422);
        if (Body(req).GetValueOrDefault("key") is not string { Length: > 0 } key) return Error("Missing key", 422);
        LynCache.Forget(key);
        return Ok(("ok", true));
    }

    // Components

    private string ComponentsDir => _project.Config.ComponentsDir();

    /// <summary>The C# namespace that .lynfs code compiles into, whatever folder a file is in.</summary>
    private const string Namespace = "Lyn.Compiled";

    /// <summary>The name may come from somebody's registry.json: only one that a component can have is looked up.</summary>
    private bool Installed(string? name) => name is not null && Regex.IsMatch(name, @"\A[A-Za-z0-9_-]+\z") && File.Exists(SourceFile.Target(Path.Combine(ComponentsDir, name), null));

    private Dictionary<string, object?> UiCatalog() => Map(
        ("catalog", UiKit.Catalog.Select(c => Map(("name", c.Name), ("version", c.Version), ("category", c.Category), ("description", c.Summary), ("tags", c.Tags),
            ("installed", Installed(c.Name)))).ToList()),
        ("componentsDir", _project.DisplayPath(ComponentsDir)), ("componentsNamespace", Namespace),
        ("tables", (Tables() ?? new()).Where(t => !t.StartsWith("lyn_", StringComparison.Ordinal)).ToList()),
        ("files", _project.Config.SourceFiles().Select(_project.DisplayPath).ToList()));

    private static string Repo(string? v) => string.IsNullOrWhiteSpace(v) ? RemoteRegistry.DefaultRepo : v.Trim();

    private static string Branch(string? v) => string.IsNullOrWhiteSpace(v) ? RemoteRegistry.DefaultBranch : v.Trim();

    private LynResponse UiRemote(LynRequest req)
    {
        var shown = new Dictionary<string, object?>(RemoteRegistry.List(Repo(req.Query("repo")), Branch(req.Query("branch")), _project.Config.CacheDir, req.Query("refresh") == "1"));
        shown["items"] = ((IEnumerable)shown["items"]!).Cast<Dictionary<string, object?>>()
            .Select(item => new Dictionary<string, object?>(item) { ["installed"] = Installed(item.GetValueOrDefault("name") as string) }).ToList();
        shown["componentsDir"] = _project.DisplayPath(ComponentsDir);
        shown["componentsNamespace"] = Namespace;
        return LynResponse.Json(shown);
    }

    private static LynResponse UiPreview(LynRequest req) =>
        string.IsNullOrWhiteSpace(req.Query("file")) ? Error("File parameter is required", 400)
            : LynResponse.Json(RemoteRegistry.ReadFile(req.Query("file"), Repo(req.Query("repo")), Branch(req.Query("branch"))).ToMap());

    /// <summary>
    /// The demo of a component of the online registry, as a page. It is somebody else's code: <see cref="RemoteDemo"/> runs it
    /// in a process of its own, and the browser keeps the page apart from Studio (its scripts don't have Studio's origin).
    /// </summary>
    private static LynResponse UiDemo(LynRequest req)
    {
        string file = (req.Query("file") ?? "").Trim(), demo = (req.Query("demo") ?? "").Trim();
        LynResponse res;
        try
        {
            if (file.Length == 0 || demo.Length == 0) res = LynResponse.Text("Both file and demo parameters are required", 400);
            else
            {
                string repo = Repo(req.Query("repo"));
                var component = RemoteRegistry.ReadFile(file, repo, Branch(req.Query("branch")));
                // The same commit, also when the branch moves between the two
                var shown = RemoteRegistry.ReadFile(demo, repo, component.Commit);
                res = LynResponse.Html(RemoteDemo.Page(Path.GetFileName(file).Split('.')[0] + " Demo", component.Source, shown.Source));
            }
        }
        catch (Exception e) { res = LynResponse.Text(Mask.Message(e), e is LynErrors.HttpError refused ? refused.Status : 500); } // shown in the frame, as text
        // An error too (it may repeat the demo's own words): also right when it is opened by itself
        res.Headers["Cache-Control"] = "no-store";
        res.Headers["Content-Security-Policy"] = "sandbox allow-scripts; frame-ancestors 'self'; form-action 'none'; base-uri 'none'";
        res.Headers["X-Frame-Options"] = "SAMEORIGIN";
        res.Headers["X-Content-Type-Options"] = "nosniff";
        res.Headers["Referrer-Policy"] = "no-referrer";
        return res;
    }

    /// <summary>After a file was written: a mistake in it is Diagnostics' business, not a failed installation.</summary>
    private LynResponse Written(params (string Key, object? Value)[] fields)
    {
        try { Refresh(); } catch (LynErrors.CompileError) { /* see Diagnostics */ }
        return Ok(fields);
    }

    private LynResponse UiRemoteInstall(LynRequest req)
    {
        var body = Body(req);
        string file = Text(body, "file"), commit = Text(body, "commit");
        if (file.Length == 0) return Error("Component file is required", 400);
        // The commit the developer looked at, not what the branch points to by now
        if (body.GetValueOrDefault("commit") is not null && !Commit.IsMatch(commit)) return Error("\"commit\" must be a full commit id (40 or 64 hex digits)", 422);
        var done = RemoteRegistry.InstallPinned(file, ComponentsDir, Repo(Text(body, "repo")), Branch(Text(body, "branch")), commit.Length == 0 ? null : commit, Flag(body, "force"), _project);
        return Written(("ok", true), ("path", _project.DisplayPath(done.Path)), ("namespace", Namespace), ("commit", done.Commit), ("sha256", done.Sha256));
    }

    private LynResponse UiAdd(LynRequest req)
    {
        string name = Text(Body(req), "name");
        if (name.Length == 0) return Error("Component name is required", 400);
        string path = UiKit.Add(name, ComponentsDir, Flag(Body(req), "force"), _project);
        return Written(("ok", true), ("path", _project.DisplayPath(path)), ("namespace", Namespace));
    }

    private LynResponse UiCrud(LynRequest req)
    {
        var body = Body(req);
        string model = Text(body, "model"), fields = Text(body, "fields");
        if (model.Length == 0) return Error("Model or table name is required", 400);
        var r = CrudScaffold.Generate(_project, model, fields.Length == 0 ? null : CrudScaffold.ParseFields(fields), Flag(body, "virtual"), Flag(body, "auth"), Flag(body, "force"));
        var made = new List<(string, object?)>
        {
            ("ok", true), ("path", _project.DisplayPath(r.Path)), ("component", r.Component), ("table", r.Table), ("route", r.Route), ("mode", r.Mode)
        };
        if (r.Migration is not null) made.Add(("migration", _project.DisplayPath(r.Migration))); // the table isn't there yet: migrations/run makes it
        return Written(made.ToArray());
    }

    /// <summary>A project file as a bundle. Only the project's own .lynfs files: the path comes from the page.</summary>
    private LynResponse UiExport(LynRequest req)
    {
        var body = Body(req);
        string wanted = Text(body, "file");
        if (wanted.Length == 0 || wanted.Contains("..", StringComparison.Ordinal)) return Error($"Valid project file ({SourceFile.Known}) is required", 400);
        string? file = _project.Config.SourceFiles().FirstOrDefault(p => _project.DisplayPath(p) == wanted.TrimStart('/'));
        if (file is null || new FileInfo(file).LinkTarget is not null) return Error($"Only {SourceFile.Known} files inside the project's sources can be exported", 404);
        var meta = new[] { "name", "version", "author", "description" }.Where(k => Text(body, k).Length > 0).ToDictionary(k => k, k => (object?)Text(body, k));
        return Ok(("ok", true), ("bundle", UiKit.Export(file, null, meta)));
    }

    private LynResponse UiInstall(LynRequest req)
    {
        string bundle = Text(Body(req), "bundle");
        if (bundle.Length == 0) return Error("Paste a .lyn-ui.json bundle to install", 400);
        string path = UiKit.InstallText(bundle, ComponentsDir, Flag(Body(req), "force"), _project);
        return Written(("ok", true), ("path", _project.DisplayPath(path)), ("namespace", Namespace));
    }

    // Diagnostics

    private Dictionary<string, object?> Diagnostics()
    {
        var check = _project.CheckAll();
        var errors = check.Diagnostics.GroupBy(d => (string)d["file"]!, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var checkedFiles = check.Paths.Union(errors.Keys, StringComparer.Ordinal).OrderByDescending(f => errors.GetValueOrDefault(f)).ThenBy(f => f, StringComparer.Ordinal);
        return Map(("files", check.Files), ("checked", checkedFiles.Select(f => Map(("file", f), ("errors", errors.GetValueOrDefault(f)), ("warnings", 0))).ToList()), ("problems", check.Diagnostics.Select(d =>
            Map(("message", d["message"]), ("file", d["file"]), ("line", d["line"]), ("column", d["col"]))).ToList()));
    }
}
