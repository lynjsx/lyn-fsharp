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
              "bootstrap": "app/AppSetup.fs",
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
            /build/
            node_modules/

            """);
        yield return ("app/AppSetup.fs", """
            module AppSetup

            open Lyn

            /// Runs once when the app starts: sessions, who may do what, jobs.
            let configure (app: LynApp) =
                // Who is signed in comes from the cookie that Auth.signIn sets; APP_KEY from .env signs it
                Setup.sessions app

                // In production the Admin Console opens for the people you choose:
                // Auth.gate "admin" (fun user -> user.text "role" = "admin")
                // Setup.admin "admin" app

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
                [<Route "/api/ping">]
                [<Public>]
                let ping () = {| ok = true; runtime = "lyn-fsharp" |}

                """);
            yield return ("ui/api/items.lynfs", """
                type Item = { id: int64; name: string }

                [<Route "/api/items">]
                [<Public>]
                let listItems () = {| items = Db.query<Item> "SELECT id, name FROM items ORDER BY id DESC LIMIT 100" |}

                [<Route("/api/items", Methods = [| "POST" |])>]
                [<Public>]
                [<RateLimit(60, 60)>]
                let createItem (name: string) : Item =
                    let clean = name.Trim()
                    validate [ "name", clean, "required|max:120" ]
                    { id = Db.insertRow ("items", {| name = clean |}); name = clean }

                """);
            yield return ("database/migrations/M20260101000000_create_items.fs", """
                /// Run with `lynfs migrate`, undone with `lynfs migrate:rollback`.
                module M20260101000000_create_items

                open Lyn

                let up () = Schema.create "items" (fun t -> t.Id().String("name"))

                let down () = Schema.drop "items"

                """);
            yield break;
        }

        string projects = preset == "saas" ? "\n            <a href=\"/projects\">Projects</a>" : "";
        yield return ("ui/pages/layout.lynfs", $$"""
            let Layout (children: LynNode) =
                Page.head "<link rel=\"stylesheet\" href=\"/style.css\">"

                <div class="site">
                    <nav>
                        <a href="/">Home</a>{{projects}}
                        <a href="/_lyn/studio" data-reload>Studio</a>
                        <a href="/_lyn/admin" data-reload>Admin</a>
                    </nav>
                    <main>{children}</main>
                </div>

            """);
        string shown = LynProject.EscHtml(name).Replace("{", "&#123;").Replace("}", "&#125;");
        if (preset == "minimal")
        {
            yield return ("ui/pages/index.lynfs", $$$"""
                let Home () =
                    let count = state 0
                    Page.title {{{quoted}}}

                    <section>
                        <h1>Welcome to {{{shown}}}</h1>
                        <button onClick={fun _ -> count <- count + 1}>Clicked {count} times</button>
                    </section>

                """);
            yield return ("ui/components/.gitkeep", "");
            yield break;
        }
        yield return ("ui/pages/index.lynfs", $$$"""
            /// Runs on the server: the button below calls it.
            [<Rpc>]
            [<Public>]
            let greet (name: string) : string = $"Hello from F#, {name.Trim()}!"

            let Home () =
                let name = state ""
                let answer = state ""
                Page.title {{{LynJson.Quote("Home — " + name)}}}

                <section>
                    <h1>Welcome to {{{shown}}}</h1>
                    <p>Edit <code>ui/pages/index.lynfs</code> and save: the page changes by itself.</p>
                    <p>
                        <input value={name} placeholder="Your name" aria-label="Your name" onInput={fun e -> name <- e.value} />
                        {" "}<button onClick={fun _ -> answer <- greet name}>Greet</button>
                    </p>
                    {if answer <> "" then <p>{answer}</p>}
                    <Counter label="Clicks" />
                </section>

            """);
        yield return ("ui/pages/not_found.lynfs", """
            let NotFound () =
                Page.status 404
                Page.title "Not found"

                <section>
                    <h1>Nothing here</h1>
                    <p>There is no page at <code>{Page.path ()}</code>. <a href="/">Go home</a></p>
                </section>

            """);
        yield return ("ui/components/Counter.lynfs", """
            /// Runs in the browser: a click changes its state without asking the server.
            let Counter (label: string) =
                let count = state 0

                <p>
                    {label}: <strong>{count}</strong>
                    {" "}<button onClick={fun _ -> count <- count + 1}>+1</button>
                </p>

            """);
    }
}
