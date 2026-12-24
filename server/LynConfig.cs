using System.Collections.Concurrent;
using LynServer.Env;
using LynServer.Json;

namespace LynServer;

/// <summary>
/// Application configuration loaded from lyn.json plus dot-path runtime config store.
/// </summary>
public sealed class LynConfig
{
    public const string Version = "0.1.0";

    private static volatile bool _productionMarked;
    private static readonly ConcurrentDictionary<string, object?> Store = new(StringComparer.Ordinal);

    public string Root { get; set; }
    /// <summary>The app's name (lyn.json "name"): the page title's default and the Admin Console's title. Null: none given.</summary>
    public string? Name { get; set; }
    /// <summary>The title of a page that sets none: the app's <see cref="Name"/> when it has one.</summary>
    public string Title { get; set; } = "Lyn F# App";
    /// <summary>The first source folder: lyn.json's "sources" (default ui/).</summary>
    public string UiDir { get; set; }
    /// <summary>lyn.json "sources" with more than one folder: the ones after <see cref="UiDir"/>.</summary>
    public List<string> MoreSources { get; set; } = new();
    /// <summary>The pages folder (null: pages/ in the first source folder). See <see cref="PagesDir"/>.</summary>
    public string? Pages { get; set; }
    /// <summary>"pages": false in lyn.json: no page comes from a file's place, only from [Route].</summary>
    public bool FilePages { get; set; } = true;
    /// <summary>Where new components go (null: components/ in the first source folder). See <see cref="ComponentsDir"/>.</summary>
    public string? Components { get; set; }
    public string PublicDir { get; set; }
    public string CacheDir { get; set; }
    /// <summary>lyn.json "database": the SQLite file that becomes LynDb's default connection when the startup class
    /// connects none. Opened on the first query. Null: no database unless the app connects one.</summary>
    public string? Database { get; set; }
    /// <summary>lyn.json "migrations": the folder of the IMigration classes (default database/migrations).</summary>
    public string MigrationsDir { get; set; }
    /// <summary>The extension of the source files that the generators write: "lynfs" or "lfs" (lyn.json "extension"). Both are always read.</summary>
    public string Extension { get; set; } = SourceFile.Extensions[0];
    /// <summary>The port lynfs serve listens on unless --port is given (lyn.json "port").</summary>
    public int Port { get; set; } = DefaultPort;
    public const int DefaultPort = 8080;
    /// <summary>"spa": links load the next page in the background; "mpa": every link loads a whole page.</summary>
    public string Navigation { get; set; } = "spa";
    public string RpcPath { get; set; } = "/_lyn/rpc";
    public string LivePath { get; set; } = "/_lyn/live";
    public string AssetBase { get; set; } = "/_lyn/assets";
    public bool Dev { get; set; } = true;
    public bool Studio { get; set; } = true;
    public bool StudioRemote { get; set; }
    public List<string> StudioHosts { get; set; } = new();
    public bool Csrf { get; set; } = true;
    public bool ServiceOnly { get; set; }
    public long MaxBodyBytes { get; set; } = 10L * 1024L * 1024L;
    /// <summary>Limit for RPC calls and application/json bodies (lyn.json "max_json_bytes", default 1 MiB).</summary>
    public long MaxJsonBytes { get; set; } = 1024L * 1024L;
    /// <summary>Proxies whose X-Forwarded-For / X-Forwarded-Proto / X-Forwarded-Host are believed: IPs or CIDR
    /// ranges (lyn.json "trusted_proxies", LYN_TRUSTED_PROXIES). Empty: those headers are ignored.</summary>
    public List<string> TrustedProxies { get; set; } = new();
    /// <summary>Other hosts Page.redirect may send users to (lyn.json "redirect_hosts").</summary>
    public List<string> RedirectHosts { get; set; } = new();
    /// <summary>Strict-Transport-Security max-age sent on HTTPS responses; 0 = off (lyn.json "hsts": true or seconds).</summary>
    public long HstsMaxAge { get; set; }
    /// <summary>Most live() event streams open at once; more get 503 and the browser falls back to polling
    /// (lyn.json "max_live_streams", default 1000, 0 = no limit).</summary>
    public int MaxLiveStreams { get; set; } = 1000;
    public string? LoginPath { get; set; }
    /// <summary>The code that sets the app up (lyn.json "bootstrap"): a file ("app/AppSetup.fs") or a class name, with
    /// public static void Configure(LynApp app). Default: the class AppSetup, when app/ has one.</summary>
    public string? Bootstrap { get; set; }

