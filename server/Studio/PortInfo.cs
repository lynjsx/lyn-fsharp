using System.Runtime.InteropServices;
using LynServer.Json;
using LynServer.Ui;

namespace LynServer.Studio;

/// <summary>
/// What Studio's and the Admin Console's pages show that differs between Lyn ports: the framework's name, language and
/// file extension, the sections this port has, and the texts and code samples in C#. The pages themselves
/// (Studio/Resources/ui) are the same files in every port.
///
/// The texts are HTML written here, never user data: the pages put them in as they are.
/// </summary>
internal static class PortInfo
{
    /// <summary>Mails are kept in development only: they hold sign-in links and people's addresses.</summary>
    public static bool KeepsMail => !LynConfig.IsProductionEnv();

    /// <summary>Every Studio section (tab.section) there is here; the pages hide the ones a port leaves out.</summary>
    public static List<string> StudioFeatures() => Sections.Where(s => s != "activity.mail" || KeepsMail).ToList();

    private static readonly string[] Sections =
    {
        "overview.summary", "overview.env", "overview.cache",
        "routes.pages", "routes.endpoints", "routes.rpc", "routes.services", "routes.playground",
        "graph",
        "auth.impersonation", "auth.matrix", "auth.global", "auth.builtin",
        "db.tables", "db.sql", "db.migrations", "db.queue", "db.connections",
        "activity.live", "activity.schedules", "activity.mail",
        "ui.catalog", "ui.remote", "ui.crud", "ui.export", "ui.install",
        "profiler",
        "diagnostics", "diagnostics.files"
    };

    /// <summary>Every feature of the Admin Console.</summary>
    public static readonly string[] AdminFeatures = { "groups", "login", "devLogin", "rbac", "rbac.inspect", "docs", "csv.import", "csv.export" };

    public static Dictionary<string, object?> Framework(string extension) => new()
    {
        ["name"] = "Lyn F#",
        ["id"] = "lyn-fsharp",
        ["lang"] = "csharp",
        ["version"] = LynConfig.Version,
        ["fileExt"] = "." + extension,
        ["runtime"] = ".NET",
        ["runtimeVersion"] = RuntimeInformation.FrameworkDescription.Replace(".NET ", ""),
        ["componentsRepo"] = RemoteRegistry.DefaultRepo,
        ["keywords"] = new[]
        {
            "using", "namespace", "var", "string", "bool", "int", "long", "double", "decimal", "object", "record", "struct", "sealed", "override",
            "async", "await", "is", "not", "with", "Dict", "List", "LynNode", "lynfs", "csharp"
        }
    };

    public static Dictionary<string, object?> StudioText() => new()
    {
        ["envEmpty"] = "No .env variables loaded. Lyn reads the file <code>.env</code> in the project folder.",
        ["cacheEmpty"] = "Nothing is cached. Keep a slow result with <code>LynCache.Remember(\"key\", 60, () =&gt; ...)</code>.",
        ["servicesEmpty"] = "No remote microservices registered. Call <code>LynService.RegisterService(\"billing\", \"http://...\", secret)</code> in app/LynStartup.cs.",
        ["rpcPlaceholder"] = "Server function name (e.g. saveTask)",
        ["middlewareEmpty"] = "No global middlewares registered via <code>app.Use(...)</code>.",
        ["accountsEmpty"] = "No accounts discovered. Connect a DB with a <code>users</code> table or call <code>LynAuth.SetAccountsResolver(() =&gt; ...)</code> in app/LynStartup.cs.",
        ["dbNotConnected"] = "No database connected. Set <code>\"database\": \"database/app.sqlite\"</code> in lyn.json (it needs the <code>sqlite3</code> program),"
            + " or call <code>LynDb.ConnectAdo(new NpgsqlConnection(\"...\"))</code> in app/LynStartup.cs.",
        ["queueEmpty"] = "No active or delayed jobs in queue. Dispatch jobs with <code>dispatch(\"job_name\", dict(...))</code>.",
        ["queueProgressEmpty"] = "No tracked progress yet. Call <code>job.Progress(percent, message)</code> inside a job handler.",
        ["liveEmpty"] = "No channels registered. Name them with <code>LiveHub.Global.Allow(\"orders\", \"orders:*\")</code> in app/LynStartup.cs"
            + " (without it a page can follow any channel), and follow one in a component with <code>live(\"orders\", ...)</code>.",
        ["liveEventsEmpty"] = "No events yet. Publish one with <code>liveNotify(\"orders\", dict(\"id\", 7))</code> in a server function,"
            + " or <code>LiveHub.Global.Notify(\"orders\", payload)</code> elsewhere.",
        ["schedulesEmpty"] = "No scheduled tasks. Add one with <code>LynSchedule.Cron(\"clean-up\", \"0 3 * * *\", () =&gt; ...)</code> in app/LynStartup.cs,"
            + " and run <code>lynfs schedule:work</code>.",
        ["schedulesNote"] = "Tasks run while <code>lynfs schedule:work</code> (or <code>lynfs serve --worker</code>) does. The lock of"
            + " <code>PreventOverlap()</code> is in the memory of one process: two schedulers can run the same task at once.",
        ["mailEmpty"] = "No mail sent yet. Send one with <code>LynMail.Send(\"ann@example.com\", \"Welcome\", \"&lt;p&gt;Hello&lt;/p&gt;\")</code>.",
        ["crudAuthLabel"] = "Protect with <code>[Auth]</code>",
        ["bundlePlaceholder"] = "{\"schema\":\"lyn-ui/v1\",\"language\":\"lynfs\",\"name\":\"MyCard\",\"source\":\"public LynNode MyCard() { ... }\"}"
    };

