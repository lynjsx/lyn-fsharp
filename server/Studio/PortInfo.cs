using System.Runtime.InteropServices;
using LynServer.Json;
using LynServer.Ui;

namespace LynServer.Studio;

/// <summary>
/// What Studio's and the Admin Console's pages show that differs between Lyn ports: the framework's name, language and
/// file extension, the sections this port has, and the texts and code samples in F#. The pages themselves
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
        ["lang"] = "fsharp",
        ["version"] = LynConfig.Version,
        ["fileExt"] = "." + extension,
        ["runtime"] = ".NET",
        ["runtimeVersion"] = RuntimeInformation.FrameworkDescription.Replace(".NET ", ""),
        ["componentsRepo"] = RemoteRegistry.DefaultRepo,
        ["keywords"] = new[]
        {
            "let", "type", "match", "with", "fun", "module", "open", "if", "then", "elif", "else", "for", "in", "do", "rec", "mutable", "private", "of", "option", "list",
            "string", "bool", "int", "int64", "float", "decimal", "unit", "Some", "None", "task", "state", "LynNode", "lynfs", "fsharp"
        }
    };

    public static Dictionary<string, object?> StudioText() => new()
    {
        ["envEmpty"] = "No .env variables loaded. Lyn reads the file <code>.env</code> in the project folder.",
        ["cacheEmpty"] = "Nothing is cached. Keep a slow result with <code>Cache.remember \"key\" 60 (fun () -&gt; ...)</code>.",
        ["servicesEmpty"] = "No services elsewhere. Name one with <code>Setup.service \"billing\" \"http://...\" secret</code> in app/AppSetup.fs.",
        ["rpcPlaceholder"] = "Server function name (e.g. saveTask)",
        ["middlewareEmpty"] = "Nothing runs around every request. Add something with <code>app |&gt; Setup.around (fun request next -&gt; ...)</code> in app/AppSetup.fs.",
        ["accountsEmpty"] = "No accounts discovered: the database has no <code>users</code> table with a <code>name</code> or an <code>email</code>.",
        ["dbNotConnected"] = "No database connected. Set <code>\"database\": \"database/app.sqlite\"</code> in lyn.json (it needs the <code>sqlite3</code> program).",
        ["queueEmpty"] = "No active or delayed jobs in the queue. Send one with <code>Queue.dispatch \"job_name\" {| id = 7 |}</code>.",
        ["queueProgressEmpty"] = "No tracked progress yet. Call <code>job.Progress(50, \"Half of it\")</code> in a job.",
        ["liveEmpty"] = "No channels registered. Name them with <code>Live.allow [ \"orders\"; \"orders:*\" ]</code> in app/AppSetup.fs"
            + " (without it a page can follow any channel), and follow one in a component with <code>live \"orders\" (orders ())</code>.",
        ["liveEventsEmpty"] = "No events yet. Tell a channel something with <code>liveNotify \"orders\"</code> in a server function, or <code>Live.send \"orders\" {| id = 7 |}</code>.",
        ["schedulesEmpty"] = "No scheduled tasks. Add one with <code>Schedule.cron \"clean-up\" \"0 3 * * *\" (fun () -&gt; ...)</code> in app/AppSetup.fs,"
            + " and run <code>lynfs schedule:work</code>.",
        ["schedulesNote"] = "Tasks run while <code>lynfs dev</code>, <code>lynfs schedule:work</code> or <code>lynfs serve --worker</code> does. Two schedulers can run"
            + " the same task at once.",
        ["mailEmpty"] = "No mail sent yet. Send one with <code>Mail.send \"ann@example.com\" \"Welcome\" (&lt;p&gt;Hello&lt;/p&gt;)</code>.",
        ["crudAuthLabel"] = "Protect with <code>[&lt;Auth&gt;]</code>",
        ["bundlePlaceholder"] = "{\"schema\":\"lyn-ui/v1\",\"language\":\"lynfs\",\"name\":\"MyCard\",\"source\":\"let MyCard () = <b>...</b>\"}"
    };

    public static Dictionary<string, object?> AdminText() => new()
    {
        ["emptyTitle"] = "Quickstart: give functions an [&lt;Admin&gt;] attribute",
        ["emptyIntro"] = "There are no screens yet. Add <code>[&lt;Admin(...)&gt;]</code> to any <code>[&lt;Route&gt;]</code> endpoint,"
            + " server function, or plain function of a <code>.lynfs</code> file (or make routes below <code>/api/admin/</code>):",
        ["emptyCode"] = """
            [<Admin(Group = "Users", Type = AdminType.Table, Title = "All Users")>]
            [<Auth "admin">]
            let listAdminUsers (search: string option) =
                Db.rows ("SELECT id, name, email FROM users WHERE name LIKE ?", ("%" + defaultArg search "" + "%"))

            [<Admin(Group = "Users", Type = AdminType.Action, Title = "Sign everybody out", Confirm = "Really?")>]
            [<Auth "admin">]
            let signEverybodyOut () = {| ended = Db.run "DELETE FROM sessions" |}
            """,
        ["discoveryAttribute"] = "[<Admin>]",
        ["discoveryRegistered"] = "registered",
        // {name} raw; {nameJson}, {iconJson}, {descriptionJson} as JSON strings; {order}, {nextOrder} numbers;
        // {slug} the group's slug and {slugIdent} the slug with non-alphanumerics as _
        ["groupSnippet"] = """
            // app/AppSetup.fs: the tab "{name}"
            Setup.adminTab {nameJson} {iconJson} {order} {descriptionJson}

            // One more screen in this tab (in a .lynfs file):
            [<Admin(Group = {nameJson}, Type = AdminType.Table, Title = "New Panel", Order = {nextOrder})>]
            [<Auth "admin">]
            let example_{slugIdent} () = Db.rows "SELECT id, name FROM users"
            """,
        ["permissionAttr"] = "[<Permission>]",
        ["rbacDbWarn"] = "<strong>Database not connected:</strong> Roles and User Groups are kept in this process's memory and end with it. Set"
            + " <code>\"database\"</code> in lyn.json to keep them.",
        ["rbacNoPermissions"] = "No permission objects match. Add <code>&lt;div permission=\"key\"&gt;</code> or <code>isAllowed \"key\"</code> in a"
            + " <code>.lynfs</code> component, or define a custom permission object in the Permission Objects tab."
    };

    /// <summary>The Admin Console's Docs tab: sections of HTML with the tokens the page fills in.</summary>
    public static object? AdminDocs() => LynJson.ParseObject(SharedUi.Resource("LynServer.Studio.admin-docs.json")).GetValueOrDefault("sections");

    /// <summary>The "Built-in" list of Studio's Auth &amp; Middleware tab.</summary>
    public static List<Dictionary<string, object?>> BuiltinMiddlewares() => new()
    {
        Builtin("Setup.sessions", "Setup.sessions app", "Signs in the user of the session cookie that Auth.signIn sets"),
        Builtin("Setup.tokens", "Setup.tokens app", "Signs in the user of an Authorization: Bearer token from Token.issue"),
        Builtin("Setup.safeHeaders", "Setup.safeHeaders app", "Adds X-Content-Type-Options, X-Frame-Options, Referrer-Policy and Permissions-Policy"),
        Builtin("Setup.cors", "Setup.cors [ \"https://app.example.com\" ] app", "CORS headers and OPTIONS preflight for the origins you name"),
        Builtin("Setup.before, Setup.around", "app |> Setup.before (fun request -> ...)", "A function of yours in front of, or around, every request"),
        Builtin("[<Auth>]", "[<Auth>] or [<Auth \"admin\">]", "Requires a signed-in user and optionally an ability (302 to \"login_path\" or 401 on pages, 401/403 on endpoints and server functions)"),
        Builtin("[<Permission>]", "[<Permission \"tasks.delete\">]", "Requires a permission that roles and user groups grant (401/403)"),
        Builtin("[<RateLimit>]", "[<RateLimit(60, 60)>]", "Requests of one address in so many seconds, with HTTP 429 beyond"),
        Builtin("[<Middleware>]", "[<Middleware(typeof<Audit>)>]", "Runs a class that implements ILynMiddleware around one page, layout, endpoint or server function")
    };

    private static Dictionary<string, object?> Builtin(string name, string usage, string description) =>
        new() { ["name"] = name, ["usage"] = usage, ["description"] = description };
}
