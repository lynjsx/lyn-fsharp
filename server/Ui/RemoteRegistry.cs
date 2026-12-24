using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using LynServer.Json;
using LynServer.Util;

namespace LynServer.Ui;

/// <summary>
/// The components of a GitHub repository (by default <see cref="DefaultRepo"/>) for Lyn Studio's Online Explorer and
/// <c>lynfs ui:add owner/repo:path</c>. A library keeps each component in a folder of its own:
/// <code>
/// components/&lt;Category&gt;/&lt;Name&gt;/component/&lt;Name&gt;.lynfs   demo/Demo.lynfs   docs/README.md   faq/FAQ.md
/// </code>
/// and lists them in <c>registry.json</c> at its root; without one the folders are read from GitHub's file tree.
///
/// A branch moves, so what was looked at may not be what gets installed. Every call turns the branch into a commit first
/// and reads all files at that commit; <see cref="InstallPinned"/> records it with the files' sha256 in
/// <see cref="LockFile"/> at the project's root, and a file that no longer matches its commit's record is refused. Owner,
/// repository, branch and paths are checked, only GitHub is asked, redirects aren't followed, and a component must
/// compile before it is written.
/// </summary>
public static class RemoteRegistry
{
    public const string DefaultRepo = "lynjsx/fsharp-components";
    public const string DefaultBranch = "main";
    public const string LockFile = "lyn-ui.lock.json";
    private const string Bundle = ".lyn-ui.json";
    /// <summary>The most bytes read of one file or listing: a component is a few KB.</summary>
    private const int MaxBytes = 5 * 1024 * 1024;
    private static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(5), CommitFor = TimeSpan.FromMinutes(1);

    private static Regex Re(string pattern, RegexOptions more = 0) => new(@"\A(?:" + pattern + @")\z", RegexOptions.CultureInvariant | more);
    private static readonly Regex Repo = Re(@"(?!\.\.?/)[A-Za-z0-9_.-]+/(?!\.\.?\z)[A-Za-z0-9_.-]+");
    private static readonly Regex Branch = Re("[A-Za-z0-9_./-]+");
    private static readonly Regex Commit = Re("[0-9a-fA-F]{40}|[0-9a-fA-F]{64}");
    private static readonly Regex ImageFile = Re(@".*\.(?:svg|png|jpe?g|webp)", RegexOptions.IgnoreCase | RegexOptions.Singleline);
    private static readonly Regex Website = Re(@"https?://[A-Za-z0-9.-]+(?::[0-9]+)?(?:[/?#][^\s<>""']*)?", RegexOptions.IgnoreCase);
    private static readonly Regex InCategory = Re("components/([A-Za-z0-9_-]+)/([A-Za-z0-9_-]+)/(component|demo|docs|faq|preview)/(.+)");
    private static readonly Regex InFolder = Re("(?:components/)?([A-Za-z0-9_-]+)/(component|demo|docs|faq|preview)/(.+)");

    /// <summary>An HTTP answer: what <see cref="SetFetcher"/> returns in tests.</summary>
    public sealed record Answer(int Status, byte[] Body)
    {
        public Answer(int status, string body) : this(status, Encoding.UTF8.GetBytes(body)) { }
        internal string Text => Encoding.UTF8.GetString(Body);
    }

    /// <summary>A file read at a commit. <c>Fields</c> are the bundle's, for a .lyn-ui.json file.</summary>
    public sealed record Preview(string Repo, string Branch, string Commit, string Url, string File, string Kind, string Source,
        Dictionary<string, object?>? Fields, string Sha256)
    {
        internal string Raw { get; init; } = "";

        public Dictionary<string, object?> ToMap() => new()
        {
            ["file"] = File, ["kind"] = Kind, ["source"] = Source, ["bundle"] = Fields,
            ["repo"] = Repo, ["branch"] = Branch, ["commit"] = Commit, ["url"] = Url, ["sha256"] = Sha256
        };
    }

    /// <summary>An installed component: its file, the commit it came from and the sha256 of the installed file.</summary>
    public sealed record Installed(string Path, string LockFile, string Repo, string Branch, string Commit, string File, string Sha256);