    public LynConfig(string root)
    {
        Root = Path.GetFullPath(root);
        UiDir = Path.Combine(Root, "ui");
        PublicDir = Path.Combine(Root, "public");
        CacheDir = Path.Combine(Root, ".lyn-cache");
        MigrationsDir = Path.Combine(Root, "database", "migrations");
        // Production is decided by the environment for every way a config is made, not only Load()
        if (IsProductionEnv())
        {
            Dev = false;
            Studio = false;
        }
        string? proxies = LynEnv.Get("LYN_TRUSTED_PROXIES");
        if (!string.IsNullOrWhiteSpace(proxies))
            TrustedProxies = proxies.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
    }

    public bool StudioEnabled() => Dev && Studio && !IsProductionEnv();

    /// <summary>The body limit for a request: MaxJsonBytes for RPC calls and JSON bodies, else MaxBodyBytes (0 = none).</summary>
    public long BodyLimitFor(string path, string? contentType)
    {
        bool json = path == RpcPath || (contentType ?? "").Contains("json", StringComparison.OrdinalIgnoreCase);
        if (!json || MaxJsonBytes <= 0) return MaxBodyBytes;
        return MaxBodyBytes > 0 ? Math.Min(MaxBodyBytes, MaxJsonBytes) : MaxJsonBytes;
    }

    public static void MarkProduction() => _productionMarked = true;
    public static void ResetProduction() => _productionMarked = false;

    /// <summary>
    /// Whether the app runs in production: one of LYN_ENV, APP_ENV, ASPNETCORE_ENVIRONMENT and DOTNET_ENVIRONMENT names
    /// something other than development, dev, local, test or testing. A name nobody knows ("staging", a typo) must not open
    /// the development tools, so it counts as production, and stderr says so once.
    /// </summary>
    public static bool IsProductionEnv()
    {
        if (_productionMarked) return true;
        bool production = false;
        foreach (string key in EnvironmentKeys) production |= NamesProduction(key, LynEnv.Get(key));
        return production;
    }

    private static readonly string[] EnvironmentKeys = { "LYN_ENV", "APP_ENV", "ASPNETCORE_ENVIRONMENT", "DOTNET_ENVIRONMENT" };

    private static bool NamesProduction(string key, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        switch (value.Trim().ToLowerInvariant())
        {
            case "development" or "dev" or "local" or "test" or "testing": return false;
            case "production" or "prod": return true;
        }
        string shown = $"{key}={Http.LynResponse.LogSafe(value.Trim(), 64)}";
        if (Noticed.TryAdd(shown, true)) Console.Error.WriteLine($"[lyn] {shown} counts as production. Where you develop, write local, development or test");
        return true;
    }

    /// <summary>The folder whose files are pages at the URL of their path; null when lyn.json says "pages": false.</summary>
    public string? PagesDir() => FilePages ? Path.GetFullPath(Pages ?? Path.Combine(UiDir, "pages")) : null;

    /// <summary>Where lynfs ui:add, Studio's UI kit and make:component put components.</summary>
    public string ComponentsDir() => Path.GetFullPath(Components ?? Path.Combine(UiDir, "components"));

    /// <summary>The folders .lynfs files are read from: lyn.json's "sources", and its "pages" and "components" where they are elsewhere.</summary>
    public List<string> SourceDirs()
    {
        var all = new List<string> { Path.GetFullPath(UiDir) };
        all.AddRange(MoreSources.Select(Path.GetFullPath));
        if (Pages is not null && FilePages) all.Add(PagesDir()!);
        if (Components is not null) all.Add(ComponentsDir());
        all = all.Distinct(StringComparer.Ordinal).ToList();
        // A folder inside another one is already read with it
        return all.Where(d => !all.Any(o => o != d && Within(d, o))).ToList();
    }

    /// <summary>
    /// The folders whose .cs files compile with the project: app/ (the server code), the migrations folder, and src/,
    /// where projects made before Lyn C# 0.9 have both. An app/ with a .csproj is a project of its own, not Lyn's.
    /// </summary>
    public List<string> CodeDirs()
    {
        var dirs = new List<string>();
        string app = Path.Combine(Root, "app");
        if (Directory.Exists(app) && !HasProjectFile(app)) dirs.Add(app);
        foreach (string d in new[] { Path.Combine(Root, "src"), Path.GetFullPath(MigrationsDir) })
            if (Directory.Exists(d) && !dirs.Any(o => o == d || Within(d, o))) dirs.Add(d);
        return dirs;
    }

