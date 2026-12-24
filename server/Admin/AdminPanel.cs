using System.Collections;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using LynServer.Auth;
using LynServer.Compiler;
using LynServer.Db;
using LynServer.Env;
using LynServer.Http;
using LynServer.Json;
using LynServer.Runtime;
using LynServer.Studio;

namespace LynServer.Admin;

/// <summary>
/// Application Admin Console mounted at /_lyn/admin.
/// Auto-discovers [Admin] endpoints, RPCs, admin-only functions, convention /api/admin/* routes,
/// and AdminRegistry items into 9 typed renderers, with CSV Import/Export, rate-limited Login,
/// Localhost Dev Quick Sign-In, built-in 9-guide Docs dock, and Granular RBAC management. The pages are the ones every Lyn
/// port shares (Studio/Resources/ui); what they show comes from the JSON API here (lyn-php's docs/studio-api.md).
/// </summary>
public sealed class AdminPanel
{
    public const string DefaultPrefix = "/_lyn/admin";
    public const string HeaderName = "X-Lyn-Admin";
    public const string HostsEnv = "LYN_ADMIN_HOSTS";
    public const string SessionCookie = "lyn_admin_session";

    private const long SessionTtlSeconds = 8L * 3600L;
    private const int LoginRateMax = 10;
    private const long LoginRateWindowMs = 60_000L;

    private static readonly HashSet<string> AdminRoles = new(StringComparer.OrdinalIgnoreCase)
    {
        "admin", "super", "superadmin", "super_admin", "owner"
    };
    private static readonly ConcurrentDictionary<string, Queue<long>> LoginAttempts = new(StringComparer.Ordinal);
    // Failed sign-ins per account, whatever address they came from
    private static readonly ConcurrentDictionary<string, Queue<long>> AccountFailures = new(StringComparer.Ordinal);
    // When a right password for an account last came from an address: someone else's guesses don't lock it out
    private static readonly ConcurrentDictionary<string, long> KnownSignIns = new(StringComparer.Ordinal);
    private const long KnownSignInMs = 30L * 24 * 3600 * 1000;
    private const int AccountFailureMax = 20;
    private const long AccountFailureWindowMs = 300_000L;

    /// <summary>Ability (gate or permission) that lets someone who isn't a full admin manage roles and groups, within
    /// the permissions they have themselves.</summary>
    public const string RbacAbility = "admin.rbac";

    public delegate object? Authenticator(string identifier, string password, LynRequest request);

    public sealed class Config
    {
        /// <summary>Shown at the top, in the page's title and at the sign-in. Without one: DefaultTitle.</summary>
        public string? Title { get; set; }
        /// <summary>"&lt;name&gt; Admin" when lyn.json names the app: app.Admin() sets it.</summary>
        public string DefaultTitle { get; set; } = "Lyn Admin";
        public Func<LynRequest, bool>? Guard { get; set; }
        public string? Ability { get; set; }
        public Authenticator? Authenticate { get; set; }
        public bool BuiltInLogin { get; set; } = true;
        public bool? RequireLogin { get; set; }
        public bool AutoDiscover { get; set; } = true;
        public bool IncludeAll { get; set; }
        public bool AllowLoopbackDev { get; set; }
        public List<string> AllowedHosts { get; set; } = new();
        public string Prefix { get; set; } = DefaultPrefix;
        public string RpcPath { get; set; } = "/_lyn/rpc";
        public Func<string?>? StudioUrl { get; set; }
    }

    private sealed record HandlerTarget(
        string Kind,
        LynProject.EndpointRoute? Endpoint,
        ServerRegistry.Entry? Rpc,
        LynProject.AdminFnEntry? AdminFn,
        AdminRegistry.RegisteredItem? Registered,
        Dictionary<string, object?> Meta);

    public sealed record DiscoveryResult(
        List<Dictionary<string, object?>> Groups,
        List<Dictionary<string, object?>> Items,
        Dictionary<string, object?> InternalHandlers);

    private readonly LynProject _project;
    private readonly Config _cfg;

    public string Prefix => _cfg.Prefix;
    public string Title => string.IsNullOrWhiteSpace(_cfg.Title) ? _cfg.DefaultTitle : _cfg.Title.Trim();

    public AdminPanel(LynProject project, Config? cfg = null)
    {
        _project = project;
        _cfg = cfg ?? new Config();
        if (string.IsNullOrWhiteSpace(_cfg.Prefix)) _cfg.Prefix = DefaultPrefix;
        if (_cfg.Prefix.Any(c => c < 0x20 || c == 0x7f || c == '\\')) throw new ArgumentException("The Admin Console's Prefix is a path of this site, such as /admin: no backslash and no control character");
        _cfg.Prefix = "/" + _cfg.Prefix.Trim().Trim('/');
        if (_cfg.Prefix == "/") _cfg.Prefix = DefaultPrefix;
    }

    public bool Handles(string? path) =>
        !string.IsNullOrEmpty(path) && (path == _cfg.Prefix || path.StartsWith(_cfg.Prefix + "/", StringComparison.Ordinal));

    public static bool HasEnvCredentials() =>
        !string.IsNullOrEmpty(LynEnv.Get("LYN_ADMIN_PASSWORD_HASH")) || !string.IsNullOrEmpty(LynEnv.Get("LYN_ADMIN_PASSWORD"));

    public static void ClearRateLimits()
    {
        LoginAttempts.Clear();
        AccountFailures.Clear();
        KnownSignIns.Clear();
    }

    public Dictionary<string, object?>? ResolveAdminSessionUser(LynRequest? req)
    {
        string? token = req?.Cookie(SessionCookie);
        if (string.IsNullOrEmpty(token)) return null;
        try
        {
            // Only a token minted for the Admin cookie: an app session or a Bearer API token is refused
            var decoded = LynAuth.VerifyToken(LynAuth.AdminPurpose, token);
            if (decoded is null) return null;
            // A quick sign-in counts only where, and while, it could be made. A session that doesn't say how it was made
            // (before v0.8.1) may be one, so it is over. The others count while the app still signs people in that way
            decoded.Remove(MadeByClaim, out object? madeBy);
            string? fingerprint = decoded.GetValueOrDefault(AccountClaim) as string;
            string id = Str(decoded.GetValueOrDefault("id"));
            switch (madeBy as string)
            {
                case MadeByQuickSignIn:
                    if (!QuickSignInAllowed(req!) || fingerprint is null) return null;
                    var known = DevAdminAccounts().FirstOrDefault(u => Str(u["id"]) == id);
                    return known is not null && LynAuth.SecureCompare(AccountMark(id), fingerprint) ? WithOwnId(known) : null;
                case MadeByEnvironment:
                    if (_cfg.Authenticate is not null || !HasEnvCredentials() || fingerprint is null || !LynAuth.SecureCompare(EnvironmentMark(), fingerprint)) return null;
                    decoded.Remove(AccountClaim);
                    return NormalizeUser(decoded);
                case MadeByAuthenticator:
                    return _cfg.Authenticate is null ? null : NormalizeUser(decoded);
                case MadeByPassword:
                    if (_cfg.Authenticate is not null || HasEnvCredentials() || fingerprint is null) return null;
                    // Signed in with a stored account: look it up again, so a deleted account, a changed password or a
                    // lowered role counts now and not when the cookie expires
                    var row = id.Length == 0 ? null : LynAuth.StoredAccount(id);
                    return row is not null && LynAuth.SecureCompare(LynAuth.PasswordFingerprint(row), fingerprint) ? NormalizeUser(row) : null;
                default:
                    return null;
            }
        }
        catch { return null; }
    }

    private const string AccountClaim = "_account";
    private const string MadeByClaim = "_made_by";
    private const string MadeByPassword = "password";
    private const string MadeByQuickSignIn = "quick";
    private const string MadeByEnvironment = "environment";
    private const string MadeByAuthenticator = "authenticator";

    // Changes with the password, so that the sessions made with the old one end
    private static string AccountMark(string id) => LynAuth.PasswordFingerprint(LynAuth.StoredAccount(id) ?? new());
    private static string EnvironmentMark() => LynAuth.PasswordFingerprint(new() { [LynAuth.PasswordColumn] = $"{EnvironmentUser()}\n{LynEnv.Get("LYN_ADMIN_PASSWORD_HASH")}\n{LynEnv.Get("LYN_ADMIN_PASSWORD")}" });
    private static string EnvironmentUser() => new[] { LynEnv.Get("LYN_ADMIN_USER"), LynEnv.Get("LYN_ADMIN_EMAIL"), "admin" }.First(u => !string.IsNullOrWhiteSpace(u))!.Trim();

    private static string SessionToken(Dictionary<string, object?> claims, string madeBy) =>
        LynAuth.SignToken(LynAuth.AdminPurpose, new Dictionary<string, object?>(claims) { [MadeByClaim] = madeBy }, SessionTtlSeconds);

    public LynResponse Handle(LynRequest req) => WithSecurityHeaders(Answer(req));