    private static readonly ConcurrentDictionary<string, (string Commit, DateTime At)> Commits = new(StringComparer.Ordinal);
    private static readonly object Writing = new();
    private static volatile Func<string, Answer>? _fetcher;

    /// <summary>Replaces the HTTP GET, for tests; null puts GitHub back.</summary>
    public static void SetFetcher(Func<string, Answer>? get)
    {
        _fetcher = get;
        Commits.Clear();
    }

    /// <summary>
    /// The components of a repository: repo, branch, commit, source, empty, cached, categories, tags and items. Kept in
    /// <paramref name="cacheDir"/> for five minutes (null: not kept) unless <paramref name="refresh"/>.
    /// </summary>
    public static Dictionary<string, object?> List(string? repo, string? branch, string? cacheDir, bool refresh)
    {
        string r = CheckRepo(repo), b = CheckBranch(branch);
        string? cache = cacheDir is null ? null : System.IO.Path.Combine(cacheDir, "remote-ui-" + Hash(Encoding.UTF8.GetBytes(r + "@" + b)) + ".json");
        if (!refresh && cache is not null)
        {
            try
            {
                var age = DateTime.UtcNow - System.IO.File.GetLastWriteTimeUtc(cache);
                if (age >= TimeSpan.Zero && age < CacheFor)
                {
                    var known = LynJson.ParseObject(System.IO.File.ReadAllText(cache));
                    if (known.GetValueOrDefault("items") is List<object?>)
                    {
                        known["cached"] = true;
                        return known;
                    }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { /* read it again */ }
        }
        var result = Read(r, b);
        if (cache is not null)
        {
            try
            {
                PrivateFiles.EnsureDir(cacheDir!);
                PrivateFiles.ReplaceAllText(cache, LynJson.Stringify(result));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* the next call asks GitHub again */ }
        }
        return result;
    }

    private static Dictionary<string, object?> Read(string repo, string branch)
    {
        string? commit = ResolveCommit(repo, branch);
        if (commit is null) return Result(repo, branch, "github", new(), null); // no such branch, or nothing committed yet
        var registry = Fetch(RawUrl(repo, commit, "registry.json"));
        if (registry.Status == 200)
        {
            object? data = Json(registry);
            var entries = data as List<object?> ?? (data as Dictionary<string, object?>)?.GetValueOrDefault("components") as List<object?>;
            if (entries is not null) return Result(repo, branch, "registry.json", FromRegistry(repo, commit, entries), commit);
        }
        var tree = Fetch($"https://api.github.com/repos/{repo}/git/trees/{commit}?recursive=1");
        if (tree.Status is 404 or 409) return Result(repo, branch, "github", new(), commit);
        if (tree.Status != 200) throw new InvalidOperationException($"Could not read GitHub repository {repo} (HTTP {tree.Status}{Limited(tree)})");
        if (Json(tree) is not Dictionary<string, object?> files) throw new InvalidOperationException($"Could not read GitHub repository {repo} (its answer is not JSON)");
        return Result(repo, branch, "github-tree", FromTree(repo, commit, files), commit);
    }

    private static object? Json(Answer a)
    {
        try { return LynJson.Parse(a.Text); }
        catch (System.Text.Json.JsonException) { return null; }
    }

    private static List<Dictionary<string, object?>> FromRegistry(string repo, string commit, List<object?> entries)
    {
        var items = new List<Dictionary<string, object?>>();
        foreach (var e in entries.OfType<Dictionary<string, object?>>())
        {
            if (PathOf(e.GetValueOrDefault("file")) is not { } file || !IsComponent(file)) continue;
            var by = e.GetValueOrDefault("contributor") as Dictionary<string, object?> ?? new();
            string website = First("", by.GetValueOrDefault("website"), e.GetValueOrDefault("website")).Trim();
            var tags = (e.GetValueOrDefault("tags") as List<object?> ?? new()).Select(t => First("", t)).Where(t => t.Length > 0).ToList();
            items.Add(Item(repo, commit, First(BaseName(file), e.GetValueOrDefault("name")), First("1.0.0", e.GetValueOrDefault("version")),
                First("", e.GetValueOrDefault("description")), First("General", e.GetValueOrDefault("category")),
                First(Owner(repo), by.GetValueOrDefault("name"), e.GetValueOrDefault("author")), Website.IsMatch(website) ? website : null,
                First("", by.GetValueOrDefault("date"), e.GetValueOrDefault("contributedAt"), e.GetValueOrDefault("date")), tags, file,
                Asset(e.GetValueOrDefault("demo")), Asset(e.GetValueOrDefault("docs")), Asset(e.GetValueOrDefault("faq")), Image(e.GetValueOrDefault("image"))));
        }
        return items;
    }

    private static List<Dictionary<string, object?>> FromTree(string repo, string commit, Dictionary<string, object?> tree)
    {
        var found = new List<(string Key, Dictionary<string, string> Parts)>();
        var alone = new List<string>();
        foreach (var node in (tree.GetValueOrDefault("tree") as List<object?> ?? new()).OfType<Dictionary<string, object?>>())
        {
            if (node.GetValueOrDefault("type") is not "blob" || node.GetValueOrDefault("path") is not string path) continue;
            Match inCategory = InCategory.Match(path), flat = InFolder.Match(path);
            string category, name, part;
            if (inCategory.Success) (category, name, part) = (Words(inCategory.Groups[1].Value), inCategory.Groups[2].Value, inCategory.Groups[3].Value);
            else if (flat.Success) (category, name, part) = ("Components", flat.Groups[1].Value, flat.Groups[2].Value);
            else
            {
                if (IsComponent(path)) alone.Add(path);
                continue;
            }
            string key = category + "/" + name;
            var parts = found.FirstOrDefault(f => f.Key == key).Parts;
            if (parts is null) found.Add((key, parts = new() { ["name"] = name, ["category"] = category }));
            bool fits = part switch { "component" => IsComponent(path), "preview" => Image(path) is not null, _ => Asset(path) is not null };
            if (fits) parts.TryAdd(part, path);
        }
        var items = new List<Dictionary<string, object?>>();
        foreach (var (_, c) in found)
        {
            if (!c.TryGetValue("component", out string? file)) continue;
            var tags = new List<string> { c["category"].ToLowerInvariant(), file.EndsWith(Bundle, StringComparison.Ordinal) ? "bundle" : "lyn" };
            tags.AddRange(new[] { "demo", "docs", "faq" }.Where(c.ContainsKey));
            items.Add(Item(repo, commit, c["name"], "1.0.0", "Component package from " + repo, c["category"], Owner(repo), "https://github.com/" + Owner(repo), "",
                tags.Distinct().ToList(), file, c.GetValueOrDefault("demo"), c.GetValueOrDefault("docs"), c.GetValueOrDefault("faq"), c.GetValueOrDefault("preview")));
        }
        foreach (string file in alone)
        {
            string[] dirs = file.Split('/');
            string category = dirs.Length < 2 ? "General" : Words(dirs[^2]);
            items.Add(Item(repo, commit, BaseName(file), "1.0.0", $"Component from {repo} ({file})", category, Owner(repo), null, "",
                new() { category.ToLowerInvariant(), file.EndsWith(Bundle, StringComparison.Ordinal) ? "bundle" : "lyn" }, file, null, null, null, null));
        }
        return items;
    }

    private static Dictionary<string, object?> Item(string repo, string commit, string name, string version, string description, string category,
        string author, string? website, string contributedAt, List<string> tags, string file, string? demo, string? docs, string? faq, string? image) => new()
        {
            ["name"] = name, ["version"] = version, ["description"] = description, ["category"] = category, ["author"] = author,
            ["website"] = website, ["contributedAt"] = contributedAt, ["tags"] = tags, ["file"] = file, ["demo"] = demo, ["docs"] = docs, ["faq"] = faq,
            ["image"] = image, ["imageUrl"] = image is null ? null : RawUrl(repo, commit, image),
            ["kind"] = file.EndsWith(Bundle, StringComparison.Ordinal) ? "bundle" : "lyn"
        };

    private static Dictionary<string, object?> Result(string repo, string branch, string source, List<Dictionary<string, object?>> items, string? commit) => new()
    {
        ["repo"] = repo, ["branch"] = branch, ["commit"] = commit, ["source"] = source, ["empty"] = items.Count == 0, ["cached"] = false,
        ["categories"] = items.Select(i => (string)i["category"]!).Where(c => c.Length > 0).Distinct().Order(StringComparer.Ordinal).ToList(),
        ["tags"] = items.SelectMany(i => (List<string>)i["tags"]!).Select(t => t.Trim().ToLowerInvariant()).Where(t => t.Length > 0).Distinct().Order(StringComparer.Ordinal).ToList(),
        ["items"] = items
    };

    /// <summary>Reads a component, demo or document. <paramref name="branch"/> may be a commit.</summary>
    public static Preview ReadFile(string? file, string? repo, string? branch)
    {
        string r = CheckRepo(repo), b = CheckBranch(branch);
        string path = Asset(file) ?? throw new ArgumentException($"Invalid remote component file path: '{file}'");
        string commit = ResolveCommit(r, b) ?? throw new ArgumentException($"{r} has no branch or commit '{b}'");
        string url = RawUrl(r, commit, path);
        var a = Fetch(url);
        if (a.Status >= 500)
        {
            // GitHub's file server is down for a moment: its API has the same file
            var api = Fetch($"https://api.github.com/repos/{r}/contents/{EncodePath(path)}?ref={commit}");
            try
            {
                if (api.Status == 200 && (Json(api) as Dictionary<string, object?>)?.GetValueOrDefault("content") is string content)
                    a = new Answer(200, Convert.FromBase64String(content));
            }
            catch (FormatException) { /* the first answer stands */ }
        }
        if (a.Status != 200) throw new InvalidOperationException($"Could not fetch {path} from {r} (HTTP {a.Status}{Limited(a)})");
        string text = a.Text, hash = Hash(a.Body);
        if (path.EndsWith(Bundle, StringComparison.Ordinal))
        {
            var bundle = Json(a) as Dictionary<string, object?>; // shown as it is when it isn't JSON
            return new Preview(r, b, commit, url, path, "bundle", bundle?.GetValueOrDefault("source") as string ?? text, bundle, hash) { Raw = text };
        }
        return new Preview(r, b, commit, url, path, path.EndsWith(".md", StringComparison.Ordinal) ? "markdown" : "lyn", text, null, hash) { Raw = text };
    }

    private static string Limited(Answer a) => a.Status is 403 or 429 ? ": GitHub limits requests, try again later" : "";

    /// <summary>The commit a branch points at (a commit is returned as it is), or null when the repository has no such branch.</summary>
    internal static string? ResolveCommit(string repo, string branch)
    {
        if (Commit.IsMatch(branch)) return branch.ToLowerInvariant();
        string key = repo + "@" + branch;
        if (Commits.TryGetValue(key, out var known) && DateTime.UtcNow - known.At < CommitFor) return known.Commit;
        var a = Fetch($"https://api.github.com/repos/{repo}/commits/{branch}");
        if (a.Status is 404 or 409 or 422) return null;
        if (a.Status is >= 300 and < 400) throw new InvalidOperationException(repo + " has moved on GitHub: use its current owner/name");
        // Not falling back to the branch name: nothing would say then which code was installed
        if (a.Status != 200 || (Json(a) as Dictionary<string, object?>)?.GetValueOrDefault("sha") is not string sha || !Commit.IsMatch(sha))
            throw new InvalidOperationException($"Could not find the commit of {repo}@{branch} (HTTP {a.Status}{Limited(a)})");
        if (Commits.Count > 500) Commits.Clear();
        Commits[key] = (sha.ToLowerInvariant(), DateTime.UtcNow);
        return sha.ToLowerInvariant();
    }

    /// <summary>
    /// Fetches a component, checks that it compiles (with <paramref name="project"/>'s other files, when given), writes it
    /// to <paramref name="destDir"/> and records it in the project's lock file. <paramref name="commit"/> (null: where the
    /// branch points now) is the one the user looked at. A file whose commit is in the lock file with another sha256 was
    /// changed on the way: nothing is written.
    /// </summary>
    public static Installed InstallPinned(string? file, string destDir, string? repo, string? branch, string? commit, bool overwrite, LynProject? project = null)
    {
        if (PathOf(file) is not { } path || !IsComponent(path)) throw new ArgumentException($"Only .lynfs, .lfs or .lyn-ui.json component files can be installed: '{file}'");
        if (commit is not null && !Commit.IsMatch(commit)) throw new ArgumentException($"Not a commit: '{commit}'");
        string b = CheckBranch(branch);
        var p = ReadFile(path, repo, commit ?? b);
        lock (Writing) return Write(p, path, destDir, b, overwrite, project); // each install reads the lock file and writes it back
    }

    private static Installed Write(Preview p, string path, string destDir, string branch, bool overwrite, LynProject? project)
    {
        string lockFile = System.IO.Path.Combine(ProjectRoot(destDir), LockFile);
        var components = ReadLock(lockFile);
        foreach (var e in components.Values.OfType<Dictionary<string, object?>>())
        {
            if (p.Repo.Equals(e.GetValueOrDefault("repo")) && path.Equals(e.GetValueOrDefault("file")) && p.Commit.Equals(e.GetValueOrDefault("commit"))
                && !p.Sha256.Equals(e.GetValueOrDefault("sourceSha256")))
                throw new InvalidOperationException($"{path} from {p.Repo}@{p.Commit} doesn't match the sha256 in {lockFile}: the download was changed on the way, nothing was installed");
        }
        string written = p.Kind == "bundle" ? UiKit.InstallText(p.Raw, destDir, overwrite, project) : UiKit.InstallSource(BaseName(path), p.Source, destDir, overwrite, project);
        try
        {
            string hash = Hash(System.IO.File.ReadAllBytes(written));
            // Renamed to the other extension since: it is still this component
            foreach (string other in SourceFile.Extensions.Select(e => $"{SourceFile.Without(written)}.{e}").Where(o => !System.IO.File.Exists(o))) components.Remove(LockKey(lockFile, other));
            components[LockKey(lockFile, written)] = new Dictionary<string, object?>
            {
                ["repo"] = p.Repo, ["branch"] = branch, ["commit"] = p.Commit, ["file"] = path, ["url"] = p.Url, ["sourceSha256"] = p.Sha256, ["sha256"] = hash,
                ["installedAt"] = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)
            };
            var sorted = new Dictionary<string, object?>();
            foreach (var kv in components.OrderBy(c => c.Key, StringComparer.Ordinal)) sorted[kv.Key] = kv.Value;
            string tmp = lockFile + ".tmp";
            System.IO.File.WriteAllText(tmp, LynJson.Stringify(new Dictionary<string, object?> { ["lockfileVersion"] = 1, ["components"] = sorted }, pretty: true) + "\n");
            System.IO.File.Move(tmp, lockFile, overwrite: true);
            return new Installed(written, lockFile, p.Repo, branch, p.Commit, path, hash);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new IOException($"Installed {written}, but could not write {lockFile}: {e.Message}", e);
        }
    }

    private static Dictionary<string, object?> ReadLock(string lockFile)
    {
        if (!System.IO.File.Exists(lockFile)) return new();
        try
        {
            if (LynJson.ParseObject(System.IO.File.ReadAllText(lockFile)).GetValueOrDefault("components") is Dictionary<string, object?> components) return components;
        }
        catch (System.Text.Json.JsonException) { /* below */ }
        // Never written over when it can't be read: it is the record of what was installed
        throw new InvalidOperationException(lockFile + " is not a Lyn UI lock file");
    }

    private static string LockKey(string lockFile, string path) =>
        System.IO.Path.GetRelativePath(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(lockFile))!, System.IO.Path.GetFullPath(path)).Replace('\\', '/');

