using System.Security.Cryptography;
using System.Text;
using LynServer.Json;
using LynServer.Ui;

namespace LynServer.Cli;

/// <summary>The files of <c>lynfs new</c>: the standard layout every Lyn port shares (docs/project-structure.md).</summary>
internal static class AppScaffold
{
    internal static readonly string[] Presets = { "minimal", "api", "saas" };

    /// <summary>Writes a new app into <paramref name="dir"/>, which must be new or empty (a .git folder may be there).</summary>
    internal static void Create(string dir, string preset, string extension)
    {
        if (File.Exists(dir)) throw new IOException($"'{dir}' is a file, not a directory");
        if (Directory.Exists(dir) && Directory.EnumerateFileSystemEntries(dir).Any(e => Path.GetFileName(e) != ".git"))
            throw new IOException($"Directory '{dir}' already exists and is not empty.");

        foreach (var (name, text) in Files(AppTitle(Path.GetFileName(dir)), preset))
        {
            string Named(string s) => s.Replace(".lynfs", "." + extension, StringComparison.Ordinal).Replace("\"extension\": \"lynfs\"", $"\"extension\": \"{extension}\"", StringComparison.Ordinal);
            string file = Path.Combine(dir, Named(name));
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, Named(text).ReplaceLineEndings("\n"), new UTF8Encoding(false));
        }
        if (preset != "saas") return;
        using var project = LynProject.FromDir(dir);
        CrudScaffold.Generate(project, "Project", CrudScaffold.ParseFields("name:string,plan:string:nullable"));
    }

    /// <summary>The app's name from its folder's: "my-shop" is "My Shop".</summary>
    internal static string AppTitle(string folder)
    {
        var words = folder.Split(new[] { '-', '_', '.', ' ' }, StringSplitOptions.RemoveEmptyEntries).Select(w => char.ToUpperInvariant(w[0]) + w[1..]);
        return string.Join(' ', words) is { Length: > 0 } title ? title : "Lyn App";
    }

    private static IEnumerable<(string Name, string Text)> Files(string name, string preset)
    {
        string quoted = LynJson.Quote(name);
        yield return ("lyn.json", $$"""
            {
              "name": {{quoted}},
              "sources": {
                "ui": ""
              },
              "pages": "ui/pages",
              "components": "ui/components",
              "extension": "lynfs",
              "public": "public",
              "cache": ".lyn-cache",
              "navigation": "spa",
              "bootstrap": "app/LynStartup.cs",
              "database": "database/app.sqlite",
              "migrations": "database/migrations",
              "port": 8080
            }

            """);
        yield return (".env", $"""
            APP_NAME={quoted}
            APP_ENV=local
            # Signs sessions and tokens. Every environment has its own; anyone who knows it can sign in as anyone.
            APP_KEY={Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32))}
            # The database is lyn.json's "database" (database/app.sqlite), unless app/LynStartup.cs connects another one:
            # DATABASE_URL="Host=127.0.0.1;Database=app;Username=app;Password=..."

            """);
        yield return (".gitignore", """
            .env
            .env.*
            !.env.example
            *.pem
            *.key
            *.p12
            .lyn-cache/
            database/*.sqlite
            database/*.sqlite-*
            /storage/
            bin/
            obj/
            node_modules/

            """);
        yield return ("app/LynStartup.cs", """
            using LynServer.Http;

            /// <summary>Runs once when the app starts (lyn.json's "bootstrap"): sessions, middleware, the database, jobs.</summary>
            public static class LynStartup
            {
                public static void Configure(LynApp app)
                {
                    // The user of the session cookie LynAuth.EncodeSession makes; APP_KEY from .env signs it
                    app.Use(LynApp.SessionMiddleware());

                    // Another database than lyn.json's "database", with its ADO.NET provider:
                    // LynDb.ConnectAdo(new Npgsql.NpgsqlConnection(LynEnv.Get("DATABASE_URL")));

                    // In production the Admin Console opens for the people you choose:
                    // app.Admin(new AdminPanel.Config { Ability = "admin" });
                }
            }

            """);
        yield return ("public/style.css", """
            body { margin: 0; font: 16px/1.6 system-ui, -apple-system, sans-serif; color: #1f2937; background: #fff; }
            .site { max-width: 780px; margin: 0 auto; padding: 24px; }
            nav { display: flex; gap: 16px; padding-bottom: 16px; border-bottom: 1px solid #e5e7eb; margin-bottom: 28px; }
            nav a { color: #2563eb; text-decoration: none; font-weight: 500; }
            button { font: inherit; padding: 6px 12px; border: 1px solid #d1d5db; border-radius: 6px; background: #f9fafb; cursor: pointer; }
            input { font: inherit; padding: 6px 10px; border: 1px solid #d1d5db; border-radius: 6px; }

            """);
        yield return ("database/migrations/.gitkeep", "");

        if (preset == "api")
        {
            yield return ("ui/pages/.gitkeep", "");
            yield return ("ui/components/.gitkeep", "");
            yield return ("ui/api/health.lynfs", """
                [Route("/api/ping")]
                public Dict ping() {
                    return dict("ok", true, "runtime", "lyn-fsharp");
                }

                """);
            yield return ("ui/api/items.lynfs", """
                [Route("/api/items")]
                public Dict itemsList() {
                    return dict("items", LynDb.Table("items").OrderBy("id", "DESC").Limit(100).Get());
                }

                [Route("/api/items", Methods = new[] { "POST" })]
                public Dict itemsCreate(LynRequest req) {
                    var data = validate(req.JsonMap(), stringMap("name", "required|max:120"));
                    long id = LynDb.Table("items").Insert(dict("name", get(data, "name")));
                    return dict("id", id, "name", get(data, "name"));
                }

                """);
            yield return ("database/migrations/M20260101000000_create_items.cs", """
                using LynServer.Db;

                /// <summary>Run with `lynfs migrate`, undone with `lynfs migrate:rollback`.</summary>
                public sealed class M20260101000000_create_items : LynDb.IMigration
                {
                    public void Up(LynDb.Conn db) =>
                        LynDb.Schema.Create(db, "items", t => t.Id().String("name"));

                    public void Down(LynDb.Conn db) =>
                        LynDb.Schema.DropIfExists(db, "items");
                }

                """);
            yield break;
        }

        string projects = preset == "saas" ? "\n                <a href=\"/projects\">Projects</a>" : "";
        yield return ("ui/pages/layout.lynfs", $$"""
            public LynNode Layout(LynNode children) {
                Page.head("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\" />");
                Page.head("<link rel=\"stylesheet\" href=\"/style.css\" />");

                return (
                    <div class="site">
                        <nav>
                            <a href="/">Home</a>{{projects}}
                            <a href="/_lyn/studio" data-reload>Studio</a>
                            <a href="/_lyn/admin" data-reload>Admin</a>
                        </nav>
                        <main>{children}</main>
                    </div>
                );
            }

            """);
        string shown = LynProject.EscHtml(name).Replace("{", "&#123;").Replace("}", "&#125;");
        if (preset == "minimal")
        {
            yield return ("ui/pages/index.lynfs", $$$"""
                public LynNode Home() {
                    int count = state(0);
                    Page.title({{{quoted}}});

                    return (
                        <section>
                            <h1>Welcome to {{{shown}}}</h1>
                            <button onClick={() => { count = count + 1; }}>Clicked {count} times</button>
                        </section>
                    );
                }

                """);
            yield return ("ui/components/.gitkeep", "");
            yield break;
        }
        yield return ("ui/pages/index.lynfs", $$$"""
            /// <summary>A server function: the button below calls it over /_lyn/rpc.</summary>
            public string greet(string name) {
                return "Hello from C#, " + trim(name) + "!";
            }

            public LynNode Home() {
                string name = state("");
                string answer = state("");
                Page.title({{{LynJson.Quote("Home — " + name)}}});

                return (
                    <section>
                        <h1>Welcome to {{{shown}}}</h1>
                        <p>Edit <code>ui/pages/index.lynfs</code> and save to see hot reloading.</p>
                        <p>
                            <input value={name} placeholder="Your name" aria-label="Your name" onInput={e => { name = e.target.value; }} />
                            {" "}<button onClick={() => { answer = greet(name); }}>Greet</button>
                        </p>
                        {answer != "" ? <p>{answer}</p> : null}
                        <Counter label="Clicks" />
                    </section>
                );
            }

            """);
        yield return ("ui/pages/not_found.lynfs", """
            public LynNode NotFound() {
                Page.status(404);
                Page.title("Not found");

                return (
                    <section>
                        <h1>Nothing here</h1>
                        <p>There is no page at <code>{Page.path}</code>. <a href="/">Go home</a></p>
                    </section>
                );
            }

            """);
        yield return ("ui/components/Counter.lynfs", """
            /// <summary>Runs in the browser: clicking changes its state without a request to the server.</summary>
            public LynNode Counter(string label) {
                int count = state(0);

                return (
                    <p>
                        {label}: <strong>{count}</strong>
                        {" "}<button onClick={() => { count = count + 1; }}>+1</button>
                    </p>
                );
            }

            """);
    }
}
