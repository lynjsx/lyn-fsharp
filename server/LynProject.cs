using System.Runtime.CompilerServices;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using LynServer.Compiler;
using LynServer.Json;
using LynServer.Runtime;

namespace LynServer;

/// <summary>
/// Discovers, compiles (in-process via .NET SDK Roslyn into collectible AssemblyLoadContext),
/// loads, hot-reloads, and routes all .lynfs files in a project.
/// </summary>
public sealed partial class LynProject : IDisposable
{
    private static readonly AsyncLocal<LynProject?> ActiveLocal = new();

    public sealed record CompEntry(
        string Name, object Instance, MethodInfo Method, string Js, JsEmitter.CompMeta? Meta,
        string File, int Line, Analyzer.RouteAnn? Route, Analyzer.AuthAnn? Auth,
        List<Analyzer.PermissionAnn> Permissions, List<Analyzer.Param> Params, Analyzer.RateLimitAnn? RateLimit = null,
        IReadOnlyList<Http.ILynMiddleware>? Middlewares = null, string? Debug = null);

    public sealed record PageRoute(
        string Pattern, Regex Regex, List<string> ParamNames, string Comp,
        List<string> Layouts, string File, bool Explicit);

    public sealed record EndpointRoute(
        string Pattern, Regex Regex, List<string> ParamNames, List<string> Methods,
        string Name, object Instance, MethodInfo Method, List<Analyzer.Param> FnParams,
        Analyzer.AuthAnn? Auth, Analyzer.RateLimitAnn? RateLimit, List<Analyzer.PermissionAnn> Permissions,
        AdminMeta? Admin, string DocSummary, string File, int Line, IReadOnlyList<Http.ILynMiddleware>? Middlewares = null);

    public sealed record AdminFnEntry(
        string Name, object Instance, MethodInfo Method, List<Analyzer.Param> Params,
        Analyzer.AuthAnn? Auth, Analyzer.RateLimitAnn? RateLimit, List<Analyzer.PermissionAnn> Permissions,
        AdminMeta? Admin, string DocSummary, string File, int Line, IReadOnlyList<Http.ILynMiddleware>? Middlewares = null);

    public sealed record RenderResult(
        string Html, int Status, Dictionary<string, string> Headers,
        string? RedirectUrl, int RedirectStatus, ComponentContext Context, bool RedirectExternal = false);

    public sealed record CheckResult(int Files, List<Dictionary<string, object?>> Diagnostics, bool Ok)
    {
        /// <summary>The checked files, called as in the diagnostics.</summary>
        public List<string> Paths { get; init; } = new();
    }
    public sealed record RouteMatch<T>(T Route, Dictionary<string, string> Params);
    public sealed record FragmentResult(string Html, ComponentContext Context);

    private sealed record CompiledPattern(Regex Regex, List<string> Names);

    private readonly object _sync = new();
    // Each build makes its own; one that fails leaves the last build's in place
    private Dictionary<string, FileCompiler.CompiledFile> _compiledFiles = new(StringComparer.Ordinal);
    private List<string> _sourceMapped = new();
    private Dictionary<string, CompEntry> _components = new(StringComparer.Ordinal);
    private List<PageRoute> _pageRoutes = new();
    private List<EndpointRoute> _endpoints = new();
    private List<AdminFnEntry> _adminOnlyFunctions = new();
    /// <summary>The state of the source files the running build was made of; null: the last build failed (or there was none).</summary>
    private string? _builtFrom;
    private System.Runtime.Loader.AssemblyLoadContext? _currentLoadContext;
    private Assembly? _currentAssembly;

    /// <summary>The top-level types compiled from the project's .lynfs files and its app/ and migrations (empty before the first build).</summary>
    public IEnumerable<Type> CompiledTypes() =>
        _currentAssembly is null ? Array.Empty<Type>() : _currentAssembly.GetTypes().Where(t => !t.IsNested);

    /// <summary>A class of the project's compiled code (its .cs and .lynfs files), by full or simple name.</summary>
    public Type? FindCompiledType(string name)
    {
        var asm = _currentAssembly;
        if (asm is null) return null;
        return asm.GetType(name) ?? asm.GetTypes().FirstOrDefault(t => t.Name == name && !t.IsNested);
    }

    public LynConfig Config { get; }
    public LiveHub LiveHub { get; } = LiveHub.Global;
    public ServerRegistry ServerRegistry { get; private set; } = new();
    public PageRoute? NotFoundRoute { get; private set; }
    public string VersionHash { get; private set; } = "";

    public IReadOnlyDictionary<string, CompEntry> Components => _components;
    public IReadOnlyList<PageRoute> PageRoutes => _pageRoutes;
    public IReadOnlyList<EndpointRoute> Endpoints => _endpoints;
    public IReadOnlyList<AdminFnEntry> AdminOnlyFunctions => _adminOnlyFunctions;
    public IReadOnlyDictionary<string, FileCompiler.CompiledFile> CompiledFiles => _compiledFiles;

    /// <summary>Sees the compiled assembly before any of its code can run, and throws to refuse it (Studio's remote demos).</summary>
    internal Action<byte[]>? InspectAssembly { get; init; }

    public LynProject(LynConfig config)
    {
        Config = config;
    }

    public static LynProject FromDir(string dir) => new LynProject(LynConfig.Load(dir)).Load();

    public void Dispose()
    {
        lock (_sync)
        {
            UnloadContext();
            foreach (string fqcn in _sourceMapped) LynSourceMap.Unregister(fqcn);
            _sourceMapped.Clear();
        }
    }

