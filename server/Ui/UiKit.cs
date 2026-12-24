using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using LynServer.Compiler;
using LynServer.Json;

namespace LynServer.Ui;

/// <summary>
/// Pre-built UI components and shareable component bundles (<c>lynfs ui:list</c>, <c>ui:add</c>, <c>ui:export</c>,
/// <c>ui:install</c>).
///
/// The built-in components (DataTable, VirtualList, Pagination, CrudPanel) ship inside Lyn.Server as .lynfs sources.
/// <see cref="Add"/> copies one into a project, by default <c>ui/components/</c>, where it becomes the project's own
/// code. Component names are global in a project, so a copy is used as <c>&lt;DataTable ... /&gt;</c> from any page.
///
/// A bundle (<c>Name.lyn-ui.json</c>, schema <see cref="Schema"/>) carries one .lynfs file and its metadata, to share a
/// component on GitHub or elsewhere. A bundle of another Lyn port holds that language's source and is refused.
/// </summary>
public static class UiKit
{
    public const string Schema = "lyn-ui/v1";
    /// <summary>The language field of a Lyn F# bundle (Lyn for PHP bundles have none).</summary>
    public const string Language = "lynfs";

    public sealed record ComponentInfo(string Name, string Summary, string Version, string Category, string[] Tags);

    public static readonly IReadOnlyList<ComponentInfo> Catalog = new List<ComponentInfo>
    {
        new("DataTable", "Live search, column sorting, row selection, per-page selector & pagination", "1.0.0", "Data", new[] { "table", "list", "sort", "search", "pagination" }),
        new("VirtualList", "Windowed viewport list for 10,000+ rows at 60fps", "1.0.0", "Data", new[] { "virtual", "list", "performance", "scroll" }),
        new("Pagination", "Reactive numbered page navigation bar", "1.0.0", "Navigation", new[] { "pagination", "navigation", "ssr", "spa" }),
        new("CrudPanel", "Search, create, inline edit & delete panel with zero custom JS", "1.0.0", "CRUD", new[] { "crud", "table", "form", "admin" })
    };

    /// <summary>A built-in component by name, any case.</summary>
    public static ComponentInfo? Find(string? name) =>
        Catalog.FirstOrDefault(c => c.Name.Equals(name?.Trim(), StringComparison.OrdinalIgnoreCase));

    public static string? SourceFor(string name)
    {
        if (Find(name) is not { } match) return null;
        using var stream = typeof(UiKit).Assembly.GetManifestResourceStream($"LynServer.Ui.Components.{match.Name}.lynfs");
        if (stream is null) return null;
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    /// <summary>Copies a built-in component into the components folder of the project in <paramref name="projectDir"/>.</summary>
    public static string AddToProject(string projectDir, string name, bool force = false)
    {
        using var project = new LynProject(LynConfig.Load(projectDir));
        return Add(name, project.Config.ComponentsDir(), force, project);
    }

    /// <summary>
    /// Copies a built-in component into <paramref name="destDir"/> as <c>&lt;Name&gt;.lynfs</c> (or .lfs, as the project says), after checking that
    /// <paramref name="project"/> builds with it (null: no check). Returns its path.
    /// </summary>
    public static string Add(string name, string destDir, bool force, LynProject? project = null)
    {
        var match = Find(name) ?? throw new ArgumentException($"Unknown UI component '{name}'. Available: {string.Join(", ", Catalog.Select(c => c.Name))}");
        string source = SourceFor(match.Name) ?? throw new InvalidOperationException($"Missing embedded template for {match.Name}");
        return WriteComponent(match.Name, source, destDir, force, project);
    }

    /// <summary>
    /// A .lynfs file as a shareable bundle, after checking that it compiles and defines a component. Writes it to
    /// <paramref name="outFile"/> unless that is null. <paramref name="meta"/> may set name, version, description, author,
    /// license and tags.
    /// </summary>
    public static Dictionary<string, object?> Export(string file, string? outFile = null, Dictionary<string, object?>? meta = null)
    {
        if (!File.Exists(file)) throw new ArgumentException("Component file not found: " + file);
        string source = File.ReadAllText(file, Encoding.UTF8);
        var components = ComponentNames(source, Path.GetFileName(file));
        if (components.Count == 0) throw new ArgumentException($"No components found in {file} (a component is a Capitalized method returning LynNode)");
        string Text(string key, string def) => meta?.GetValueOrDefault(key) is { } v && !string.IsNullOrWhiteSpace(v.ToString()) ? v.ToString()! : def;
        string name = SafeName(Text("name", Path.GetFileNameWithoutExtension(file)));
        var bundle = new Dictionary<string, object?>
        {
            ["schema"] = Schema,
            ["language"] = Language,
            ["name"] = name,
            ["version"] = Text("version", "1.0.0"),
            ["description"] = Text("description", $"Shareable Lyn UI component ({name})"),
            ["author"] = Text("author", ""),
            ["license"] = Text("license", "MIT"),
            ["tags"] = meta?.GetValueOrDefault("tags") as List<object?> ?? new() { "lyn-ui" },
            ["components"] = components,
            ["source"] = source
        };
        if (outFile is not null)
        {
            string full = Path.GetFullPath(outFile);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, LynJson.Stringify(bundle, pretty: true) + "\n", new UTF8Encoding(false));
        }
        return bundle;
    }