    private LynResponse Answer(LynRequest req)
    {
        if (HostError(req) is { } wrongHost) return wrongHost;
        // While nothing says who may come in, a dev server's console is this computer's: its sign-in page and the
        // passwords of the users table too, also for a tunnel's visitors
        if (_cfg.AllowLoopbackDev && !HasExplicitAuth() && !LocalVisitor.IsLocal(req))
            return Error("Lyn Admin is restricted to localhost in dev mode unless an ability, authenticator, or guard is configured" + LocalVisitor.Reason(req), 403);

        string sub = req.Path.Length > _cfg.Prefix.Length ? req.Path[_cfg.Prefix.Length..] : "/";
        if (sub == "/login")
        {
            if (!_cfg.BuiltInLogin) return LynResponse.Text("Not Found", 404);
            return req.Method is "GET" or "HEAD" ? LynResponse.Html(RenderLoginHtml(req)) : NotAllowed("GET, HEAD");
        }

        bool isApi = sub.StartsWith("/api/", StringComparison.Ordinal);
        if (sub is "/api/login" or "/api/dev-login" or "/api/logout")
        {
            if (AdminCallError(req) is { } notOurPage) return notOurPage;
            if (sub == "/api/login" && !_cfg.BuiltInLogin) return Error("Built-in login is disabled", 404);
            if (req.Method != "POST") return NotAllowed("POST");
            return Guarded(() => sub switch { "/api/login" => ApiLogin(req), "/api/dev-login" => ApiDevLogin(req), _ => ApiLogout(req) });
        }

        // (who somebody is, and whether anybody has to sign in, can be a question for a database that is down)
        return isApi ? Guarded(() => Inside(req, sub, true)) : Inside(req, sub, false);
    }

    private LynResponse Inside(LynRequest req, string sub, bool isApi)
    {
        var adminSession = ResolveAdminSessionUser(req);
        object? rawUser = adminSession ?? req.User ?? LynAuth.User();
        if (AccessError(req, isApi, adminSession is not null, rawUser) is { } refused) return refused;

        if (sub == "/") return req.Method is "GET" or "HEAD" ? LynResponse.Html(SharedUi.AdminPage(Title, _cfg.Prefix)) : NotAllowed("GET, HEAD");
        if (!isApi) return LynResponse.Text("Not Found", 404);
        return AdminCallError(req) ?? HandleApi(sub[5..], req, NormalizeUser(rawUser), rawUser, adminSession is not null);
    }

    private static LynResponse Error(string message, int status, Dictionary<string, string>? headers = null) =>
        LynResponse.Json(new Dictionary<string, object?> { ["ok"] = false, ["error"] = Mask.Message(message) }, status, headers);

    private static LynResponse NotAllowed(string allow) => Error("Method Not Allowed", 405, new() { ["Allow"] = allow });

    /// <summary>An API call's answer, its errors too: a body that isn't a JSON object is 400, a value that isn't allowed 422.</summary>
    private LynResponse Guarded(Func<LynResponse> call)
    {
        try { return call(); }
        catch (LynErrors.HttpError he) { return Error(he.Message, he.Status); }
        catch (ArgumentException ae) { return Error(ae.Message, 422); }
        catch (Exception ex) { return Error(ErrorText(ex), 500); }
    }

    private string ErrorText(Exception ex)
    {
        if (ShowErrorDetails()) return Mask.Message(ex);
        Console.Error.WriteLine("[lyn] admin error: " + LynResponse.LogBlock(ex.ToString()));
        return "Internal Server Error";
    }

    // --- Discovery ---

    public (List<Dictionary<string, object?>> Groups, List<Dictionary<string, object?>> Items) DiscoverPublic(bool filterByUser, object? activeUser)
    {
        var (g, i, _) = DiscoverInternal(filterByUser, activeUser);
        return (g, i);
    }

    private (List<Dictionary<string, object?>> Groups, List<Dictionary<string, object?>> Items, Dictionary<string, HandlerTarget> Handlers) DiscoverInternal(bool filterByUser, object? activeUser)
    {
        var items = new List<Dictionary<string, object?>>();
        var handlers = new Dictionary<string, HandlerTarget>(StringComparer.Ordinal);
        var seenFn = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var ep in _project.Endpoints)
        {
            seenFn.Add(ep.Name);
            string primary = ep.Methods.Count > 0 ? ep.Methods[0] : "GET";
            var item = InspectEndpoint(ep, primary);
            if (item is null) continue;
            if (filterByUser && !CanUserAccessItem(item, activeUser)) continue;
            items.Add(item);
            handlers[item["id"]!.ToString()!] = new HandlerTarget("endpoint", ep, null, null, null, item);
        }

        foreach (var rpc in _project.ServerRegistry.All())
        {
            if (!seenFn.Add(rpc.Name)) continue;
            var item = InspectRpc(rpc);
            if (item is null) continue;
            if (filterByUser && !CanUserAccessItem(item, activeUser)) continue;
            items.Add(item);
            handlers[item["id"]!.ToString()!] = new HandlerTarget("rpc", null, rpc, null, null, item);
        }

        foreach (var af in _project.AdminOnlyFunctions)
        {
            if (!seenFn.Add(af.Name)) continue;
            if (af.Admin is null || af.Admin.Hidden) continue;
            var item = BuildItem("admin_rpc:" + af.Name, "admin_rpc", af.Name, af.Method, af.Params, af.Auth, af.Permissions, af.Admin, null, null, af.DocSummary, _project.DisplayPath(af.File) + ":" + af.Line, "attribute", Attributes.Of(af.Auth, af.RateLimit, af.Middlewares, af.Admin, af.Permissions));
            if (filterByUser && !CanUserAccessItem(item, activeUser)) continue;
            items.Add(item);
            handlers[item["id"]!.ToString()!] = new HandlerTarget("admin_rpc", null, null, af, null, item);
        }

        foreach (var reg in AdminRegistry.Registered().Values)
        {
            if (reg.Meta.Hidden) continue;
            var item = BuildRegisteredItem(reg);
            if (filterByUser && !CanUserAccessItem(item, activeUser)) continue;
            items.Add(item);
            handlers[item["id"]!.ToString()!] = new HandlerTarget("registered", null, null, null, reg, item);
        }

        items.Sort((a, b) =>
        {
            int c = ToInt(a.GetValueOrDefault("order"), 100).CompareTo(ToInt(b.GetValueOrDefault("order"), 100));
            if (c != 0) return c;
            c = string.Compare(Str(a.GetValueOrDefault("title")), Str(b.GetValueOrDefault("title")), StringComparison.OrdinalIgnoreCase);
            return c != 0 ? c : string.Compare(Str(a.GetValueOrDefault("id")), Str(b.GetValueOrDefault("id")), StringComparison.Ordinal);
        });