    /// <summary>The .cs files of <see cref="CodeDirs"/>, and lyn.json's "bootstrap" file when it is somewhere else. Sorted; a build's bin/ and obj/ aren't read.</summary>
    public List<string> CodeFiles()
    {
        var files = new SortedSet<string>(StringComparer.Ordinal);
        foreach (string dir in CodeDirs()) files.UnionWith(FilesIn(dir, "*.fs"));
        if (BootstrapFile() is { } boot && File.Exists(boot)) files.Add(boot);
        return files.ToList();
    }

    /// <summary>The project's .lynfs and .lfs files, sorted, wherever its lyn.json says they are.</summary>
    public List<string> SourceFiles()
    {
        var files = new SortedSet<string>(StringComparer.Ordinal);
        foreach (string dir in SourceDirs()) files.UnionWith(SourceFile.In(dir));
        return files.ToList();
    }

    /// <summary>lyn.json's "bootstrap" when it is a file ("app/AppSetup.fs"); null when it is a class name or not given.</summary>
    public string? BootstrapFile()
    {
        string b = (Bootstrap ?? "").Trim();
        return b.EndsWith(".fs", StringComparison.OrdinalIgnoreCase) ? InRoot(b) : null;
    }

    internal static IEnumerable<string> FilesIn(string dir, string pattern)
    {
        if (!Directory.Exists(dir)) yield break;
        var folders = new Stack<string>();
        folders.Push(Path.GetFullPath(dir));
        var linked = new HashSet<string>(StringComparer.Ordinal);
        while (folders.Count > 0)
        {
            string at = folders.Pop();
            string[] files, inside;
            try
            {
                files = Directory.GetFiles(at, pattern);
                inside = Directory.GetDirectories(at);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                continue; // a folder that can't be read has no files
            }
            foreach (string f in files) yield return f;
            foreach (string d in inside)
            {
                string name = Path.GetFileName(d);
                if (name is "bin" or "obj" or "node_modules" || name.StartsWith('.')) continue;
                // Each linked folder once, and none that points up: it would never end, or find every file twice
                if (new DirectoryInfo(d) is { LinkTarget: not null } link && (RealPath(link) is var real && !linked.Add(real) || Within(at + Path.DirectorySeparatorChar, real))) continue;
                folders.Push(d);
            }
        }
    }

    private static string RealPath(DirectoryInfo link)
    {
        try { return link.ResolveLinkTarget(true)?.FullName ?? link.FullName; }
        catch (IOException) { return link.FullName; }
    }

    internal static bool Within(string path, string dir) =>
        path.StartsWith(Path.TrimEndingDirectorySeparator(dir) + Path.DirectorySeparatorChar, StringComparison.Ordinal);