    /// <summary>The nearest folder at or above <paramref name="dir"/> with a lyn.json, else <paramref name="dir"/>.</summary>
    private static string ProjectRoot(string dir)
    {
        for (string? p = System.IO.Path.GetFullPath(dir); p is not null; p = System.IO.Path.GetDirectoryName(p))
            if (System.IO.File.Exists(System.IO.Path.Combine(p, "lyn.json"))) return p;
        return dir;
    }

    internal static string CheckRepo(string? repo)
    {
        string r = (repo ?? "").Trim();
        return Repo.IsMatch(r) ? r : throw new ArgumentException($"Invalid GitHub repository '{r}' (expected owner/repo)");
    }

    internal static string CheckBranch(string? branch)
    {
        string b = (branch ?? "").Trim();
        return !b.Contains("..", StringComparison.Ordinal) && Branch.IsMatch(b) ? b : throw new ArgumentException($"Invalid branch name: '{b}'");
    }

    /// <summary>A relative path without .. in it, or null.</summary>
    private static string? PathOf(object? v)
    {
        string f = (v as string ?? "").Trim().TrimStart('/');
        return f.Length == 0 || f.Contains("..", StringComparison.Ordinal) || f.Contains('\\') ? null : f;
    }

    private static bool IsComponent(string file) =>
        PathOf(file) is not null && (SourceFile.Is(file) || file.EndsWith(Bundle, StringComparison.Ordinal));