        var regGroups = AdminGroups.Groups();
        var groupMap = new Dictionary<string, Dictionary<string, object?>>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            string grpName = Str(item.GetValueOrDefault("group"));
            regGroups.TryGetValue(grpName, out var reg);
            int? itemGroupOrder = item.GetValueOrDefault("groupOrder") is int igo ? igo : null;
            int itemOrder = ToInt(item.GetValueOrDefault("order"), 100);
            if (!groupMap.TryGetValue(grpName, out var gm))
            {
                string finalName = reg is not null ? reg.Name : grpName;
                gm = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["name"] = finalName,
                    ["slug"] = Slugify(finalName),
                    ["icon"] = reg?.Icon ?? "",
                    ["order"] = reg?.Order ?? itemGroupOrder ?? itemOrder,
                    ["description"] = reg?.Description ?? "",
                    ["count"] = 0,
                    ["types"] = new Dictionary<string, int>(StringComparer.Ordinal)
                };
                groupMap[grpName] = gm;
            }
            else if (reg is null && itemGroupOrder.HasValue && itemGroupOrder.Value < ToInt(gm["order"], 100))
            {
                gm["order"] = itemGroupOrder.Value;
            }
            gm["count"] = ToInt(gm["count"], 0) + 1;
            var types = (Dictionary<string, int>)gm["types"]!;
            string t = Str(item.GetValueOrDefault("type"));
            types[t] = types.GetValueOrDefault(t) + 1;
        }

        var groups = groupMap.Values.ToList();
        groups.Sort((a, b) =>
        {
            int c = ToInt(a["order"], 100).CompareTo(ToInt(b["order"], 100));
            return c != 0 ? c : string.Compare(Str(a["name"]), Str(b["name"]), StringComparison.OrdinalIgnoreCase);
        });

        // The slug is the group's address on the page. Two names ("R&D" and "R D", or two without a Latin letter) can come
        // to the same one, or to one of the console's own tabs
        var taken = new HashSet<string>(StringComparer.Ordinal) { "overview", "rbac", "docs" };
        foreach (var group in groups)
        {
            string wanted = Str(group["slug"]) is { Length: > 0 } own ? own : "group", slug = wanted;
            for (int n = 2; !taken.Add(slug); n++) slug = $"{wanted}-{n}";
            group["slug"] = slug;
        }
        foreach (var item in items) item["groupSlug"] = groupMap[Str(item["group"])]["slug"];

        return (groups, items, handlers);
    }

    private Dictionary<string, object?>? InspectEndpoint(LynProject.EndpointRoute ep, string primary)
    {
        string id = $"endpoint:{primary}:{ep.Pattern}";
        string source = _project.DisplayPath(ep.File) + ":" + ep.Line;
        if (ep.Admin is not null)
        {
            if (ep.Admin.Hidden) return null;
            return BuildItem(id, "endpoint", ep.Name, ep.Method, ep.FnParams, ep.Auth, ep.Permissions, ep.Admin, ep, primary, ep.DocSummary, source, "attribute", Attributes.Of(ep));
        }
        bool byName = _cfg.AutoDiscover && MatchesConvention(ep.Name, ep.Pattern, ep.Auth);
        if (!byName && !_cfg.IncludeAll) return null;
        return BuildItem(id, "endpoint", ep.Name, ep.Method, ep.FnParams, ep.Auth, ep.Permissions, InferMeta(ep.Name, ep.Method, ep, primary), ep, primary, ep.DocSummary, source, byName ? "convention" : "all", Attributes.Of(ep));
    }

    private Dictionary<string, object?>? InspectRpc(ServerRegistry.Entry rpc)
    {
        string id = "rpc:" + rpc.Name;
        string source = _project.DisplayPath(rpc.File) + ":" + rpc.Line;
        if (rpc.Admin is not null)
        {
            if (rpc.Admin.Hidden) return null;
            return BuildItem(id, "rpc", rpc.Name, rpc.Method, rpc.Params, rpc.Auth, rpc.Permissions, rpc.Admin, null, null, rpc.DocSummary, source, "attribute", Attributes.Of(rpc));
        }
        bool byName = _cfg.AutoDiscover && MatchesConvention(rpc.Name, null, rpc.Auth);
        if (!byName && !_cfg.IncludeAll) return null;
        return BuildItem(id, "rpc", rpc.Name, rpc.Method, rpc.Params, rpc.Auth, rpc.Permissions, InferMeta(rpc.Name, rpc.Method, null, "POST"), null, null, rpc.DocSummary, source, byName ? "convention" : "all", Attributes.Of(rpc));
    }

    private static bool MatchesConvention(string? fnName, string? path, Analyzer.AuthAnn? auth)
    {
        if (!string.IsNullOrEmpty(path))
        {
            string p = path.ToLowerInvariant();
            if (p == "/admin" || p.StartsWith("/admin/", StringComparison.Ordinal) || p == "/api/admin"
                || p.StartsWith("/api/admin/", StringComparison.Ordinal) || p.Contains("/admin/", StringComparison.Ordinal))
                return true;
        }
        if (!string.IsNullOrEmpty(fnName))
        {
            string low = fnName.ToLowerInvariant();
            if (low.StartsWith("admin_", StringComparison.Ordinal)
                || (fnName.StartsWith("admin", StringComparison.Ordinal) && fnName.Length > 5 && char.IsUpper(fnName[5])))
                return true;
        }
        return auth?.Ability is not null && auth.Ability.Contains("admin", StringComparison.OrdinalIgnoreCase);
    }

    private static AdminMeta InferMeta(string fnName, MethodInfo method, LynProject.EndpointRoute? ep, string httpMethod)
    {
        string group = "General";
        if (ep?.Pattern is not null)
        {
            var segs = ep.Pattern.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries)
                .Where(s => !s.StartsWith('{') && !s.StartsWith(':')).ToList();
            while (segs.Count > 0 && (segs[0].Equals("api", StringComparison.OrdinalIgnoreCase) || segs[0].Equals("admin", StringComparison.OrdinalIgnoreCase)))
                segs.RemoveAt(0);
            if (segs.Count > 0) group = Humanize(segs[0]);
        }

        string low = Snake(fnName);
        string m = httpMethod.ToUpperInvariant();
        var pTypes = method.GetParameters().Select(p => p.ParameterType).ToArray();
        bool hasUpload = pTypes.Any(t => t == typeof(UploadedFile));
        bool hasParams = pTypes.Any(t => t != typeof(LynRequest));
        string pathLow = (ep?.Pattern ?? "").ToLowerInvariant();

        string type;
        if ((hasUpload && Regex.IsMatch(low + " " + pathLow, "(import|csv|bulk)")) || Regex.IsMatch(low, "^(import_|csv_import|bulk_import)"))
            type = AdminType.Import;
        else if (Regex.IsMatch(low, "(stats|metrics|kpi|summary|overview|counts)")) type = AdminType.Stats;
        else if (Regex.IsMatch(low, "(audit|log|logs|activity|activities|events|feed|history)")) type = AdminType.Log;
        else if (Regex.IsMatch(low, "(chart|breakdown|series|trend|distribution)")) type = AdminType.Chart;
        else if (Regex.IsMatch(low, "(health|status|info|config|detail|inspect|get_|show_)")) type = AdminType.Detail;
        else if (m == "GET" || Regex.IsMatch(low, "^(list_|all_|search_|find_|browse_|fetch_)")) type = AdminType.Table;
        else if (m == "DELETE" || Regex.IsMatch(low, "^(delete_|remove_|purge_|prune_|clear_|reset_|flush_|run_|trigger_|dispatch_|revoke_|suspend_|ban_)")) type = AdminType.Action;
        else type = hasParams ? AdminType.Form : AdminType.Action;

        bool danger = m == "DELETE" || Regex.IsMatch(low, "(delete|remove|purge|prune|flush|revoke|reset|drop|destroy|ban|suspend)");
        string title = Humanize(fnName);
        return new AdminMeta
        {
            Group = group, Type = type, Title = title, Danger = danger,
            Confirm = danger ? $"Are you sure you want to run {title}?" : null
        };
    }

    /// <summary>The address with {name} for each part of it that varies, as the page fills it in.</summary>
    private static string PathOf(string pattern) =>
        "/" + string.Join('/', pattern.Trim().Trim('/').Split('/').Select(s => s.Length > 1 && s[0] is ':' or '*' ? "{" + s[1..] + "}" : s));

    /// <summary>Whether the page may call it by itself, on Refresh too: never what changes something, whatever the app says.</summary>
    private static bool AutoLoads(AdminMeta admin, bool hasRequired) =>
        admin.Type is not (AdminType.Form or AdminType.Action or AdminType.Import or AdminType.Custom) && (admin.AutoLoad ?? (AdminMeta.DefaultAutoLoad(admin.Type) && !hasRequired));

    private static Dictionary<string, object?> BuildItem(
        string id, string kind, string fn, MethodInfo method, List<Analyzer.Param> declared,
        Analyzer.AuthAnn? auth, List<Analyzer.PermissionAnn> perms, AdminMeta admin,
        LynProject.EndpointRoute? ep, string? primaryMethod, string docSummary, string source, string discovery, List<string> attributes)
    {
        string title = !string.IsNullOrWhiteSpace(admin.Title) ? admin.Title.Trim() : Humanize(fn);
        string desc = !string.IsNullOrEmpty(admin.Description) ? admin.Description : docSummary;
        var placeholders = ep?.ParamNames ?? new List<string>();
        var parameters = ExtractMethodParams(method, declared, admin.Fields, placeholders, ep, primaryMethod);

        bool hasUpload = parameters.Any(p => Equals(p["input"], "file"));
        bool hasRequired = parameters.Any(p => Equals(p["required"], true) && (p["default"] is null || Equals(p["default"], "")));
        bool autoLoad = AutoLoads(admin, hasRequired);

        string? authAbility = admin.Ability;
        if (string.IsNullOrEmpty(authAbility) && !string.IsNullOrEmpty(auth?.Ability)) authAbility = auth.Ability;
        if (string.IsNullOrEmpty(authAbility))
        {
            var firstPerm = perms.FirstOrDefault(p => p.Enforce);
            if (firstPerm is not null) authAbility = firstPerm.Key;
        }

        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = id, ["kind"] = kind, ["group"] = admin.Group, ["groupSlug"] = null,
            ["groupOrder"] = admin.GroupOrder, ["type"] = admin.Type, ["title"] = title, ["description"] = desc,
            ["icon"] = admin.Icon, ["order"] = admin.Order, ["ability"] = authAbility,
            ["method"] = ep is not null ? primaryMethod : "POST", ["path"] = ep is null ? null : PathOf(ep.Pattern), ["fn"] = fn,
            ["placeholders"] = placeholders, ["hasUpload"] = hasUpload, ["params"] = parameters,
            ["columns"] = new List<string>(admin.Columns), ["attributes"] = attributes, ["source"] = source, ["confirm"] = admin.Confirm,
            ["danger"] = admin.Danger, ["autoLoad"] = autoLoad,
            ["submitLabel"] = !string.IsNullOrWhiteSpace(admin.SubmitLabel) ? admin.SubmitLabel.Trim() : DefaultSubmitLabel(admin.Type),
            ["discovery"] = discovery
        };
    }

    private static Dictionary<string, object?> BuildRegisteredItem(AdminRegistry.RegisteredItem reg)
    {
        var admin = reg.Meta;
        string title = !string.IsNullOrWhiteSpace(admin.Title) ? admin.Title.Trim() : Humanize(reg.Id);
        var parameters = reg.Params.Select(p =>
        {
            string kind = p.CsType.TrimEnd('?') == "UploadedFile" ? "mixed" : ClassifyType(null, p.CsType);
            return ParamMap(p.Name, kind, kind == "mixed" && p.CsType.TrimEnd('?') == "UploadedFile", "arg", p.Required, p.Nullable, p.DefaultValue, admin.Fields.GetValueOrDefault(p.Name));
        }).ToList();

        bool hasUpload = parameters.Any(p => Equals(p["input"], "file"));
        bool hasRequired = parameters.Any(p => Equals(p["required"], true) && (p["default"] is null || Equals(p["default"], "")));
        bool autoLoad = AutoLoads(admin, hasRequired);

        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = "registered:" + reg.Id, ["kind"] = "admin_rpc", ["group"] = admin.Group, ["groupSlug"] = null,
            ["groupOrder"] = admin.GroupOrder, ["type"] = admin.Type, ["title"] = title, ["description"] = admin.Description,
            ["icon"] = admin.Icon, ["order"] = admin.Order, ["ability"] = admin.Ability,
            ["method"] = "POST", ["path"] = null, ["fn"] = reg.Id, ["placeholders"] = new List<string>(),
            ["hasUpload"] = hasUpload, ["params"] = parameters, ["columns"] = new List<string>(admin.Columns), ["attributes"] = Array.Empty<string>(),
            ["source"] = reg.Source, ["confirm"] = admin.Confirm, ["danger"] = admin.Danger,
            ["autoLoad"] = autoLoad, ["submitLabel"] = !string.IsNullOrWhiteSpace(admin.SubmitLabel) ? admin.SubmitLabel.Trim() : DefaultSubmitLabel(admin.Type),
            ["discovery"] = "registered"
        };
    }

    private static List<Dictionary<string, object?>> ExtractMethodParams(
        MethodInfo method, List<Analyzer.Param> declared, Dictionary<string, Dictionary<string, object?>> overrides,
        List<string> placeholders, LynProject.EndpointRoute? ep, string? primaryMethod)
    {
        var outList = new List<Dictionary<string, object?>>();
        var pathSet = new HashSet<string>(placeholders, StringComparer.Ordinal);
        bool takesBody = ep is not null && primaryMethod is "POST" or "PUT" or "PATCH";
        var pInfos = method.GetParameters();

        for (int i = 0; i < pInfos.Length; i++)
        {
            var pi = pInfos[i];
            var dec = i < declared.Count ? declared[i] : null;
            string name = dec?.Name ?? pi.Name ?? $"arg{i}";
            if (pi.ParameterType == typeof(LynRequest) || name is "req" or "request") continue;

            bool isUpload = pi.ParameterType == typeof(UploadedFile);
            string csType = dec?.Type ?? pi.ParameterType.Name;
            string typeKind = isUpload ? "mixed" : ClassifyType(pi.ParameterType, csType);
            bool hasDefault = dec?.DefaultExpr is not null || pi.HasDefaultValue;
            object? defVal = dec?.DefaultExpr is not null ? ServerRegistry.ParseDefaultLiteral(dec.DefaultExpr) : (pi.HasDefaultValue ? pi.DefaultValue : null);
            bool nullable = !pi.ParameterType.IsValueType || Nullable.GetUnderlyingType(pi.ParameterType) is not null;

            string source = ep is null ? "arg" : isUpload ? "file" : pathSet.Contains(name) ? "path" : takesBody ? "body" : "query";
            outList.Add(ParamMap(name, typeKind, isUpload, source, pathSet.Contains(name) || !hasDefault, nullable, defVal, overrides.GetValueOrDefault(name)));
        }
        return outList;
    }

    /// <summary>A parameter as the page reads it, with what [AdminField] says about it.</summary>
    private static Dictionary<string, object?> ParamMap(string name, string valueType, bool isUpload, string source, bool required, bool nullable, object? value, Dictionary<string, object?>? field)
    {
        field ??= new();
        if (Str(field.GetValueOrDefault("required")) is "True" or "False" or "true" or "false") field = new(field) { ["required"] = bool.Parse(Str(field["required"])) };
        string type = Str(field.GetValueOrDefault("type")).Trim().ToLowerInvariant();
        var options = AdminMeta.Options(field.GetValueOrDefault("options"));
        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["name"] = name, ["label"] = Str(field.GetValueOrDefault("label")) is { Length: > 0 } label ? label : Humanize(name),
            ["valueType"] = valueType,
            ["input"] = type.Length > 0 ? type : options.Count > 0 ? "select" : isUpload ? "file" : InferInputType(name, valueType),
            ["source"] = source, ["required"] = field.GetValueOrDefault("required") as bool? ?? required, ["nullable"] = nullable,
            ["default"] = field.TryGetValue("default", out object? own) ? own : value,
            ["placeholder"] = Str(field.GetValueOrDefault("placeholder")), ["help"] = Str(field.GetValueOrDefault("help")),
            ["options"] = options,
            ["min"] = field.GetValueOrDefault("min"), ["max"] = field.GetValueOrDefault("max"),
            ["step"] = field.TryGetValue("step", out object? step) ? step : valueType == "int" ? "1" : valueType == "float" ? "any" : null,
            ["rows"] = ToInt(field.GetValueOrDefault("rows"), 3)
        };
    }

    // --- API Handlers ---

    private LynResponse HandleApi(string action, LynRequest req, Dictionary<string, object?>? activeUser, object? rawUser, bool isAdminSession)
    {
        if ((action == "rbac" || action.StartsWith("rbac/", StringComparison.Ordinal)) && RbacError(action, req, rawUser, isAdminSession) is { } refused)
            return refused;
        if (action is "rbac/permissions" or "rbac/roles" or "rbac/groups" && req.Method is "POST" or "DELETE")
            // Asked again in the transaction that changes it: another request may have changed the role meanwhile
            return Permissions.Together(() => RbacError(action, req, rawUser, isAdminSession) ?? ChangeRbac(action, req));
        return action switch
        {
            "schema" => ApiSchema(req, activeUser, rawUser),
            "invoke" => ApiInvoke(req, rawUser),
            "docs" => req.Method == "GET" ? LynResponse.Json(new Dictionary<string, object?> { ["ok"] = true, ["sections"] = PortInfo.AdminDocs() }) : NotAllowed("GET"),
            "rbac" => ApiRbacState(req),
            "rbac/permissions" or "rbac/roles" or "rbac/groups" => NotAllowed("POST, DELETE"),
            "rbac/inspect" => ApiRbacInspect(req),
            _ => Error("Unknown admin API endpoint", 404)
        };
    }

    private static LynResponse ChangeRbac(string action, LynRequest req) => action switch
    {
        "rbac/permissions" => ApiRbacPermissions(req),
        "rbac/roles" => ApiRbacRoles(req),
        _ => ApiRbacGroups(req)
    };

    private LynResponse ApiSchema(LynRequest req, Dictionary<string, object?>? activeUser, object? rawUser)
    {
        if (req.Method != "GET")
            return NotAllowed("GET");

        bool filter = _cfg.Ability is not null || _cfg.Guard is not null || rawUser is not null;
        var (groups, items, _) = DiscoverInternal(filter, rawUser);

        var byType = new Dictionary<string, int>(StringComparer.Ordinal);
        int eps = 0, rpcs = 0, adminRpcs = 0;
        foreach (var it in items)
        {
            string t = Str(it["type"]);
            byType[t] = byType.GetValueOrDefault(t) + 1;
            string k = Str(it["kind"]);
            if (k == "endpoint") eps++; else if (k == "rpc") rpcs++; else adminRpcs++;
        }

        return LynResponse.Json(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["ok"] = true, ["title"] = Title, ["prefix"] = _cfg.Prefix,
            ["framework"] = PortInfo.Framework(_project.Config.Extension), ["features"] = PortInfo.AdminFeatures, ["text"] = PortInfo.AdminText(),
            ["rpcPath"] = _cfg.RpcPath, ["studioUrl"] = _cfg.StudioUrl?.Invoke(),
            ["mode"] = HasExplicitAuth() ? "guarded" : "dev-loopback",
            ["loggedIn"] = activeUser is not null, ["loginAvailable"] = LoginAvailable(),
            ["user"] = ShownUser(activeUser),
            ["rbacSummary"] = new Dictionary<string, object?>
            {
                ["permissions"] = CountOf(() => Permissions.DiscoverInProject(_project).Count),
                ["roles"] = CountOf(() => Permissions.ListRoles().Count),
                ["groups"] = CountOf(() => Permissions.ListUserGroups().Count)
            },
            ["counts"] = new Dictionary<string, object?>
            {
                ["total"] = items.Count, ["groups"] = groups.Count,
                ["endpoints"] = eps, ["rpcs"] = rpcs, ["adminRpcs"] = adminRpcs, ["byType"] = byType
            },
            ["groups"] = groups, ["items"] = items
        });
    }

    // (the overview doesn't fail when only these can't be read)
    private static int CountOf(Func<int> count)
    {
        try { return count(); }
        catch (Exception) { return 0; }
    }

    private LynResponse ApiInvoke(LynRequest req, object? rawUser)
    {
        if (req.Method != "POST")
            return NotAllowed("POST");

        string id;
        Dictionary<string, object?> args;
        if ((req.Header("content-type") ?? "").Contains("multipart/form-data", StringComparison.OrdinalIgnoreCase))
        {
            id = req.Form().GetValueOrDefault("id")?.Trim() ?? "";
            args = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var kv in req.Form()) if (kv.Key != "id") args[kv.Key] = kv.Value;
            foreach (var kv in req.Files) args[kv.Key] = kv.Value;
        }
        else
        {
            var payload = LynStudio.Body(req);
            id = LynStudio.Text(payload, "id");
            args = payload.GetValueOrDefault("args") switch
            {
                null => new Dictionary<string, object?>(StringComparer.Ordinal),
                Dictionary<string, object?> given => given,
                _ => throw new LynErrors.HttpError("\"args\" must be an object: {\"name\": value}", 422)
            };
        }

        if (id.Length == 0)
            return Error("Specify an admin item id", 400);

        var (_, _, handlers) = DiscoverInternal(false, rawUser);
        if (!handlers.TryGetValue(id, out var target))
            return Error($"Unknown admin action '{id}'", 404);
        if (!CanUserAccessItem(target.Meta, rawUser))
            return Error("Forbidden", 403);

        var sw = Stopwatch.StartNew();
        var ctx = new ComponentContext(new ContextStore(), _project.LiveHub, rawUser);
        try
        {
            object? result = ComponentContext.WithContext(ctx, () =>
            {
                if (target.Registered is not null) return target.Registered.Handler(new Dictionary<string, object?>(args), req);
                if (target.AdminFn is not null)
                {
                    ServerRegistry.CheckGlobalGuard(target.AdminFn.Name, rawUser);
                    return _project.ServerRegistry.InvokeNamed(target.AdminFn.Name, target.AdminFn.Instance, target.AdminFn.Method, target.AdminFn.Params, target.AdminFn.Auth, target.AdminFn.Permissions, target.AdminFn.RateLimit, args, rawUser, req.ClientIp, req, target.AdminFn.Middlewares);
                }
                if (target.Rpc is not null)
                {
                    ServerRegistry.CheckGlobalGuard(target.Rpc.Name, rawUser);
                    return _project.ServerRegistry.InvokeNamed(target.Rpc.Name, target.Rpc.Target, target.Rpc.Method, target.Rpc.Params, target.Rpc.Auth, target.Rpc.Permissions, target.Rpc.RateLimit, args, rawUser, req.ClientIp, req, target.Rpc.Middlewares);
                }
                if (target.Endpoint is not null)
                    return _project.ServerRegistry.InvokeNamed(target.Endpoint.Name, target.Endpoint.Instance, target.Endpoint.Method, target.Endpoint.FnParams, target.Endpoint.Auth, target.Endpoint.Permissions, target.Endpoint.RateLimit, args, rawUser, req.ClientIp, req, target.Endpoint.Middlewares);
                throw new LynErrors.HttpError("No handler bound for " + id, 500);
            });
            sw.Stop();
            double ms = Math.Round(sw.Elapsed.TotalMilliseconds, 2);

            if (result is LynResponse lr)
            {
                object? body = lr.Body();
                try { if (lr.Body().TrimStart() is ['{' or '[', ..]) body = LynJson.Parse(lr.Body()); } catch (System.Text.Json.JsonException) { /* shown as text */ }
                var answer = new Dictionary<string, object?> { ["ok"] = lr.Status < 400, ["status"] = lr.Status, ["durationMs"] = ms, ["result"] = body };
                // A refusal, by the function or by its middleware: the page shows "error"
                if (lr.Status >= 400)
                {
                    var said = body as Dictionary<string, object?>;
                    answer["error"] = Str(said?.GetValueOrDefault("error")) is { Length: > 0 } why ? Mask.Message(why) : $"HTTP {lr.Status}";
                    if (said?.GetValueOrDefault("error") is string) said["error"] = answer["error"];
                }
                return LynResponse.Json(answer, lr.Status >= 400 ? lr.Status : 200);
            }
            return LynResponse.Json(new Dictionary<string, object?> { ["ok"] = true, ["status"] = 200, ["result"] = result, ["durationMs"] = ms });
        }
        catch (LynErrors.ValidationError ve)
        {
            return LynResponse.Json(new Dictionary<string, object?> { ["ok"] = false, ["status"] = 422, ["error"] = Mask.Message(ve), ["errors"] = ErrorLists(ve.Errors), ["durationMs"] = Math.Round(sw.Elapsed.TotalMilliseconds, 2) }, 422);
        }
        catch (LynErrors.HttpError he)
        {
            return LynResponse.Json(new Dictionary<string, object?> { ["ok"] = false, ["status"] = he.Status, ["error"] = Mask.Message(he), ["durationMs"] = Math.Round(sw.Elapsed.TotalMilliseconds, 2) }, he.Status);
        }
        catch (Exception ex)
        {
            return LynResponse.Json(new Dictionary<string, object?> { ["ok"] = false, ["status"] = 500, ["error"] = ErrorText(ex), ["durationMs"] = Math.Round(sw.Elapsed.TotalMilliseconds, 2) }, 500);
        }
    }

    /// <summary>Every field's problems as a list: Validate() keeps the first one as text.</summary>
    private static Dictionary<string, object?> ErrorLists<T>(IEnumerable<KeyValuePair<string, T>> errors) =>
        errors.ToDictionary(e => e.Key, e => (object?)(e.Value is IEnumerable list and not string ? list.Cast<object?>() : new object?[] { e.Value })
            .Select(v => v is string text ? Mask.Message(text) : v).ToList(), StringComparer.Ordinal);

    /// <summary>Who is signed in, and nothing else from the row.</summary>
    private static Dictionary<string, object?>? ShownUser(Dictionary<string, object?>? user) => user is null ? null : new(StringComparer.Ordinal)
    {
        ["id"] = LynAuth.IdOf(user),
        ["name"] = user.GetValueOrDefault("name")?.ToString(), ["email"] = user.GetValueOrDefault("email")?.ToString(), ["role"] = user.GetValueOrDefault("role")?.ToString()
    };

    private LynResponse ApiRbacState(LynRequest req)
    {
        if (req.Method != "GET") return NotAllowed("GET");
        return LynResponse.Json(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["ok"] = true, ["dbAvailable"] = LynDb.HasConnection(),
            ["permissions"] = Permissions.DiscoverInProject(_project), ["roles"] = Permissions.ListRoles(), ["groups"] = Permissions.ListUserGroups(),
            ["users"] = RbacUsers()
        });
    }

    private static LynResponse ApiRbacPermissions(LynRequest req)
    {
        var body = LynStudio.Body(req);
        if (req.Method == "POST")
        {
            string Of(string key) => LynStudio.Text(body, key);
            return LynResponse.Json(new Dictionary<string, object?> { ["ok"] = true, ["permission"] = Permissions.SaveCustomPermission(Of("key"), Of("label"), Of("category"), Of("description")) });
        }
        string gone = PermissionKey(req, body);
        if (gone.Length == 0) return Error("Permission key is required", 400);
        return LynResponse.Json(new Dictionary<string, object?> { ["ok"] = true, ["deleted"] = Permissions.DeleteCustomPermission(gone) });
    }

    private static string PermissionKey(LynRequest req, Dictionary<string, object?> body) =>
        LynStudio.Text(body, "key") is { Length: > 0 } key ? key : (req.Query("key") ?? "").Trim();

    private static LynResponse ApiRbacRoles(LynRequest req)
    {
        var body = LynStudio.Body(req);
        int id = TargetId(req, body, "Role");
        if (req.Method == "DELETE")
            return id == 0 ? Error("Role id is required", 400) : LynResponse.Json(new Dictionary<string, object?> { ["ok"] = true, ["deleted"] = Permissions.DeleteRole(id) });
        string name = LynStudio.Text(body, "name"), slug = LynStudio.Text(body, "slug"), description = LynStudio.Text(body, "description");
        var permissions = Texts(body, "permissions");
        var role = id > 0 ? Permissions.UpdateRole(id, name, description, permissions, slug) : Permissions.CreateRole(name, slug, description, permissions);
        return LynResponse.Json(new Dictionary<string, object?> { ["ok"] = true, ["role"] = role });
    }

    private static LynResponse ApiRbacGroups(LynRequest req)
    {
        var body = LynStudio.Body(req);
        int id = TargetId(req, body, "User group");
        if (req.Method == "DELETE")
            return id == 0 ? Error("User group id is required", 400) : LynResponse.Json(new Dictionary<string, object?> { ["ok"] = true, ["deleted"] = Permissions.DeleteUserGroup(id) });
        string name = LynStudio.Text(body, "name"), slug = LynStudio.Text(body, "slug"), description = LynStudio.Text(body, "description");
        var roleIds = Ids(body, "roleIds");
        var memberIds = Texts(body, "memberIds");
        var group = id > 0 ? Permissions.UpdateUserGroup(id, name, description, roleIds, memberIds, slug) : Permissions.CreateUserGroup(name, slug, description, roleIds, memberIds);
        return LynResponse.Json(new Dictionary<string, object?> { ["ok"] = true, ["group"] = group });
    }

    private static LynResponse ApiRbacInspect(LynRequest req)
    {
        if (req.Method != "GET") return NotAllowed("GET");
        string userId = (req.Query("userId") ?? "").Trim();
        if (userId.Length == 0) return Error("Specify userId", 400);
        var info = Permissions.InspectUser(userId);
        if (info["user"] is not Dictionary<string, object?> account) return Error($"No account has the id {userId}", 404);
        string check = (req.Query("check") ?? "").Trim();
        if (check.Length > 0) info["check"] = new Dictionary<string, object?> { ["key"] = check, ["allowed"] = Permissions.Allowed(check, account) };
        info["user"] = ShownUser(account);
        info["ok"] = true;
        return LynResponse.Json(info);
    }

    // The id of the role or group an answer is about, in the body or the address; 0 without one. (To delete one that can't
    // be there deletes nothing, as with any other that isn't)
    private static int TargetId(LynRequest req, Dictionary<string, object?> body, string what) =>
        RowId(body.TryGetValue("id", out object? id) ? id : req.Method == "DELETE" ? req.Query("id") : null, "id", req.Method == "DELETE" ? null : what);

    // Anything else than a whole number is refused: it must not name another row, or make a new one
    private static int RowId(object? value, string key, string? what)
    {
        string text = value switch { null => "", string s => s.Trim(), int or long => value.ToString()!, _ => "?" };
        if (text is "" or "0") return 0;
        if (Regex.IsMatch(text, @"\A[1-9][0-9]*\z")) // more than 32 bits: no role of Lyn F#'s has it
            return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int id) ? id : what is null ? -1 : throw new ArgumentException($"{what} #{Mask.Cut(text, 40)} not found.");
        throw new ArgumentException($"\"{key}\" must be a whole number, 1 or more");
    }

    // A list field; null when it isn't there. Anything else is refused, not read as an empty list that takes everything away
    private static List<object?>? ListOf(Dictionary<string, object?> body, string key) =>
        body.GetValueOrDefault(key) switch { null => null, List<object?> list => list, _ => throw new ArgumentException($"\"{key}\" must be a list") };

    private static List<string>? Texts(Dictionary<string, object?> body, string key) =>
        ListOf(body, key)?.Select(v => LynStudio.Text(new() { [key] = v }, key)).Where(v => v.Length > 0).ToList();

    private static List<int>? Ids(Dictionary<string, object?> body, string key) =>
        ListOf(body, key)?.Select(v => RowId(v, key, "Role") is > 0 and var id ? id : throw new ArgumentException($"\"{key}\" must hold ids")).ToList();

    // --- Auth: Login, Localhost Dev Quick Login, Logout, Access Control ---

    private LynResponse ApiLogin(LynRequest req)
    {
        if (LoginRetryAfter(req.ClientIp) is > 0 and var wait) return TooMany("Too many login attempts", wait);

        var body = LynStudio.Body(req);
        string identifier = LynStudio.Text(body, "email") is { Length: > 0 } email ? email : LynStudio.Text(body, "username");
        string password = body.GetValueOrDefault("password") as string ?? LynStudio.Text(body, "password"); // (spaces count)
        if (identifier.Length == 0 || password.Length == 0) return Error("Email/username and password are required.", 422);
        try
        {
            if (!HasAuthBackend())
                return Error("No admin sign-in is configured: set LYN_ADMIN_PASSWORD_HASH, configure Authenticate, or connect a database with a users table.", 400);
        }
        catch (Exception e) { return AccountsUnreachable(e); }

        // Env mode has one account, whatever name was typed
        string accountKey = AccountKey(_cfg.Authenticate is null && HasEnvCredentials() ? "\0env" : identifier);
        string knownKey = accountKey + "@" + TrustedProxies.RateKey(req.ClientIp);
        int accountWait = AccountRetryAfter(accountKey);
        if (accountWait > 0 && !IsKnownSignIn(knownKey)) return TooMany("Too many failed sign-ins for this account", accountWait);

        Dictionary<string, object?>? user = null, claims = null;
        string madeBy = MadeByPassword;
        if (_cfg.Authenticate is not null)
        {
            madeBy = MadeByAuthenticator;
            object? res = _cfg.Authenticate(identifier, password, req);
            if (res is true) user = new() { ["id"] = identifier, ["email"] = identifier, ["name"] = identifier, ["role"] = "admin" };
            else if (res is not (null or false)) user = NormalizeUser(res);
        }
        else if (HasEnvCredentials())
        {
            madeBy = MadeByEnvironment;
            string expected = EnvironmentUser();
            string? hash = LynEnv.Get("LYN_ADMIN_PASSWORD_HASH");
            bool right = !string.IsNullOrEmpty(hash) ? LynAuth.VerifyPassword(password, hash) : LynAuth.SecureCompare(password, LynEnv.Get("LYN_ADMIN_PASSWORD")!);
            if (right && identifier.Equals(expected, StringComparison.OrdinalIgnoreCase))
            {
                user = new() { ["id"] = "env-admin", ["email"] = expected, ["name"] = expected, ["role"] = "admin" };
                claims = new(user) { [AccountClaim] = EnvironmentMark() };
            }
        }
        else if (LynAuth.AttemptByEmailOrUsername(identifier, password) is { } found) // (an unknown account takes as long: a dummy check)
        {
            user = NormalizeUser(found);
            string id = Str(found.GetValueOrDefault(LynAuth.IdColumn));
            if (id.Length > 0 && LynAuth.StoredAccount(id) is { } stored)
                claims = new() { ["id"] = id, [AccountClaim] = LynAuth.PasswordFingerprint(stored) };
        }

        if (user is null) return Error("Invalid credentials", 401);
        AccountFailures.TryRemove(accountKey, out _);
        Cache.SharedCounters.Clear("admin-account:" + accountKey, (int)(AccountFailureWindowMs / 1000));
        RememberSignIn(knownKey);

        // Any account of the app can sign in here, so it must be an admin: by the configured ability or by its role
        bool isAdmin = !string.IsNullOrEmpty(_cfg.Ability) ? LynAuth.Can(_cfg.Ability, user) : _cfg.Guard is not null || IsConsoleAccount(user);
        if (!isAdmin) return Error(string.IsNullOrEmpty(_cfg.Ability) ? NotAnAdmin : "Forbidden", 403);

        LynAuth.RevokeToken(req.Cookie(SessionCookie)); // the one before, if any
        return SignedIn(req, user, SessionToken(claims ?? user, madeBy));
    }

    private static LynResponse SignedIn(LynRequest req, Dictionary<string, object?> user, string token)
    {
        Permissions.ClearCache();
        return LynResponse.Json(new Dictionary<string, object?> { ["ok"] = true, ["user"] = ShownUser(user) })
            .WithCookie(SessionCookie, token, (int)SessionTtlSeconds, "/", httpOnly: true, secure: LynResponse.SecureCookieFor(req), sameSite: "Lax");
    }

    private static LynResponse TooMany(string what, int seconds) =>
        Error($"{what}. Try again in {seconds}s.", 429, new() { ["Retry-After"] = seconds.ToString(CultureInfo.InvariantCulture) });

    private const string NotAnAdmin = "This account is not an administrator (its role is none of admin, superadmin, owner, and it isn't allowed 'admin').";

    /// <summary>With accounts from a users table and no ability or authenticator to judge them, a right password isn't enough.</summary>
    private bool IsConsoleAccount(object user) =>
        _cfg.Authenticate is not null || HasEnvCredentials() || IsFullAdmin(user) || LynAuth.Can("admin", user);

    private LynResponse ApiDevLogin(LynRequest req)
    {
        if (!QuickSignInAllowed(req))
            return Error("Localhost quick sign-in is disabled outside local development, and when an admin password, guard, ability or authenticator is set" + LocalVisitor.Reason(req), 403);
        string id = LynStudio.Text(LynStudio.Body(req), "id");
        if (id.Length == 0) return Error("Specify an admin account id", 422);
        List<Dictionary<string, object?>> admins;
        try { admins = DevAdminAccounts(); }
        catch (Exception e) { return AccountsUnreachable(e); }
        var chosen = admins.FirstOrDefault(u => Str(u["id"]) == id);
        if (chosen is null) return Error("Quick sign-in is only for the accounts of administrators", 403);
        LynAuth.RevokeToken(req.Cookie(SessionCookie));
        return SignedIn(req, WithOwnId(chosen), SessionToken(new() { ["id"] = id, [AccountClaim] = AccountMark(id) }, MadeByQuickSignIn));
    }

    private static LynResponse ApiLogout(LynRequest req)
    {
        // The app's own session too: with an Ability it may be what opens the console
        var res = EndSession(req, LynResponse.Json(new Dictionary<string, object?> { ["ok"] = true }));
        Impersonation.SignOut(req, res);
        Permissions.ClearCache();
        return res;
    }

    /// <summary>Signs this browser out of the console, on the server too: a copy of the cookie kept elsewhere no longer
    /// signs in.</summary>
    internal static LynResponse EndSession(LynRequest req, LynResponse res)
    {
        if (req.Cookie(SessionCookie) is not { } token) return res;
        LynAuth.RevokeToken(token);
        return res.WithCookie(SessionCookie, "", 0, "/", httpOnly: true, secure: LynResponse.SecureCookieFor(req), sameSite: "Lax");
    }

    private bool ShowErrorDetails() => _project.Config.Dev && !LynConfig.IsProductionEnv();

    // Seconds until another try is allowed from this address, 0 when this one is
    private static int LoginRetryAfter(string ip)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (LoginAttempts.Count > MaxTrackedLoginIps) PruneAttempts(LoginAttempts, now, LoginRateWindowMs);
        if (Reserve(LoginAttempts, TrustedProxies.RateKey(ip), LoginRateMax, LoginRateWindowMs, now) is > 0 and var wait) return wait;
        int seconds = (int)(LoginRateWindowMs / 1000);
        return Cache.SharedCounters.Over("admin-ip:" + TrustedProxies.RateKey(ip), LoginRateMax, seconds) ? seconds : 0;
    }

    private static int Reserve(ConcurrentDictionary<string, Queue<long>> map, string key, int max, long windowMs, long now)
    {
        var q = map.GetOrAdd(key, _ => new Queue<long>());
        lock (q)
        {
            while (q.Count > 0 && now - q.Peek() >= windowMs) q.Dequeue();
            if (q.Count >= max) return (int)Math.Max(1, (q.Peek() + windowMs - now + 999) / 1000);
            q.Enqueue(now);
            return 0;
        }
    }

    private static bool IsKnownSignIn(string key) =>
        KnownSignIns.TryGetValue(key, out long at) && DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - at < KnownSignInMs;

    private static void RememberSignIn(string key)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (KnownSignIns.Count > MaxTrackedLoginIps)
        {
            foreach (var kv in KnownSignIns) if (now - kv.Value >= KnownSignInMs) KnownSignIns.TryRemove(kv.Key, out _);
            if (KnownSignIns.Count > MaxTrackedLoginIps) KnownSignIns.Clear();
        }
        KnownSignIns[key] = now;
    }

    /// <summary>For tests: sign-ins as if made this long ago.</summary>
    internal static void AgeKnownSignIns(TimeSpan by)
    {
        foreach (string key in KnownSignIns.Keys) KnownSignIns[key] -= (long)by.TotalMilliseconds;
    }

    private const int MaxTrackedLoginIps = 10_000;

    // Drops entries with no attempt left in the window, so the map can't grow without bound
    private static void PruneAttempts(ConcurrentDictionary<string, Queue<long>> map, long now, long windowMs)
    {
        foreach (var kv in map)
        {
            lock (kv.Value)
            {
                while (kv.Value.Count > 0 && now - kv.Value.Peek() >= windowMs) kv.Value.Dequeue();
                if (kv.Value.Count == 0) map.TryRemove(kv.Key, out _);
            }
        }
    }

    // A fixed-size key: the typed name may be long, and shouldn't stay in memory
    private static string AccountKey(string identifier) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(identifier.Trim().ToLowerInvariant())));

    // Counted before the password is checked (and forgotten when it is right), so parallel guesses can't all pass the
    // limit at once. Seconds until another try is allowed, 0 when this one is
    private static int AccountRetryAfter(string key)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (AccountFailures.Count > MaxTrackedLoginIps) PruneAttempts(AccountFailures, now, AccountFailureWindowMs);
        if (Reserve(AccountFailures, key, AccountFailureMax, AccountFailureWindowMs, now) is > 0 and var wait) return wait;
        int seconds = (int)(AccountFailureWindowMs / 1000);
        return Cache.SharedCounters.Over("admin-account:" + key, AccountFailureMax, seconds) ? seconds : 0;
    }

    // --- Who may manage roles, groups and memberships ---

    private static string RoleOf(object? user) => user is null ? "" : Str(Permissions.ExtractField(user, "role")).Trim();

    private static bool IsFullAdmin(object user) =>
        AdminRoles.Contains(RoleOf(user)) || Permissions.EffectivePermissions(user).Contains("*");

    /// <summary>
    /// Getting into the console isn't enough for the RBAC screens: whoever writes roles can give themselves every
    /// permission. Full admins may do anything. Someone with the "admin.rbac" ability may manage roles and groups made
    /// of permissions they have themselves, and no system role.
    /// </summary>
    private LynResponse? RbacError(string action, LynRequest req, object? rawUser, bool isAdminSession)
    {
        bool namedAccess = _cfg.Guard is not null || !string.IsNullOrEmpty(_cfg.Ability);
        // Nobody signed in: local development, or the app's own Guard let the request in
        if (rawUser is null || IsFullAdmin(rawUser)) return null;
        // Local development without any configured access rule
        if (!HasExplicitAuth() && IsLocalDevRequest(req)) return null;
        // Authenticate or LYN_ADMIN_PASSWORD, and no role that says less than "admin"
        if (isAdminSession && !namedAccess && RoleOf(rawUser).Length == 0) return null;

        if (!LynAuth.Can(RbacAbility, rawUser)) return Error($"Managing roles and groups needs an admin role or the '{RbacAbility}' permission", 403);
        if (req.Method is not ("POST" or "DELETE")) return null;

        var own = Permissions.EffectivePermissions(rawUser);
        string? Beyond(IEnumerable<string> keys) => keys.FirstOrDefault(k => !own.Any(grant => Permissions.Matches(grant, k)));
        LynResponse? OutOfReach(IEnumerable<string> keys) =>
            Beyond(keys) is { } key ? Error($"You can't change who holds '{key}': you don't hold it yourself", 403) : null;

        var body = LynStudio.Body(req);
        if (action == "rbac/permissions") // (deleting one takes it from every role)
            return PermissionKey(req, body) is { Length: > 0 } named ? OutOfReach(new[] { named }) : null;

        var roles = Permissions.ListRoles().ToDictionary(r => (int)r["id"]!);
        LynResponse? RolesOutOfReach(IEnumerable<int> ids)
        {
            foreach (int id in ids)
            {
                if (!roles.TryGetValue(id, out var r)) continue; // (refused later: 422)
                if (r["isSystem"] is true) return Error($"The role '{r["name"]}' is a system role", 403);
                if (OutOfReach((List<string>)r["permissions"]!) is { } no) return no;
            }
            return null;
        }

        int target = TargetId(req, body, action == "rbac/roles" ? "Role" : "User group");
        if (action == "rbac/roles") return RolesOutOfReach(new[] { target }) ?? OutOfReach(Texts(body, "permissions") ?? new());
        var current = Permissions.ListUserGroups().FirstOrDefault(g => (int)g["id"]! == target)?["roleIds"] as List<int> ?? new();
        return RolesOutOfReach(current.Concat(Ids(body, "roleIds") ?? new()));
    }

    private bool HasExplicitAuth() =>
        _cfg.Guard is not null || !string.IsNullOrEmpty(_cfg.Ability) || _cfg.Authenticate is not null || HasEnvCredentials();

    private bool HasAuthBackend() => _cfg.Authenticate is not null || HasEnvCredentials() || HasAccounts();

    // (throws while the database can't be reached: "no accounts" would open the console)
    private static bool HasAccounts() => LynAuth.HasTable() || LynAuth.ImpersonatableAccounts(1).Count > 0;

    private bool LoginAvailable()
    {
        try { return HasAuthBackend(); }
        catch (Exception) { return false; }
    }

    /// <summary>Whether the app has accounts can't be told, so nobody gets in until its database answers.</summary>
    private static LynResponse AccountsUnreachable(Exception e)
    {
        Console.Error.WriteLine("[lyn] admin: can't tell whether the app has accounts: " + LynResponse.LogBlock(Mask.Message(e)));
        return Error(Unreachable, 503);
    }

    private const string Unreachable =
        "The database can't be reached, so Lyn can't check whether this console asks for a sign-in. The server's terminal or log has the details.";

    // (HostError has looked at the name asked for)
    private bool IsLocalDevRequest(LynRequest req) => InDevelopment && LocalVisitor.IsLocal(req);

    private bool InDevelopment => _project.Config.Dev && !LynConfig.IsProductionEnv();

    /// <summary>
    /// Signing in without a password: only while nothing else says who may come in, and only at localhost or a loopback
    /// address. A name in studio_hosts or LYN_ADMIN_HOSTS doesn't do: a tunnel's name is one.
    /// </summary>
    private bool QuickSignInAllowed(LynRequest req) =>
        !HasExplicitAuth() && IsLocalDevRequest(req) && LocalVisitor.IsLocalHost(req.Header("host"));

    /// <summary>The page's lists have ids as text; who is signed in has the account's own, as after a sign-in with a password.</summary>
    private static Dictionary<string, object?> WithOwnId(Dictionary<string, object?> listed) =>
        LynAuth.FindAccount(Str(listed["id"]))?.GetValueOrDefault(LynAuth.IdColumn) is { } id ? new(listed) { ["id"] = id } : listed;

    private List<Dictionary<string, object?>> DevAdminAccounts() =>
        Shown(LynAuth.AccountsWithRole(AdminRoles, 200));

    private static List<Dictionary<string, object?>> RbacUsers() => Shown(LynAuth.ImpersonatableAccounts(200));

    private static List<Dictionary<string, object?>> Shown(List<Dictionary<string, object?>> accounts)
    {
        return accounts.Where(row => Str(LynAuth.IdOf(row)).Length > 0).Select(row =>
        {
            string id = Str(LynAuth.IdOf(row));
            string email = Str(row.GetValueOrDefault("email"));
            string name = Str(row.GetValueOrDefault("name"));
            if (name.Length == 0) name = email.Length > 0 ? email : "#" + id;
            return new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["id"] = id, ["name"] = name, ["email"] = email, ["role"] = Str(row.GetValueOrDefault("role"))
            };
        }).ToList();
    }

    private bool CanUserAccessItem(Dictionary<string, object?> item, object? activeUser)
    {
        string ability = Str(item.GetValueOrDefault("ability")).Trim();
        if (ability.Length == 0) return true;
        if (_cfg.Ability is not null || _cfg.Guard is not null || activeUser is not null)
            return LynAuth.Can(ability, activeUser);
        return _cfg.AllowLoopbackDev;
    }

    private LynResponse? AccessError(LynRequest req, bool isApi, bool isAdminSession, object? activeUser)
    {
        LynResponse Refuse(string why) => isApi ? Error("Forbidden", 403) : LynResponse.Html(SharedUi.AdminForbiddenPage(Title, _cfg.Prefix, why), 403);
        if (_cfg.Guard is not null)
            // LynAuth.Can(...) in a guard is about this visitor
            return LynAuth.WithUser(activeUser, () => _cfg.Guard(req)) ? null : Refuse("Your request was rejected by the configured admin guard.");

        bool byAbility = !string.IsNullOrEmpty(_cfg.Ability);
        // Being signed in to the app doesn't make someone an admin: without an Ability that says who is, it takes the
        // console's own session (Authenticate, LYN_ADMIN_PASSWORD, an admin account) or local development
        if (byAbility ? activeUser is null : !isAdminSession)
        {
            bool rule = byAbility || _cfg.Authenticate is not null;
            // (AllowLoopbackDev next to a rule is the app's own wish: the developer needs no sign-in)
            bool mustLogin;
            try { mustLogin = _cfg.RequireLogin ?? (HasEnvCredentials() || (rule ? !_cfg.AllowLoopbackDev : HasAccounts())); }
            catch (Exception e)
            {
                var closed = AccountsUnreachable(e);
                return isApi ? closed : Refuse(Unreachable);
            }
            if (!mustLogin && _cfg.AllowLoopbackDev && IsLocalDevRequest(req)) return null;
            if (isApi) return Error("Unauthenticated", 401);
            if (_cfg.BuiltInLogin) return LynResponse.Html(RenderLoginHtml(req));
            if (_project.Config.LoginPath is not { Length: > 0 } login)
                return LynResponse.Html(SharedUi.AdminForbiddenPage(Title, _cfg.Prefix, "Sign in to the app to open the admin console."), 401);
            return LynResponse.Redirect($"{login}{(login.Contains('?') ? "&" : "?")}next={Uri.EscapeDataString(_cfg.Prefix)}", 302);
        }

        if (byAbility) return LynAuth.Can(_cfg.Ability!, activeUser) ? null : Refuse($"The signed-in account lacks the required '{_cfg.Ability}' permission.");
        return IsConsoleAccount(activeUser!) ? null : Refuse(NotAnAdmin);
    }

    /// <summary>
    /// In development the console answers only to localhost, an IP address and the names the app allows, also with an admin
    /// password: it doesn't stop another site's page from reaching this computer under a name of its own (DNS rebinding).
    /// What the app configures in code, or a password on a server, decides alone unless names are given.
    /// </summary>
    private LynResponse? HostError(LynRequest req)
    {
        string host = (req.Header("host") ?? "").Trim();
        if (host.Length == 0) return null;
        bool configured = _cfg.Guard is not null || !string.IsNullOrEmpty(_cfg.Ability) || _cfg.Authenticate is not null;
        bool local = !HasExplicitAuth() || (InDevelopment && !configured);
        var names = _cfg.AllowedHosts.Concat((LynEnv.Get(HostsEnv) ?? "").Split(','))
            .Where(h => !string.IsNullOrWhiteSpace(h)).Select(LocalVisitor.HostName).ToHashSet(StringComparer.Ordinal);
        if (!local && names.Count == 0) return null;
        string name = LocalVisitor.HostName(host);
        if (names.Contains(name)) return null;
        if (local && (LocalVisitor.IsLocalHost(host) || IsIpAddress(name) || _project.Config.StudioHosts.Contains(name))) return null;
        return Error($"Lyn Admin does not answer to Host '{name}'. Add {HostsEnv}={name}, or name it in AllowedHosts of app.Admin().", 403);
    }

    // Written in full: "1" and "0x7f.1" are addresses for .NET, and names for a browser
    private static bool IsIpAddress(string name) =>
        IPAddress.TryParse(name, out var ip) && (name.Contains(':') || ip.ToString() == name);

    private static LynResponse? AdminCallError(LynRequest req)
    {
        if (req.Header(HeaderName) != "1") return Error($"Missing {HeaderName} header", 403);
        if (req.Header("sec-fetch-site") is { } site && site.Trim().ToLowerInvariant() is not ("same-origin" or "none"))
            return Error("Cross-site requests to Lyn Admin are not allowed", 403);
        return LynStudio.ForeignOrigin(req, HeaderName) ? Error("Cross-origin requests to Lyn Admin are not allowed", 403) : null;
    }

    private static LynResponse WithSecurityHeaders(LynResponse res)
    {
        res.WithHeader("Cache-Control", "no-store");
        res.WithHeader("X-Content-Type-Options", "nosniff");
        res.WithHeader("X-Frame-Options", "DENY");
        res.WithHeader("Content-Security-Policy", "frame-ancestors 'none'");
        res.WithHeader("Cross-Origin-Resource-Policy", "same-origin");
        res.WithHeader("Referrer-Policy", "no-referrer");
        return res;
    }

    private string RenderLoginHtml(LynRequest req)
    {
        bool quick = QuickSignInAllowed(req);
        var admins = new List<Dictionary<string, object?>>();
        if (!HasExplicitAuth() && IsLocalDevRequest(req))
            try { admins = DevAdminAccounts(); }
            catch (Exception e) { AccountsUnreachable(e); } // (the page itself opens; signing in says why it can't)
        // For the developer at another name (myapp.test): where the quick sign-in works
        return SharedUi.AdminLoginPage(Title, _cfg.Prefix, _cfg.StudioUrl?.Invoke(), quick ? admins : new(), !quick && admins.Count > 0);
    }

    // --- Utilities ---

    private static Dictionary<string, object?>? NormalizeUser(object? raw)
    {
        if (raw is null) return null;
        if (raw is Dictionary<string, object?> d) return LynAuth.StripPassword(d);
        if (raw is IDictionary id)
        {
            var m = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (DictionaryEntry e in id) m[Str(e.Key)] = e.Value;
            return LynAuth.StripPassword(m);
        }
        return new Dictionary<string, object?> { ["name"] = raw.ToString() };
    }

    private static string Str(object? v) => v?.ToString() ?? "";
    private static int ToInt(object? v, int def) => v is null ? def : (int.TryParse(v.ToString(), out int i) ? i : def);

    private static string ClassifyType(Type? t, string csType)
    {
        if (t is not null)
        {
            Type eff = Nullable.GetUnderlyingType(t) ?? t;
            if (eff == typeof(bool)) return "bool";
            if (eff == typeof(int) || eff == typeof(long) || eff == typeof(short) || eff == typeof(byte)) return "int";
            if (eff == typeof(double) || eff == typeof(float) || eff == typeof(decimal)) return "float";
            if (eff != typeof(string) && typeof(IEnumerable).IsAssignableFrom(eff)) return "array";
            if (eff == typeof(object)) return "mixed";
        }
        string n = (csType ?? "").Trim().TrimEnd('?');
        if (n is "bool" or "Boolean") return "bool";
        if (n is "int" or "long" or "short" or "byte" or "Int32" or "Int64") return "int";
        if (n is "double" or "float" or "decimal" or "Double" or "Single" or "Decimal") return "float";
        if (Regex.IsMatch(n, @"\A(?:list|dict|array|map)\b|\A(?:List|Dictionary|IEnumerable)<|\[\]\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) return "array";
        if (n is "object" or "Object") return "mixed";
        return "string";
    }

    private static string InferInputType(string name, string typeKind)
    {
        if (typeKind == "bool") return "checkbox";
        if (typeKind is "int" or "float") return "number";
        if (typeKind == "array") return "json";
        string low = Snake(name);
        if (Regex.IsMatch(low, "password|passwd|secret|token")) return "password";
        if (low.Contains("email")) return "email";
        if (Regex.IsMatch(low, @"^(.*_)?date\z")) return "date";
        if (Regex.IsMatch(low, @"^(.*_)?(url|uri|link)\z|website|endpoint|webhook")) return "url";
        if (Regex.IsMatch(low, "body|content|description|notes|bio|message|reason|sql|json|payload|markdown|html|csv")) return "textarea";
        return "text";
    }

    /// <summary>dueDate as due_date: names are recognised in C#'s spelling as in the other languages'.</summary>
    private static string Snake(string name) => Regex.Replace(name, "([a-z0-9])([A-Z])", "$1_$2").ToLowerInvariant();

    private static string DefaultSubmitLabel(string type) => type switch
    {
        AdminType.Table or AdminType.Log => "Load",
        AdminType.Stats or AdminType.Chart or AdminType.Detail => "Fetch",
        AdminType.Form => "Submit",
        AdminType.Action => "Run Action",
        AdminType.Import => "Import CSV",
        _ => "Execute"
    };

    private static string Humanize(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "Item";
        string spaced = Regex.Replace(raw.Replace('_', ' ').Replace('-', ' '), "([a-z])([A-Z])", "$1 $2");
        var words = spaced.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return string.Join(" ", words.Select(w => char.ToUpperInvariant(w[0]) + w[1..]));
    }

    private static string Slugify(string s) => Regex.Replace(s.Trim().ToLowerInvariant(), @"[^a-z0-9]+", "-").Trim('-');
}