    /// <summary>All components of a project in one file, the older format (<c>lynfs ui:export</c> without a component).</summary>
    public static string ExportBundle(string projectDir, string outputFile)
    {
        string outPath = Path.GetFullPath(outputFile);
        string dir = LynConfig.Load(projectDir).ComponentsDir();
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        if (Directory.Exists(dir))
            foreach (string f in SourceFile.In(dir).Order(StringComparer.Ordinal))
                files[Path.GetRelativePath(dir, f).Replace('\\', '/')] = File.ReadAllText(f, Encoding.UTF8);
        Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
        File.WriteAllText(outPath, LynJson.Stringify(new Dictionary<string, object?>
        {
            ["format"] = "lyn-fsharp-ui-bundle/1",
            ["version"] = LynConfig.Version,
            ["files"] = files
        }, pretty: true), new UTF8Encoding(false));
        return outPath;
    }

    /// <summary>Most files one bundle may hold, and the size of one of them.</summary>
    public const int MaxBundleFiles = 500;
    public const int MaxBundleFileBytes = 1024 * 1024;

    /// <summary>Installs a bundle file of either format into the project's components folder. Returns the files written.</summary>
    public static List<string> InstallBundle(string projectDir, string bundleFile, bool force = false)
    {
        if (new FileInfo(bundleFile).Length > (long)MaxBundleFiles * MaxBundleFileBytes / 10)
            throw new ArgumentException("UI bundle is too large");
        string raw = File.ReadAllText(bundleFile, Encoding.UTF8);
        using var project = new LynProject(LynConfig.Load(projectDir)); // (not built: an error elsewhere in the app is no reason to refuse)
        string dir = project.Config.ComponentsDir();
        return ParseBundle(raw).ContainsKey("files") ? InstallFiles(raw, dir, force, project.Config.Extension) : new() { InstallText(raw, dir, force, project) };
    }

    private static Dictionary<string, object?> ParseBundle(string raw)
    {
        try { return LynJson.ParseObject(raw); }
        catch (System.Text.Json.JsonException e) { throw new ArgumentException("Invalid .lyn-ui.json bundle: " + e.Message); }
    }

    /// <summary>
    /// Installs a <see cref="Schema"/> bundle's JSON into <paramref name="destDir"/> after checking that it compiles, and
    /// that <paramref name="project"/> builds with it (null: only the component by itself).
    /// </summary>
    public static string InstallText(string raw, string destDir, bool force, LynProject? project = null)
    {
        var bundle = ParseBundle(raw);
        if (!Schema.Equals(bundle.GetValueOrDefault("schema"))) throw new ArgumentException($"Unsupported UI bundle schema (expected {Schema})");
        if (!Language.Equals(bundle.GetValueOrDefault("language")))
            throw new ArgumentException($"This bundle holds a component for {(bundle.GetValueOrDefault("language") as string is { Length: > 0 } l ? "Lyn '" + l + "'" : "Lyn for PHP (.lyn)")}, not a Lyn F# (.lynfs) one");
        string name = SafeName(bundle.GetValueOrDefault("name") as string);
        if (bundle.GetValueOrDefault("source") is not string source || string.IsNullOrWhiteSpace(source)) throw new ArgumentException("UI bundle is missing component source");
        return InstallSource(name, source, destDir, force, project);
    }

    /// <summary>Writes a component's source to <paramref name="destDir"/> as <c>&lt;Name&gt;.lynfs</c> (or .lfs, as the project says) after checking that it compiles.</summary>
    internal static string InstallSource(string name, string source, string destDir, bool force, LynProject? project)
    {
        string safe = SafeName(name);
        string file = $"{safe}.{project?.Config.Extension ?? SourceFile.Extensions[0]}";
        if (Encoding.UTF8.GetByteCount(source) > MaxBundleFileBytes) throw new ArgumentException($"{file} is too large (max {MaxBundleFileBytes} bytes)");
        if (ComponentNames(source, file).Count == 0) throw new ArgumentException($"{file} defines no component");
        return WriteComponent(safe, source, destDir, force, project);
    }