    private static string? Asset(object? v) => PathOf(v) is { } f && (IsComponent(f) || f.EndsWith(".md", StringComparison.Ordinal)) ? f : null;

    private static string? Image(object? v) => PathOf(v) is { } f && ImageFile.IsMatch(f) ? f : null;

    private static string Owner(string repo) => repo[..repo.IndexOf('/')];

    private static string BaseName(string file)
    {
        string n = file[(file.LastIndexOf('/') + 1)..];
        return n.EndsWith(Bundle, StringComparison.Ordinal) ? n[..^Bundle.Length] : SourceFile.Name(n);
    }

    private static string Words(string s) =>
        string.Join(' ', s.Split('-', '_').Where(w => w.Length > 0).Select(w => char.ToUpperInvariant(w[0]) + w[1..]));

    /// <summary>The first of a registry's values that says something: what isn't text or a number is as if it weren't there.</summary>
    private static string First(string def, params object?[] values)
    {
        foreach (object? v in values)
        {
            string? s = v switch { string t => t, int or long or double or decimal => LynJson.NumberText(v) ?? Convert.ToString(v, CultureInfo.InvariantCulture), _ => null };
            if (!string.IsNullOrWhiteSpace(s)) return s;
        }
        return def;
    }

    /// <summary>A file's address: its name encoded, so that a ? or # in it can't end the path and name another file.</summary>
    private static string RawUrl(string repo, string commit, string file) => $"https://raw.githubusercontent.com/{repo}/{commit}/{EncodePath(file)}";