    private void UnloadContext()
    {
        var prev = _currentLoadContext;
        _currentLoadContext = null;
        if (prev is not null)
        {
            try { prev.Unload(); } catch { /* ignore */ }
        }
    }

    public LynProject Load()
    {
        Rebuild();
        return this;
    }

    /// <summary>
    /// Builds again when a .lynfs or .cs file of the project changed since the running build. Throws the compiler's
    /// error when it doesn't build (again on each call until the file is right); the last build stays in place then.
    /// </summary>
    public bool ReloadIfChanged()
    {
        if (!Config.Dev) return false;
        lock (_sync)
        {
            if (_builtFrom is not null && _builtFrom == CodeState()) return false;
            Rebuild();
            return true;
        }
    }

    /// <summary>A file as it would be, for <see cref="ProblemWith"/>: the build reads this text in place of what is on disk.</summary>
    private (string Path, string Source)? _planned;

    private List<string> DiscoverFiles()
    {
        var files = Config.SourceFiles();
        if (_planned is { } p && !files.Contains(p.Path))
        {
            files.Add(p.Path);
            files.Sort(StringComparer.Ordinal);
        }
        return files;
    }

    private string SourceOf(string path) =>
        _planned is { } p && p.Path == path ? p.Source : Unsaved?.Invoke(path) ?? File.ReadAllText(path, Encoding.UTF8);

    /// <summary>For the language server: a file's text as it is in the editor, or null for the one on disk.</summary>
    public Func<string, string?>? Unsaved { get; set; }

    private string CodeState() => StateOf(Config.SourceFiles().Concat(Config.CodeFiles()));

    /// <summary>When and how large each file is, as one short text: it changes with any of them, and reads none.</summary>
    private string StateOf(IEnumerable<string> files)
    {
        var sb = new StringBuilder();
        foreach (string f in files)
        {
            var info = new FileInfo(f);
            sb.Append(DisplayPath(f)).Append('|');
            if (info.Exists) sb.Append(info.LastWriteTimeUtc.Ticks).Append('|').Append(info.Length);
            sb.Append('\n');
        }
        return FileCompiler.Sha1Hex(sb.ToString());
    }

    /// <summary>
    /// What /_lyn/hmr answers: "code" changes with every .lynfs and .cs file of the project, "css" with the stylesheets
    /// in public/. It compiles nothing, so a file with a mistake counts as a change too.
    /// </summary>
    public Dictionary<string, object?> HmrFingerprint() => new(StringComparer.Ordinal)
    {
        ["code"] = CodeState(),
        ["css"] = StateOf(LynConfig.FilesIn(Config.PublicDir, "*.css").OrderBy(f => f, StringComparer.Ordinal)),
        ["version"] = VersionHash
    };

    /// <summary>How long the last build took, in milliseconds, and when it ended.</summary>
    public double LastBuildMs { get; private set; }
    public DateTimeOffset? LastBuildAt { get; private set; }