    /// <summary>The components a .lynfs source defines; throws the compiler's error when it doesn't compile.</summary>
    public static List<string> ComponentNames(string source, string fileName)
    {
        try { return Host.Compiler!.ComponentNames(source, fileName); }
        catch (LynErrors.CompileError e) { throw new ArgumentException($"{fileName}:{e.Line}: {e.Message}", e); }
    }

    private static List<string> InstallFiles(string bundleJson, string dir, bool force, string extension)
    {
        var files = ParseBundle(bundleJson).GetValueOrDefault("files") as Dictionary<string, object?>
            ?? throw new ArgumentException("Invalid UI bundle: missing 'files' map");
        if (files.Count > MaxBundleFiles) throw new ArgumentException($"UI bundle has too many files (max {MaxBundleFiles})");
        string compDir = Path.GetFullPath(dir);

        // Every file is checked before the first is written: a bundle with one bad entry installs nothing
        var plan = new List<(string Dest, string Source)>();
        foreach (var kv in files)
        {
            string rel = kv.Key.Replace('\\', '/').TrimStart('/');
            if (rel.Contains("..", StringComparison.Ordinal) || rel.Any(char.IsControl) || rel.Contains(':')
                || !SourceFile.Is(rel))
                throw new ArgumentException($"Unsafe component filename in bundle: {kv.Key}");
            string dest = SourceFile.Target(Path.GetFullPath(Path.Combine(compDir, SourceFile.Without(rel))), extension);
            if (!LynConfig.Within(dest, compDir)) throw new ArgumentException($"Path escapes components dir: {kv.Key}");
            if (kv.Value is not string source) throw new ArgumentException($"Not a text file in bundle: {kv.Key}");
            if (Encoding.UTF8.GetByteCount(source) > MaxBundleFileBytes)
                throw new ArgumentException($"File too large in bundle: {kv.Key} (max {MaxBundleFileBytes} bytes)");
            // A link inside components/ leads the write elsewhere
            for (string? cur = dest; cur is not null && cur.Length > compDir.Length; cur = Path.GetDirectoryName(cur))
                if (IsLink(cur)) throw new ArgumentException($"Path goes through a symbolic link: {kv.Key}");
            ComponentNames(source, rel);
            if (File.Exists(dest) && !force) continue;
            plan.Add((dest, source));
        }
        foreach (var (dest, source) in plan) Write(dest, source, force, null);
        return plan.Select(p => p.Dest).ToList();
    }

    private static bool IsLink(string path) => new FileInfo(path).LinkTarget is not null;

    private static string WriteComponent(string name, string source, string destDir, bool force, LynProject? project)
    {
        string path = SourceFile.Target(Path.Combine(destDir, SafeName(name)), project?.Config.Extension);
        if (!force && (File.Exists(path) || IsLink(path))) throw new IOException($"Component already exists: {path} (pass --force to overwrite)");
        Write(path, source, force, project);
        return path;
    }

    /// <summary>
    /// Writes a source file for <paramref name="project"/>, unless the project wouldn't build with it: one component or
    /// page with a mistake, or with the name of another, would take every page of the app down. Never through a symbolic
    /// link, which would change a file outside the folder it goes to.
    /// </summary>
    internal static void Write(string path, string source, bool overwrite, LynProject? project)
    {
        if (IsLink(path)) throw new InvalidOperationException($"{path} is a symbolic link; not writing through it");
        if (project?.ProblemWith(path, source) is { } problem) throw new ArgumentException("Not written, because the app would no longer build: " + problem);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        using var fs = new FileStream(path, overwrite ? FileMode.Create : FileMode.CreateNew, FileAccess.Write); // CreateNew: of two at once only one
        fs.Write(Encoding.UTF8.GetBytes(source));
    }

    /// <summary>A component name usable as a file name: letters, digits and underscores, starting with a letter.</summary>
    internal static string SafeName(string? name)
    {
        string n = name ?? "";
        string clean = Regex.Replace(n, "[^A-Za-z0-9_]", "");
        if (n.Contains('/') || n.Contains('\\') || n.Contains("..", StringComparison.Ordinal) || clean.Length == 0 || !char.IsAsciiLetter(clean[0]))
            throw new ArgumentException($"Invalid component name: '{n}'");
        return char.ToUpperInvariant(clean[0]) + clean[1..];
    }
}