    private static string EncodePath(string file) => string.Join('/', file.Split('/').Select(Uri.EscapeDataString));

    internal static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static Answer Fetch(string url) => _fetcher is { } test ? test(url) : Download(url);

    private static readonly Lazy<HttpClient> Http = new(() => OutboundHttp.Create(TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(8)));

    /// <summary>One GET, tried three times when the server is down for a moment or can't be reached.</summary>
    internal static Answer Download(string url)
    {
        var last = new Answer(503, "");
        for (int attempt = 1; attempt <= 3; attempt++)
        {
            try
            {
                last = Get(url);
                if (last.Status is not (502 or 503 or 504)) return last;
            }
            catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException)
            {
                if (attempt == 3) throw new InvalidOperationException($"Could not reach GitHub ({url}): {e.Message}", e);
            }
            if (attempt < 3) Thread.Sleep(150 * attempt);
        }
        return last;
    }

    private static Answer Get(string url)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8)); // the client's own timeout ends with the headers
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("User-Agent", "lyn-studio/" + LynConfig.Version);
        req.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");
        using var res = Http.Value.Send(req, HttpCompletionOption.ResponseHeadersRead, limit.Token);
        using var body = res.Content.ReadAsStream(limit.Token);
        using var closing = limit.Token.Register(body.Dispose);
        using var all = new MemoryStream();
        var part = new byte[16384];
        try
        {
            for (int n; (n = body.Read(part, 0, part.Length)) > 0;)
            {
                all.Write(part, 0, n);
                if (all.Length > MaxBytes) throw new InvalidOperationException($"{url} is larger than {MaxBytes / 1024 / 1024} MB");
            }
        }
        catch (ObjectDisposedException e) { throw new IOException("the answer took longer than 8 s", e); }
        return new Answer((int)res.StatusCode, all.ToArray());
    }
}