    public void Rebuild()
    {
        lock (_sync)
        {
            var before = (_compiledFiles, _sourceMapped, _components, _pageRoutes, _endpoints, _adminOnlyFunctions, NotFoundRoute, ServerRegistry, VersionHash);
            string state = CodeState();
            _builtFrom = null;
            _compiledFiles = new(StringComparer.Ordinal);
            _sourceMapped = new();
            _components = new(StringComparer.Ordinal);
            _pageRoutes = new();
            _endpoints = new();
            _adminOnlyFunctions = new();
            NotFoundRoute = null;
            ServerRegistry = new ServerRegistry();
            var clock = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                Build();
                foreach (string fqcn in before._sourceMapped) LynSourceMap.Unregister(fqcn);
                _builtFrom = state;
            }
            catch
            {
                foreach (string fqcn in _sourceMapped) LynSourceMap.Unregister(fqcn);
                (_compiledFiles, _sourceMapped, _components, _pageRoutes, _endpoints, _adminOnlyFunctions, NotFoundRoute, ServerRegistry, VersionHash) = before;
                throw;
            }
            finally
            {
                LastBuildMs = clock.Elapsed.TotalMilliseconds;
                LastBuildAt = DateTimeOffset.UtcNow;
            }
        }
    }

    private void Build()
    {
        var paths = DiscoverFiles();
        var code = Config.CodeFiles();
        if (paths.Count == 0 && code.Count == 0 && Host.Compiler is not { HasApp: true })
        {
            VersionHash = BrowserRuntime.Version();
            return;
        }

        var compiler = Host.Compiler ?? throw new InvalidOperationException("This program has no compiler: it runs what lynfs build made");
        var made = compiler.Compile(Config, paths.Select(p => (p, SourceOf(p))).ToList(),
            code.Select(p => (p, SourceOf(p))).ToList(), _checkOnly, InspectAssembly);
        Take(made);
    }

    /// <summary>Only finds mistakes: no assembly, and none of the app's code is loaded.</summary>
    private bool _checkOnly;

    /// <summary>Runs what was compiled before, by lynfs build: no compiler and no sources.</summary>
    public LynProject Load(HostBuild made)
    {
        lock (_sync)
        {
            Take(made);
            _builtFrom = "";
        }
        return this;
    }

    private void Take(HostBuild made)
    {
        foreach (var cf in made.Files) _compiledFiles[cf.File] = cf;
        var hashes = made.Files.Select(f => f.Hash).ToList();
        var browserCalls = BrowserCalls(_compiledFiles.Values);
        CheckNames(browserCalls);
        VersionHash = FileCompiler.Sha1Hex(string.Join("|", hashes) + "|" + BrowserRuntime.Version())[..12];
        if (made.Assembly is null) return;
        UnloadContext();
        _currentLoadContext = made.LoadContext;
        _currentAssembly = made.Assembly;
        foreach (var cf in made.Files)
        {
            LynSourceMap.Register(cf.FullClassName, cf.File, DisplayPath(cf.File), Array.Empty<int>());
            _sourceMapped.Add(cf.FullClassName);
        }
        foreach (string p in Config.CodeFiles()) LynSourceMap.Register(p, DisplayPath(p));

        var layoutsByDir = LayoutsByDir(_compiledFiles.Select(kv => (kv.Key, kv.Value.Analysis)));

        foreach (var kv in _compiledFiles)
        {
            string path = kv.Key;
            var cf = kv.Value;
            if (cf.Analysis.Components.Count + cf.Analysis.Functions.Count == 0) continue;
            Type type = made.Assembly.GetType(cf.FullClassName) ?? throw new InvalidOperationException($"{cf.FullClassName} isn't in the compiled app");
            object instance = type;

            foreach (var cd in cf.Analysis.Components)
            {
                MethodInfo method = FindMethod(type, cd.Name, cd.Params.Count)!;
                cf.JsComponents.TryGetValue(cd.Name, out string? js);
                cf.Meta.TryGetValue(cd.Name, out var meta);
                _components[cd.Name] = new CompEntry(
                    cd.Name, instance, method, js ?? "", meta, path, cd.Line,
                    cd.Route, cd.Auth, cd.Permissions, cd.Params, cd.RateLimit,
                    CreateMiddlewares(type, cd.Name, cd.Line, cd.Middlewares, path), cf.JsDebug.GetValueOrDefault(cd.Name));
            }

            foreach (var page in PagesOf(path, cf.Analysis))
            {
                var pat = CompilePattern(page.Pattern);
                var route = new PageRoute(page.Pattern, pat.Regex, pat.Names, page.Comp, LayoutsForFile(path, layoutsByDir), path, page.Explicit);
                if (page.NotFound) NotFoundRoute = route;
                else _pageRoutes.Add(route);
            }

            foreach (var fn in cf.Analysis.Functions)
            {
                MethodInfo? m = FindMethod(type, fn.Name, fn.Params.Count);
                if (m is null) continue;

                if (fn.Route is not null)
                {
                    var pat = CompilePattern(fn.Route.Path);
                    _endpoints.Add(new EndpointRoute(
                        fn.Route.Path, pat.Regex, pat.Names, fn.Route.Methods, fn.Name,
                        instance, m, fn.Params, fn.Auth, fn.RateLimit, fn.Permissions,
                        fn.Admin, fn.DocSummary, path, fn.Line, CreateMiddlewares(type, fn.Name, fn.Line, fn.Middlewares, path)));
                }
                else if (!fn.IsPrivate)
                {
                    // [Admin] functions are for the Admin Console only, never for /_lyn/rpc
                    if (fn.Admin is not null)
                    {
                        _adminOnlyFunctions.Add(new AdminFnEntry(
                            fn.Name, instance, m, fn.Params, fn.Auth, fn.RateLimit,
                            fn.Permissions, fn.Admin, fn.DocSummary, path, fn.Line, CreateMiddlewares(type, fn.Name, fn.Line, fn.Middlewares, path)));
                    }
                    else
                    {
                        ServerRegistry.Register(new ServerRegistry.Entry(
                            fn.Name, instance, m, fn.Params, fn.Auth, fn.RateLimit, fn.Service,
                            fn.Permissions, fn.Admin, fn.DocSummary, path, fn.Line, CreateMiddlewares(type, fn.Name, fn.Line, fn.Middlewares, path))
                        { CalledFromBrowser = browserCalls.Contains(fn.Name) });
                    }
                }
            }
        }

        CheckGuardsApply();

        // Sort routes: explicit first, static segments before params, catch-all last
        _pageRoutes.Sort(ComparePageRoutes);
    }

    private static IReadOnlyList<Http.ILynMiddleware>? CreateMiddlewares(
        Type type, string target, int line, List<Analyzer.MiddlewareAnn> declared, string file)
    {
        if (declared.Count == 0) return null;
        var types = type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly).First(m => m.Name == target)
            .GetCustomAttributes<MiddlewareAttribute>().Select(m => m.MiddlewareType).ToList();
        var made = new List<Http.ILynMiddleware>();
        foreach (var t in types)
        {
            if (!typeof(Http.ILynMiddleware).IsAssignableFrom(t) || t.IsAbstract || t.GetConstructor(Type.EmptyTypes) is null)
                throw new LynErrors.CompileError($"[<Middleware(typeof<{t.Name}>)>]: the class must implement ILynMiddleware and have a public constructor without parameters (or run it around every request: app.Use({t.Name}(...)) |> ignore)", file, line, 1);
            made.Add((Http.ILynMiddleware)Activator.CreateInstance(t)!);
        }
        return made;
    }

    // [Auth] and [Permission] are checked whenever a component renders. [RateLimit] and [Middleware] belong to a request,
    // so on a component that is neither page nor layout they would do nothing, and nobody would notice.
    private void CheckGuardsApply()
    {
        var served = new HashSet<string>(StringComparer.Ordinal);
        foreach (var r in _pageRoutes)
        {
            served.Add(r.Comp);
            served.UnionWith(r.Layouts);
        }
        foreach (var c in _components.Values)
        {
            if ((c.RateLimit is null && c.Middlewares is null) || served.Contains(c.Name)) continue;
            throw new LynErrors.CompileError($"{(c.RateLimit is not null ? "[<RateLimit>]" : "[<Middleware>]")} does nothing on {c.Name}: it is neither a page nor a layout. Put it on the page, or on the server function it calls", c.File, c.Line, 1);
        }
    }

    /// <summary>
    /// The server functions that browser code of these files calls: the only ones a visitor can reach at /_lyn/rpc.
    /// Browser code may not call an [Admin] function (only the Admin Console calls those).
    /// </summary>
    private static HashSet<string> BrowserCalls(IEnumerable<FileCompiler.CompiledFile> files)
    {
        var all = files.ToList();
        var calls = new HashSet<string>(StringComparer.Ordinal);
        foreach (var cf in all) calls.UnionWith(cf.BrowserCalls);
        foreach (var cf in all)
        {
            foreach (var fn in cf.Analysis.Functions)
            {
                if (fn.Admin is null || fn.Route is not null || fn.IsPrivate || !calls.Contains(fn.Name)) continue;
                var caller = all.First(c => c.BrowserCalls.Contains(fn.Name));
                throw new LynErrors.CompileError(
                    $"{fn.Name} has [<Admin>]: only the Admin Console calls it, so browser code can't. Write a function for this page that does what its visitors may do",
                    caller.File, CallLine(caller, fn.Name), 1);
            }
        }
        return calls;
    }

    private static int CallLine(FileCompiler.CompiledFile cf, string fn)
    {
        string[] lines = (cf.Analysis.RawSource ?? "").Split('\n');
        var re = new System.Text.RegularExpressions.Regex(@"(?<![A-Za-z0-9_.])" + System.Text.RegularExpressions.Regex.Escape(fn) + @"\s*\(");
        for (int i = 0; i < lines.Length; i++)
            if (re.IsMatch(lines[i]) && !lines[i].Contains("public ")) return i + 1;
        return 1;
    }

    private static readonly Regex PartNameRe = new("(?<=/)([:*])[^/]*", RegexOptions.CultureInvariant);

    /// <summary>
    /// Components and server functions are known by their name in the whole app: of two with one name, the one loaded
    /// last would replace the other, with its guards (a [Permission] on one, none on the other). A compile error.
    /// Endpoints are known by their URL, and a file's own code calls its own functions: those may share a name.
    /// </summary>
    private void CheckNames(HashSet<string> browserCalls)
    {
        // Functions looked up by name: by browsers, services and the Admin Console
        var byName = new HashSet<string>(browserCalls, StringComparer.Ordinal);
        foreach (var cf in _compiledFiles.Values)
            foreach (var fn in cf.Analysis.Functions)
                if (fn.Service is not null || fn.Admin is not null || fn.Auth is not null || fn.RateLimit is not null || fn.Permissions.Count > 0)
                    byName.Add(fn.Name);
        // One page, layout and 404 page for a place: which of two files counts would be a matter of their order
        var places = new Dictionary<string, string>(StringComparer.Ordinal);
        var addresses = new Dictionary<string, (string File, int Line)>(StringComparer.Ordinal);
        foreach (var cf in _compiledFiles.Values)
        {
            foreach (var c in cf.Analysis.Components)
            {
                if (c.Route is null) continue;
                if (!addresses.TryAdd(PartNameRe.Replace(c.Route.Path, "$1"), (cf.File, c.Line)))
                {
                    var other = addresses[PartNameRe.Replace(c.Route.Path, "$1")];
                    throw new LynErrors.CompileError($"{DisplayPath(cf.File)} and {DisplayPath(other.File)}:{other.Line} both have a page at {c.Route.Path}: give one of them another address", cf.File, c.Line, 1);
                }
            }
            if (Config.PagesDir() is not { } pagesDir || !LynConfig.Within(cf.File, pagesDir) || cf.Analysis.Components.Count == 0) continue;
            string stem = SourceFile.Name(cf.File), kind = IsLayout(stem) ? "layout" : IsNotFound(stem) ? "not_found" : "";
            if (kind.Length == 0 && cf.Analysis.Components[^1].Route is not null) continue; // its address is its own
            // (the names of an address's parts don't matter: [id] and [slug] take the same addresses)
            string place = kind.Length > 0 ? Path.Combine(Path.GetDirectoryName(cf.File)!, kind) : PartNameRe.Replace(FilePathToRoute(pagesDir, cf.File), "$1");
            if (!places.TryAdd(place, cf.File))
                throw new LynErrors.CompileError($"{DisplayPath(cf.File)} and {DisplayPath(places[place])} are both the {(kind == "layout" ? "layout of this folder" : kind.Length > 0 ? "404 page of this folder" : "page of the same address")}: keep one of them", cf.File, 1, 1);
        }
        var seen = new Dictionary<string, (string File, int Line)>(StringComparer.Ordinal);
        void Add(string what, string kind, string hint, string file, int line)
        {
            if (seen.TryGetValue(what, out var first))
                throw new LynErrors.CompileError(
                    $"{what} is also defined at {DisplayPath(first.File)}:{first.Line}. A {kind} is known by its name in the whole app, so one would replace the other (and its guards). Give one of them another name{hint}",
                    file, line, 1);
            seen[what] = (file, line);
        }
        foreach (var cf in _compiledFiles.Values)
        {
            foreach (var c in cf.Analysis.Components) Add($"<{c.Name}>", "component", "", cf.File, c.Line);
            foreach (var fn in cf.Analysis.Functions)
                if (fn.Route is null && !fn.IsPrivate && byName.Contains(fn.Name)) Add($"{fn.Name}()", "server function", ", or make it private", cf.File, fn.Line);
        }
    }

    private static MethodInfo? FindMethod(Type type, string name, int paramCount) =>
        type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly)
            .FirstOrDefault(m => m.Name == name && m.GetParameters().Length == paramCount)
        ?? type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly)
            .FirstOrDefault(m => m.Name == name);

    /// <summary>
    /// Every mistake the compilers find in the project as it is on disk (and lyn.json's values that can't be used). The
    /// running build stays as it is: new classes would start anew what the app keeps in memory.
    /// </summary>
    public CheckResult CheckAll()
    {
        var diagnostics = new List<Dictionary<string, object?>>();
        if (Config.WrongTypesNotice() is { } wrong) diagnostics.Add(Diagnostic("lyn.json", 1, 1, wrong));
        var paths = DiscoverFiles();
        diagnostics.AddRange(WholeBuildProblems(null));
        return new CheckResult(paths.Count, diagnostics, diagnostics.Count == 0) { Paths = paths.Select(DisplayPath).ToList() };
    }

    private static Dictionary<string, object?> Diagnostic(string file, int line, int col, string message) =>
        new(StringComparer.Ordinal) { ["file"] = file, ["line"] = line, ["col"] = col, ["message"] = message };

    private Dictionary<string, object?> Diagnostic(LynErrors.CompileError ce) => Diagnostic(DisplayPath(ce.File), ce.Line, ce.Column, ce.Message);

    /// <summary>The mistakes a build of this project stops at, with <paramref name="planned"/> in place of that file.</summary>
    private List<Dictionary<string, object?>> WholeBuildProblems((string Path, string Source)? planned)
    {
        using var other = new LynProject(Config) { _planned = planned, _checkOnly = true, Unsaved = Unsaved };
        try { other.Rebuild(); }
        catch (LynErrors.CompileError ce) { return ce.All.Select(Diagnostic).ToList(); }
        return new();
    }

    /// <summary>
    /// Why the project wouldn't build with <paramref name="source"/> as its file <paramref name="file"/>, in one line;
    /// null when it would, or when no source folder holds that file. A project that doesn't build as it is hears only of
    /// mistakes in this file. Nothing is written, and the running build stays as it is.
    /// </summary>
    public string? ProblemWith(string file, string source)
    {
        string at = Path.GetFullPath(file);
        if (!Config.SourceDirs().Any(d => LynConfig.Within(at, d))) return null;
        var problems = WholeBuildProblems((at, source));
        string name = DisplayPath(at);
        var found = problems.Find(d => name.Equals(d["file"])) ?? problems.FirstOrDefault();
        if (found is null || (!name.Equals(found["file"]) && WholeBuildProblems(null).Count > 0)) return null;
        return $"{found["file"]}:{found["line"]}: {found["message"]!.ToString()!.ReplaceLineEndings(" ")}";
    }

    /// <summary>
    /// How deep components may nest in one render (a component rendering itself for each level of a tree counts one
    /// level each). Deeper fails that request with a 500, instead of overflowing the stack, which ends the process.
    /// </summary>
    public const int MaxComponentDepth = 256;

    [ThreadStatic] private static int _renderDepth;

    /// <summary>Draws a component that is written into the markup of another one: with its guards, by the compiled call.</summary>
    public static LynNode Guarded(string name, Func<LynNode> render) => RenderActiveComponent(name, null, render);

    public static LynNode RenderActiveComponent(string name, Dictionary<string, object?>? props, Func<LynNode>? render = null)
    {
        if (_renderDepth >= MaxComponentDepth)
            throw new LynErrors.HttpError($"Components nested deeper than {MaxComponentDepth} levels (at <{name}>)", 500);
        // Also stops short of the end of a small stack (a thread started with less than the default)
        RuntimeHelpers.EnsureSufficientExecutionStack();
        _renderDepth++;
        try { return RenderComponentAtDepth(name, props, render); }
        finally { _renderDepth--; }
    }

    private static LynNode RenderComponentAtDepth(string name, Dictionary<string, object?>? props, Func<LynNode>? render)
    {
        var proj = ActiveLocal.Value ?? throw new InvalidOperationException($"No active LynProject while rendering <{name}>");
        if (!proj._components.TryGetValue(name, out var entry))
            throw new LynErrors.HttpError($"Unknown component <{name}>", 500);

        // A page was checked before it got here. This is for components inside it, layouts and fragments.
        if (entry.Auth is not null && proj.ServerRegistry.AuthStatus(entry.Auth, ComponentContext.Current?.User ?? Auth.LynAuth.User()) != 0)
            return new LynNode("");

        if (entry.Permissions.Count > 0)
        {
            foreach (var p in entry.Permissions)
            {
                if (p.Enforce && !Permissions.Allowed(p.Key))
                {
                    if (!string.IsNullOrEmpty(p.Fallback) && proj._components.ContainsKey(p.Fallback) && p.Fallback != name)
                        return RenderActiveComponent(p.Fallback, props);
                    return new LynNode(p.Fallback);
                }
            }
        }

        // The component's own exception comes through as it is, with its stack trace (the .lynfs frames the error page
        // and the log map). Caught and rethrown at each level instead, it would lose them, and each rethrow would
        // start on top of the stack of the one before: deep trees overflowed the stack while unwinding.
        if (render is not null) return render();
        return proj.ServerRegistry.InvokeComponent(entry, props ?? new Dictionary<string, object?>(StringComparer.Ordinal));
    }

    public FragmentResult RenderFragment(string componentName, Dictionary<string, object?>? props = null, ComponentContext? ctx = null)
    {
        var activeCtx = ctx ?? new ComponentContext(new ContextStore(), LiveHub, null);
        var prevProj = ActiveLocal.Value;
        ActiveLocal.Value = this;
        try
        {
            string html = ComponentContext.WithContext(activeCtx, () =>
                RenderActiveComponent(componentName, props).Html);
            return new FragmentResult(html, activeCtx);
        }
        finally
        {
            ActiveLocal.Value = prevProj;
        }
    }

    public RenderResult RenderPage(
        PageRoute route,
        Dictionary<string, string> routeParams,
        string path,
        Dictionary<string, string> query,
        object? user,
        Http.LynRequest? request = null)
    {
        var ctx = new ComponentContext(new ContextStore(), LiveHub, user) { Request = request };
        var props = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var kv in query) props[kv.Key] = kv.Value;
        foreach (var kv in routeParams) props[kv.Key] = kv.Value;

        var prevProj = ActiveLocal.Value;
        ActiveLocal.Value = this;
        try
        {
            return Page.WithPage(path, query, pageState =>
            {
                string bodyHtml = ComponentContext.WithContext(ctx, () =>
                {
                    string inner = RenderActiveComponent(route.Comp, props).Html;
                    if (pageState.IsNotFound && NotFoundRoute is not null && !ReferenceEquals(route, NotFoundRoute))
                    {
                        inner = RenderActiveComponent(NotFoundRoute.Comp, new Dictionary<string, object?>(StringComparer.Ordinal)).Html;
                    }
                    if (route.Layouts.Count == 0) return inner;
                    // The page is drawn before the layouts around it: the innermost title counts
                    pageState.TitleKept = pageState.Title is not null;

                    string current = $"<lyn-slot data-pe-slot=\"{EscHtml(route.Layouts[^1])}\">{inner}</lyn-slot>";
                    for (int i = route.Layouts.Count - 1; i >= 0; i--)
                    {
                        string layName = route.Layouts[i];
                        var layProps = new Dictionary<string, object?>(StringComparer.Ordinal)
                        {
                            ["children"] = new LynNode(current)
                        };
                        string wrapped = RenderActiveComponent(layName, layProps).Html;
                        pageState.TitleKept = pageState.Title is not null;
                        current = i > 0
                            ? $"<lyn-slot data-pe-slot=\"{EscHtml(route.Layouts[i - 1])}\">{wrapped}</lyn-slot>"
                            : wrapped;
                    }
                    return current;
                });

                if (pageState.RedirectUrl is not null)
                {
                    return new RenderResult("", pageState.RedirectStatus, pageState.Headers, pageState.RedirectUrl, pageState.RedirectStatus, ctx, pageState.RedirectExternal);
                }

                string title = pageState.Title ?? Config.Title;
                string scripts = RuntimeScriptsForCtx(ctx, Config.Navigation == "spa", route.Layouts);
                // Only a page whose browser code asks what the visitor may do carries the list: making it takes the database
                string permsMeta = ctx.AsksPermissions ? BuildPermissionsMeta(user) : "";
                string metaBlock = BuildMetaHead(title, route.Layouts, pageState.HeadTags, permsMeta, request is { HotReload: true });

                string fullHtml;
                if (bodyHtml.Contains("<html", StringComparison.OrdinalIgnoreCase))
                {
                    fullHtml = InjectIntoDocument(bodyHtml, metaBlock, scripts);
                }
                else
                {
                    fullHtml = $"<!doctype html>\n<html lang=\"en\">\n<head>\n<meta charset=\"utf-8\" />\n<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\" />\n{metaBlock}</head>\n<body>\n<lyn-slot data-pe-slot=\"\">{bodyHtml}</lyn-slot>\n{scripts}</body>\n</html>\n";
                }

                return new RenderResult(fullHtml, pageState.Status, pageState.Headers, null, 302, ctx);
            });
        }
        finally
        {
            ActiveLocal.Value = prevProj;
        }
    }

    public string RuntimeScriptsForCtx(ComponentContext ctx, bool spa, List<string>? layouts)
    {
        var compJs = new StringBuilder();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>(ctx.UsedComponents);
        while (queue.Count > 0)
        {
            string name = queue.Dequeue();
            if (!seen.Add(name)) continue;
            if (_components.TryGetValue(name, out var entry) && !string.IsNullOrEmpty(entry.Js))
            {
                compJs.Append(entry.Js);
                if (entry.Meta is not null)
                {
                    foreach (var m in entry.Meta.Modules) ctx.Modules.Add(m);
                    ctx.AsksPermissions |= entry.Meta.AsksPermissions;
                }
            }
        }

        // Also include any child components referenced inside browser blocks (`__pe.comp("Child", ...)`)
        string code = compJs.ToString();
        if (code.Contains("__pe.comp(", StringComparison.Ordinal)) foreach (var entry in _components.Values)
        {
            if (seen.Contains(entry.Name) || string.IsNullOrEmpty(entry.Js)) continue;
            if (code.Contains($"__pe.comp({LynJson.Quote(entry.Name)}", StringComparison.Ordinal))
            {
                seen.Add(entry.Name);
                compJs.Append(entry.Js);
                code = compJs.ToString();
                if (entry.Meta is not null)
                {
                    foreach (var m in entry.Meta.Modules) ctx.Modules.Add(m);
                    ctx.AsksPermissions |= entry.Meta.AsksPermissions;
                }
            }
        }

        // The developer at this computer gets the same code with source maps, which show the .lynfs files; nobody else does
        List<string>? debug = null;
        if (Config.Dev && !LynConfig.IsProductionEnv() && ctx.Request is not null && Http.LocalVisitor.IsLocal(ctx.Request))
            debug = seen.Select(n => _components.GetValueOrDefault(n)).Where(c => !string.IsNullOrEmpty(c?.Js)).Select(c => c!.Debug ?? c.Js).ToList();

        var ctxSnap = ctx.ContextStore.ClientSnapshot(ctx.User);
        string stateHtml = ctx.RenderStateScripts();
        if (ctxSnap.Count > 0)
        {
            ctx.Modules.Add("context");
            stateHtml = $"<script type=\"application/json\" data-pe-context>{BrowserRuntime.EscapeInlineJson(LynJson.Stringify(ctxSnap))}</script>\n" + stateHtml;
        }

        return BrowserRuntime.RuntimeTags(
            ctx.Modules, compJs.ToString(),
            Config.AssetBase, Config.Dev, spa, ctx.Islands.Count > 0, stateHtml, debug);
    }

    private string BuildPermissionsMeta(object? user)
    {
        if (!Permissions.IsActive()) return "";
        var effective = Permissions.EffectivePermissions(user);
        return $"<meta name=\"lyn-permissions\" content='{EscHtml(LynJson.Stringify(effective))}' />\n";
    }

    private string BuildMetaHead(string title, List<string> layouts, List<string> headTags, string permsMeta, bool hotReload)
    {
        var sb = new StringBuilder();
        sb.Append($"<title>{EscHtml(title)}</title>\n");
        sb.Append($"<meta name=\"lyn-navigation\" content=\"{EscHtml(Config.Navigation)}\" />\n");
        sb.Append($"<meta name=\"lyn-version\" content=\"{EscHtml(VersionHash)}\" />\n");
        sb.Append($"<meta name=\"lyn-rpc\" content=\"{EscHtml(Config.RpcPath)}\" />\n");
        // hmr.js asks there what changed. Only where it is answered: to the developer at this computer
        if (hotReload) sb.Append("<meta name=\"lyn-hmr\" content=\"/_lyn/hmr\" />\n");
        if (layouts.Count > 0)
        {
            sb.Append($"<meta name=\"lyn-layouts\" content=\"{EscHtml(string.Join(",", layouts))}\" />\n");
            sb.Append("<style>lyn-slot{display:contents}</style>\n");
        }
        sb.Append(permsMeta);
        foreach (string tag in headTags) sb.Append(tag).Append('\n');
        return sb.ToString();
    }

    private static string InjectIntoDocument(string html, string metaBlock, string scripts)
    {
        string result = html;
        if (!result.TrimStart().StartsWith("<!doctype", StringComparison.OrdinalIgnoreCase))
            result = "<!doctype html>\n" + result;
        int headClose = result.IndexOf("</head>", StringComparison.OrdinalIgnoreCase);
        if (headClose >= 0)
        {
            // Remove existing <title> if layout emitted one and we have a dynamic title
            result = result.Insert(headClose, "\n" + metaBlock);
        }
        int bodyClose = result.LastIndexOf("</body>", StringComparison.OrdinalIgnoreCase);
        if (bodyClose >= 0)
        {
            result = result.Insert(bodyClose, "\n" + scripts);
        }
        else
        {
            result += "\n" + scripts;
        }
        return result;
    }

    public RouteMatch<PageRoute>? MatchPage(string path)
    {
        string clean = NormalizePath(path);
        foreach (var r in _pageRoutes)
        {
            var m = r.Regex.Match(clean);
            if (!m.Success) continue;
            var p = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string name in r.ParamNames)
                p[name] = Uri.UnescapeDataString(m.Groups[name].Value);
            return new RouteMatch<PageRoute>(r, p);
        }
        return null;
    }

    /// <summary>The methods [Route] endpoints take at this path (empty: no endpoint has it).</summary>
    public SortedSet<string> EndpointMethodsAt(string path)
    {
        string clean = NormalizePath(path);
        var methods = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var ep in _endpoints)
            if (ep.Regex.IsMatch(clean)) methods.UnionWith(ep.Methods);
        return methods;
    }

    public RouteMatch<EndpointRoute>? MatchEndpoint(string method, string path)
    {
        string clean = NormalizePath(path);
        string upper = method.ToUpperInvariant();
        foreach (var ep in _endpoints)
        {
            if (!ep.Methods.Contains(upper) && !ep.Methods.Contains("*")) continue;
            var m = ep.Regex.Match(clean);
            if (!m.Success) continue;
            var p = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string name in ep.ParamNames)
                p[name] = Uri.UnescapeDataString(m.Groups[name].Value);
            return new RouteMatch<EndpointRoute>(ep, p);
        }
        return null;
    }

    private static bool IsLayout(string stem) => stem.Equals("layout", StringComparison.OrdinalIgnoreCase);

    private static bool IsNotFound(string stem) => stem.Equals("not_found", StringComparison.OrdinalIgnoreCase) || stem.Equals("NotFound", StringComparison.Ordinal);

    /// <summary>The layout of each folder under ui/pages/: the last component of its layout.lynfs, as in F# what a function uses stands above it.</summary>
    private static Dictionary<string, string> LayoutsByDir(IEnumerable<(string Path, Analyzer.Analysis Analysis)> files)
    {
        var layoutsByDir = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (path, analysis) in files)
        {
            if (IsLayout(SourceFile.Name(path)) && analysis.Components.Count > 0)
                layoutsByDir[Path.GetFullPath(Path.GetDirectoryName(path)!)] = analysis.Components[^1].Name;
        }
        return layoutsByDir;
    }

    /// <summary>
    /// The pages a file declares: each [Route] component, and under ui/pages/ the file's last component (its route
    /// from the file's path; not_found.lynfs is the page for paths nothing else serves).
    /// </summary>
    private IEnumerable<(string Pattern, string Comp, bool Explicit, bool NotFound)> PagesOf(string path, Analyzer.Analysis analysis)
    {
        foreach (var cd in analysis.Components)
            if (cd.Route is not null) yield return (cd.Route.Path, cd.Name, true, false);

        // File-based page routing under `ui/pages/`
        if (Config.PagesDir() is not { } pagesDir) yield break;
        if (!path.StartsWith(pagesDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || analysis.Components.Count == 0)
            yield break;
        var mainComp = analysis.Components[^1];
        string stem = SourceFile.Name(path);
        if (IsNotFound(stem))
            yield return ("/*path", mainComp.Name, false, true);
        else if (!IsLayout(stem) && mainComp.Route is null)
            yield return (FilePathToRoute(pagesDir, path), mainComp.Name, false, false);
    }

    private List<string> LayoutsForFile(string filePath, Dictionary<string, string> layoutsByDir)
    {
        var outList = new List<string>();
        if (Config.PagesDir() is not { } pagesRoot) return outList;
        string? dir = Path.GetFullPath(Path.GetDirectoryName(filePath)!);
        var chain = new List<string>();
        while (!string.IsNullOrEmpty(dir))
        {
            if (layoutsByDir.TryGetValue(dir, out string? lay)) chain.Add(lay);
            if (dir.Equals(pagesRoot, StringComparison.OrdinalIgnoreCase)) break;
            if (!dir.StartsWith(pagesRoot, StringComparison.OrdinalIgnoreCase)) break;
            dir = Directory.GetParent(dir)?.FullName;
        }
        chain.Reverse();
        outList.AddRange(chain);
        return outList;
    }

    private static string FilePathToRoute(string pagesDir, string filePath)
    {
        string rel = Path.GetRelativePath(pagesDir, filePath).Replace('\\', '/');
        rel = SourceFile.Without(rel);
        var segs = rel.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var parts = new List<string>();
        for (int i = 0; i < segs.Length; i++)
        {
            string s = segs[i];
            if (i == segs.Length - 1 && s.Equals("index", StringComparison.OrdinalIgnoreCase)) continue;
            if (s.StartsWith("[...", StringComparison.Ordinal) && s.EndsWith(']'))
                parts.Add("*" + s[4..^1]);
            else if (s.StartsWith('[') && s.EndsWith(']'))
                parts.Add(":" + s[1..^1]);
            else
                parts.Add(s.ToLowerInvariant());
        }
        return "/" + string.Join("/", parts);
    }

    private static CompiledPattern CompilePattern(string pattern)
    {
        string clean = NormalizePath(pattern.Trim());
        if (clean == "/") return new CompiledPattern(new Regex(@"^/\z", RegexOptions.Compiled), new List<string>());
        var names = new List<string>();
        var sb = new StringBuilder("^");
        foreach (string seg in clean.Trim('/').Split('/'))
        {
            sb.Append('/');
            if (seg.StartsWith('*'))
            {
                string name = seg[1..];
                names.Add(name);
                sb.Append($"(?<{name}>.*)");
            }
            else if (seg.StartsWith(':'))
            {
                string name = seg[1..];
                names.Add(name);
                sb.Append($"(?<{name}>[^/]+)");
            }
            else if (seg.StartsWith('{') && seg.EndsWith('}'))
            {
                string name = seg[1..^1];
                names.Add(name);
                sb.Append($"(?<{name}>[^/]+)");
            }
            else
            {
                sb.Append(Regex.Escape(seg));
            }
        }
        // Not "$", which also matches before a last line break: "/admin%0A" would reach the "/admin" page past anything that
        // compares the path (a proxy rule, a middleware)
        sb.Append(@"\z");
        return new CompiledPattern(new Regex(sb.ToString(), RegexOptions.Compiled), names);
    }

    private static int ComparePageRoutes(PageRoute a, PageRoute b)
    {
        int exp = b.Explicit.CompareTo(a.Explicit);
        if (exp != 0) return exp;
        bool aWild = a.Pattern.Contains('*');
        bool bWild = b.Pattern.Contains('*');
        if (aWild != bWild) return aWild ? 1 : -1;
        int paramCmp = a.ParamNames.Count.CompareTo(b.ParamNames.Count);
        if (paramCmp != 0) return paramCmp;
        return string.Compare(a.Pattern, b.Pattern, StringComparison.Ordinal);
    }

    private static string NormalizePath(string path)
    {
        if (string.IsNullOrEmpty(path)) return "/";
        string p = path; // not trimmed: "/admin " and "/admin\n" aren't "/admin"
        if (!p.StartsWith('/')) p = "/" + p;
        if (p.Length > 1 && p.EndsWith('/')) p = p.TrimEnd('/');
        return p;
    }

    public string DisplayPath(string absPath)
    {
        try
        {
            string full = Path.GetFullPath(absPath);
            if (full.StartsWith(Config.Root, StringComparison.OrdinalIgnoreCase))
                return Path.GetRelativePath(Config.Root, full).Replace('\\', '/');
            return absPath;
        }
        catch { return absPath; }
    }

    public static string EscHtml(string? s) =>
        (s ?? "").Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;").Replace("'", "&#39;");
}