    private static bool HasProjectFile(string dir)
    {
        try { return Directory.EnumerateFiles(dir, "*.fsproj").Any(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    private readonly List<string> _oldNames = new();

    /// <summary>
    /// One line that names what this project still calls by its old name and the new one, such as
    /// <c>lyn.json: "title" is now "name"</c>; null when there is nothing. The old names keep working.
    /// </summary>
    public string? OldNamesNotice()
    {
        var parts = new List<string>();
        if (_oldNames.Count > 0) parts.Add("lyn.json: " + string.Join(", ", _oldNames));
        if (UsesOldSrc()) parts.Add("src/ is now app/ (migrations: database/migrations/)");
        return parts.Count == 0 ? null : string.Join("; ", parts) + " (the old names still work)";
    }

    /// <summary>Where new C# files go: app/, or src/ in a project from before it (and where app/ is a .NET project of its own).</summary>
    internal string NewCodeDir()
    {
        string app = Path.Combine(Root, "app"), src = Path.Combine(Root, "src");
        return Directory.Exists(app) ? (HasProjectFile(app) ? src : app) : UsesOldSrc() ? src : app;
    }

    /// <summary>src/ with .cs files of the app in it; a src/ of .NET projects keeps its name.</summary>
    private bool UsesOldSrc()
    {
        string src = Path.Combine(Root, "src");
        return FilesIn(src, "*.fs").Any() && !FilesIn(src, "*.fsproj").Any();
    }

    /// <summary>Keys of lyn.json whose value has the wrong type, with the type they take.</summary>
    private readonly SortedDictionary<string, string> _wrongTypes = new(StringComparer.Ordinal);

    /// <summary>
    /// One line that names the keys of lyn.json whose value can't be used, such as <c>lyn.json: "port" must be a
    /// number</c>; null when there are none. They count as not set, and everything else in the file still counts;
    /// lynfs check fails until they are right.
    /// </summary>
    public string? WrongTypesNotice() => _wrongTypes.Count == 0 ? null
        : "lyn.json: " + string.Join(", ", _wrongTypes.Select(e => $"\"{e.Key}\" must be {e.Value}")) + " (ignored: the default is used)";

    private static readonly string[] Keys = ("name title sources ui pages components extension public cache navigation bootstrap database migrations port rpc_path live_path asset_base login_path dev studio"
        + " studio_remote csrf service_only max_body_bytes max_json_bytes max_live_streams hsts trusted_proxies redirect_hosts studio_hosts").Split(' ');
    private readonly List<string> _misspelled = new();

    /// <summary>Names keys of lyn.json that nothing reads and that are almost one that is read; null when there are none. (A key of
    /// the app's own is no mistake.)</summary>
    public string? MisspelledNotice() => _misspelled.Count == 0 ? null : "lyn.json: " + string.Join(" ", _misspelled);

    private void FindMisspelled(IEnumerable<string> keys)
    {
        foreach (string key in keys.Where(k => k.Length < 40 && !Keys.Contains(k)))
        {
            var (known, edits) = Keys.Select(k => (k, Edits(key.ToLowerInvariant(), k))).MinBy(k => k.Item2);
            if (edits <= Math.Min(2, (key.Length + 2) / 3)) _misspelled.Add($"\"{LynServer.Http.LynResponse.LogSafe(key)}\" isn't a setting: did you mean \"{known}\"?");
        }
    }

    /// <summary>How many letters to add, drop or change to make one word of the other.</summary>
    private static int Edits(string a, string b)
    {
        var row = Enumerable.Range(0, b.Length + 1).ToArray();
        for (int i = 1; i <= a.Length; i++)
        {
            int corner = row[0];
            row[0] = i;
            for (int j = 1; j <= b.Length; j++)
            {
                int up = row[j];
                row[j] = Math.Min(corner + (a[i - 1] == b[j - 1] ? 0 : 1), Math.Min(up, row[j - 1]) + 1);
                corner = up;
            }
        }
        return row[^1];
    }

    /// <summary>What was said about each project already: a server that reads lyn.json again says it once.</summary>
    private static readonly ConcurrentDictionary<string, bool> Noticed = new(StringComparer.Ordinal);

    internal static void ResetNotices() => Noticed.Clear();

    private void Say(string? notice)
    {
        if (notice is not null && Noticed.TryAdd(Root + "\0" + notice, true)) Console.Error.WriteLine("[lyn] " + notice);
    }

    /// <summary>
    /// Reads the project in <paramref name="dir"/>: its .env (values the process environment doesn't have) and then
    /// lyn.json. Old key and folder names are read too, and named once on stderr (<see cref="OldNamesNotice"/>).
    /// </summary>
    /// <exception cref="InvalidOperationException">lyn.json isn't a JSON object, or its "sources" or "bootstrap" can't be used.</exception>
    public static LynConfig Load(string dir)
    {
        string root = Path.GetFullPath(dir);
        // First: APP_ENV and LYN_TRUSTED_PROXIES of .env count for what follows
        LynEnv.Load(Path.Combine(root, ".env"));
        var cfg = ReadProject(root);
        cfg.Say(cfg.WrongTypesNotice());
        cfg.Say(cfg.MisspelledNotice());
        cfg.Say(cfg.OldNamesNotice());
        return cfg;
    }

    /// <summary>lyn.json alone, without a word and without reading .env: for the editor. Defaults when it can't be read.</summary>
    internal static LynConfig ForEditor(string root)
    {
        try { return ReadProject(Path.GetFullPath(root)); }
        catch (InvalidOperationException) { return new LynConfig(root); }
    }

    private static LynConfig ReadProject(string root)
    {
        var cfg = new LynConfig(root);
        string jsonFile = Path.Combine(root, "lyn.json");
        if (File.Exists(jsonFile))
        {
            Dictionary<string, object?>? settings;
            try
            {
                object? value = LynJson.Parse(File.ReadAllText(jsonFile));
                settings = value as Dictionary<string, object?>;
                if (value is not null && settings is null) throw new InvalidDataException("it holds no JSON object");
            }
            catch (Exception e) when (e is System.Text.Json.JsonException or InvalidDataException or IOException or UnauthorizedAccessException or LynErrors.HttpError or ArgumentException)
            {
                // Not with defaults: the file may have said "studio": false, or which class holds the access rules
                throw new InvalidOperationException($"{jsonFile} can't be read: {e.Message.ReplaceLineEndings(" ")}", e);
            }
            if (settings is not null) cfg.Read(settings);
            // Without its source folders there is no app, and without its bootstrap it would run without its access rules
            foreach (string k in new[] { "sources", "bootstrap" })
                if (cfg._wrongTypes.TryGetValue(k, out string? must)) throw new InvalidOperationException($"{jsonFile}: \"{k}\" must be {must}");
        }
        // Production always wins over lyn.json: no dev mode, no Studio
        if (IsProductionEnv())
        {
            cfg.Dev = false;
            cfg.Studio = false;
        }
        return cfg;
    }

    private string InRoot(string value) => Path.GetFullPath(Path.Combine(Root, value.Trim().Replace('\\', '/')));

    private string? Text(Dictionary<string, object?> m, string key)
    {
        if (!m.TryGetValue(key, out var v) || v is null) return null;
        if (v is not string s || s.Contains('\0')) { WrongType(key, "text"); return null; }
        return string.IsNullOrWhiteSpace(s) ? null : s.Trim();
    }

    private bool? Flag(Dictionary<string, object?> m, string key)
    {
        if (!m.TryGetValue(key, out var v) || v is null) return null;
        if (v is bool b) return b;
        WrongType(key, "true or false");
        return null;
    }

    private long? Number(Dictionary<string, object?> m, string key, long max, string must = "a number")
    {
        if (!m.TryGetValue(key, out var v) || v is null) return null;
        long? n = v switch { long l => l, int i => i, double d when Math.Floor(d) == d && Math.Abs(d) < 9e15 => (long)d, _ => null };
        if (n is >= 0 && n <= max) return n;
        WrongType(key, must);
        return null;
    }

    private List<string>? Texts(Dictionary<string, object?> m, string key)
    {
        if (!m.TryGetValue(key, out var v) || v is null) return null;
        if (v is not List<object?> list) { WrongType(key, "a list of texts"); return null; }
        var texts = new List<string>();
        foreach (var x in list)
        {
            if (x is not string s) WrongType(key, "a list of texts");
            else if (s.Trim().Length > 0) texts.Add(s.Trim());
        }
        return texts;
    }

    private void WrongType(string key, string must) => _wrongTypes.TryAdd(key, must);

    private void Read(Dictionary<string, object?> m)
    {
        FindMisspelled(m.Keys);
        string? s = Text(m, "name");
        if (s is null && (s = Text(m, "title")) is not null) _oldNames.Add("\"title\" is now \"name\"");
        if (s is not null) Name = Title = s;

        ReadSources(m);
        if (m.TryGetValue("pages", out var pages) && pages is false) FilePages = false;
        else if (pages is not null and not string) WrongType("pages", "text or false");
        else if ((s = Text(m, "pages")) is not null) Pages = InRoot(s);
        if ((s = Text(m, "components")) is not null) Components = InRoot(s);
        if (m.TryGetValue("extension", out var ext) && ext is not null)
        {
            if (ext is string e && SourceFile.Extensions.Contains(e)) Extension = e;
            else WrongType("extension", "\"lynfs\" or \"lcs\"");
        }
        if ((s = Text(m, "public")) is not null) PublicDir = InRoot(s);
        if ((s = Text(m, "cache")) is not null) CacheDir = InRoot(s);
        if ((s = Text(m, "navigation")) is not null)
        {
            Navigation = s.ToLowerInvariant();
            if (Navigation == "ssr")
            {
                Navigation = "mpa";
                _oldNames.Add("\"navigation\": \"ssr\" is now \"mpa\"");
            }
            else if (Navigation is not ("spa" or "mpa"))
            {
                Navigation = "spa";
                WrongType("navigation", "\"spa\" or \"mpa\"");
            }
        }
        if ((s = Text(m, "bootstrap")) is not null) Bootstrap = s;
        if ((s = Text(m, "database")) is not null) Database = InRoot(s);
        if ((s = Text(m, "migrations")) is not null) MigrationsDir = InRoot(s);
        if (Number(m, "port", 65535, "a number from 0 to 65535") is { } port) Port = (int)port;

        // Lyn F#'s own settings
        RpcPath = Text(m, "rpc_path") ?? RpcPath;
        LivePath = Text(m, "live_path") ?? LivePath;
        AssetBase = Text(m, "asset_base")?.TrimEnd('/') ?? AssetBase;
        LoginPath = Text(m, "login_path") ?? LoginPath;
        Dev = Flag(m, "dev") ?? Dev;
        Studio = Flag(m, "studio") ?? Studio;
        StudioRemote = Flag(m, "studio_remote") ?? StudioRemote;
        Csrf = Flag(m, "csrf") ?? Csrf;
        ServiceOnly = Flag(m, "service_only") ?? ServiceOnly;
        MaxBodyBytes = Number(m, "max_body_bytes", long.MaxValue) ?? MaxBodyBytes;
        MaxJsonBytes = Number(m, "max_json_bytes", long.MaxValue) ?? MaxJsonBytes;
        MaxLiveStreams = (int)(Number(m, "max_live_streams", int.MaxValue) ?? MaxLiveStreams);
        HstsMaxAge = m.GetValueOrDefault("hsts") is bool hsts ? (hsts ? 31_536_000 : 0) : Number(m, "hsts", long.MaxValue, "true, false or a number of seconds") ?? HstsMaxAge;
        TrustedProxies = Texts(m, "trusted_proxies") ?? TrustedProxies;
        RedirectHosts = Texts(m, "redirect_hosts")?.Select(h => h.ToLowerInvariant()).ToList() ?? RedirectHosts;
        StudioHosts = Texts(m, "studio_hosts")?.Select(h => h.ToLowerInvariant()).ToList() ?? StudioHosts;
    }

    /// <summary>"sources": {"ui": ""}, ["ui"] or just "ui"; before it was "ui": "ui". The value of a folder is not used.</summary>
    private void ReadSources(Dictionary<string, object?> m)
    {
        var folders = m.GetValueOrDefault("sources") switch
        {
            null => new List<object?>(),
            Dictionary<string, object?> map => map.Keys.Cast<object?>().ToList(),
            List<object?> list => list,
            var one => new List<object?> { one }
        };
        var dirs = new List<string>();
        foreach (var f in folders)
        {
            if (f is string s && s.Trim().Length > 0 && !s.Contains('\0')) dirs.Add(InRoot(s));
            else WrongType("sources", "an object or a list of folder names");
        }
        if (dirs.Count == 0 && Text(m, "ui") is { } old)
        {
            dirs.Add(InRoot(old));
            _oldNames.Add("\"ui\" is now \"sources\"");
        }
        if (dirs.Count == 0) return;
        UiDir = dirs[0];
        MoreSources = dirs.Skip(1).ToList();
    }

    // --- Global dot-path Config store (`config("a.b", default)`) ---
    public static void Set(string key, object? value) => Store[key] = value;

    public static void LoadDict(Dictionary<string, object?> data, string prefix = "")
    {
        foreach (var kv in data)
        {
            string fullKey = string.IsNullOrEmpty(prefix) ? kv.Key : $"{prefix}.{kv.Key}";
            Store[fullKey] = kv.Value;
            if (kv.Value is Dictionary<string, object?> nested)
                LoadDict(nested, fullKey);
        }
    }

    public static object? Get(string key, object? fallback = null)
    {
        if (Store.TryGetValue(key, out var direct)) return direct ?? fallback;
        string[] parts = key.Split('.');
        if (parts.Length > 1 && Store.TryGetValue(parts[0], out var cur))
        {
            for (int i = 1; i < parts.Length; i++)
            {
                if (cur is Dictionary<string, object?> d && d.TryGetValue(parts[i], out var next))
                    cur = next;
                else
                    return fallback;
            }
            return cur ?? fallback;
        }
        return fallback;
    }

    public static void ResetStore() => Store.Clear();
}