    public static Dictionary<string, object?> AdminText() => new()
    {
        ["emptyTitle"] = "Quickstart — Annotate Endpoints &amp; Server Functions with [Admin]",
        ["emptyIntro"] = "No admin endpoints or server functions were discovered yet. Add <code>[Admin(...)]</code> to any <code>[Route]</code> endpoint,"
            + " server function, or plain <code>.lynfs</code> function (or create routes under <code>/api/admin/*</code>):",
        ["emptyCode"] = """
            [Admin(Group = "Users", Type = AdminType.Table, Title = "All Users")]
            [Route("/api/admin/users")]
            public Dict listAdminUsers(string search = "") { ... }

            [Admin(Group = "Users", Type = AdminType.Import, Title = "Import Users CSV", Columns = new[] { "name", "email", "role" })]
            [Route("/api/admin/users/import", "POST")]
            public Dict importAdminUsers(UploadedFile? file, bool dryRun = false) { ... }
            """,
        ["discoveryAttribute"] = "[Admin]",
        ["discoveryRegistered"] = "AdminRegistry.Register()",
        // {name} raw; {nameJson}, {iconJson}, {descriptionJson} as JSON strings; {order}, {nextOrder} numbers;
        // {slug} the group's slug and {slugIdent} the slug with non-alphanumerics as _
        ["groupSnippet"] = """
            // app/LynStartup.cs — Tab configuration for "{name}"
            AdminGroups.Group({nameJson}, icon: {iconJson}, order: {order}, description: {descriptionJson});

            // Add another endpoint or admin-only function to this tab (in a .lynfs file):
            [Admin(Group = {nameJson}, Type = AdminType.Table, Title = "New Panel", Order = {nextOrder})]
            [Route("/api/admin/{slug}/example")]
            public Dict example_{slugIdent}() { return dict("items", new List<Dict>()); }
            """,
        ["permissionAttr"] = "[Permission]",
        ["rbacDbWarn"] = "<strong>Database not connected:</strong> Roles and User Groups are kept in this process's memory and end with it. Set"
            + " <code>\"database\"</code> in lyn.json or call <code>LynDb.Connect(...)</code> in app/LynStartup.cs to keep them.",
        ["rbacNoPermissions"] = "No permission objects match. Add <code>&lt;div permission=\"key\"&gt;</code> or <code>isAllowed(\"key\")</code> in a"
            + " <code>.lynfs</code> component, or define a custom permission object in the Permission Objects tab."
    };

    /// <summary>The Admin Console's Docs tab: sections of HTML with the tokens the page fills in.</summary>
    public static object? AdminDocs() => LynJson.ParseObject(SharedUi.Resource("LynServer.Studio.admin-docs.json")).GetValueOrDefault("sections");

    /// <summary>The "Built-in" list of Studio's Auth &amp; Middleware tab.</summary>
    public static List<Dictionary<string, object?>> BuiltinMiddlewares() => new()
    {
        Builtin("SecurityHeadersMiddleware", "app.Use(new SecurityHeadersMiddleware())", "Adds X-Content-Type-Options, X-Frame-Options, Referrer-Policy and Permissions-Policy"),
        Builtin("CorsMiddleware", "app.Use(new CorsMiddleware(\"https://app.example.com\"))", "CORS headers and OPTIONS preflight for the origins you name"),
        Builtin("LynApp.SessionMiddleware", "app.Use(LynApp.SessionMiddleware())", "Signs in the user of the session cookie made with LynAuth.EncodeSession"),
        Builtin("LynApp.BearerTokenMiddleware", "app.Use(LynApp.BearerTokenMiddleware())", "Signs in the user of an Authorization: Bearer token from LynAuth.IssueToken"),
        Builtin("[Auth]", "[Auth] or [Auth(\"admin\")]", "Requires a signed-in user and optionally an ability (302 to \"login_path\" or 401 on pages, 401/403 on endpoints and server functions)"),
        Builtin("[Permission]", "[Permission(\"tasks.delete\")]", "Requires a permission that roles and user groups grant (401/403)"),
        Builtin("[RateLimit]", "[RateLimit(Max = 60, Per = 60)]", "Per-address rate limit (requests per seconds) with HTTP 429"),
        Builtin("[Middleware]", "[Middleware(typeof(Audit))]", "Runs a class that implements ILynMiddleware around one page, layout, endpoint or server function")
    };

    private static Dictionary<string, object?> Builtin(string name, string usage, string description) =>
        new() { ["name"] = name, ["usage"] = usage, ["description"] = description };
}
