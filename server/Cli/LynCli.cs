using System.Globalization;
using System.Text;
using LynServer.Compiler;
using LynServer.Env;
using LynServer.Http;
using LynServer.Json;
using LynServer.Queue;
using LynServer.Schedule;
using LynServer.Service;
using LynServer.Ui;
using Re = System.Text.RegularExpressions.Regex;

namespace LynServer.Cli;

/// <summary>
/// Full-stack Lyn F# CLI (`lynfs`): new, serve, check, list, compile, cache, clear, make,
/// queue:*, schedule:*, split:plan, ui:*, lsp, version, help.
/// </summary>
public static class LynCli
{
    public static int Run(string[] args, TextWriter? output = null, TextWriter? error = null)
    {
        var stdout = output ?? Console.Out;
        var stderr = error ?? Console.Error;

        if (args.Length == 0) { PrintHelp(stdout); return 0; }
        string cmd = args[0];
        string[] rest = args.Length > 1 ? args[1..] : Array.Empty<string>();

        try
        {
            return cmd switch
            {
                "help" or "-h" or "--help" => ReturnZero(() => PrintHelp(stdout)),
                "version" or "-v" or "--version" => ReturnZero(() => stdout.WriteLine($"lyn-fsharp {LynConfig.Version} (.NET {Environment.Version})")),
                "new" => CmdNew(rest, stdout, stderr),
                "serve" or "dev" => CmdServe(rest, stdout, stderr),
                "check" => CmdCheck(rest, stdout, stderr),
                "list" or "routes" => CmdList(rest, stdout, stderr),
                "compile" => CmdCompile(rest, stdout, stderr),
                "clear" => CmdClear(rest, stdout, stderr),
                "make" or "make:component" or "make:page" => CmdMake(cmd, rest, stdout, stderr),
                "make:migration" => CmdMakeMigration(rest, stdout, stderr),
                "make:model" => CmdMakeModel(rest, stdout, stderr),
                "make:job" => CmdMakeJob(rest, stdout, stderr),
                "make:crud" => CmdMakeCrud(rest, stdout, stderr),
                "migrate" => CmdMigrate("up", rest, stdout, stderr),
                "migrate:rollback" => CmdMigrate("down", rest, stdout, stderr),
                "migrate:status" => CmdMigrate("status", rest, stdout, stderr),
                "queue:work" => CmdQueueWork(rest, stdout, stderr),
                "queue:status" => CmdQueueStatus(rest, stdout, stderr),
                "queue:failed" => CmdQueueFailed(rest, stdout, stderr),
                "queue:retry" => CmdQueueRetry(rest, stdout, stderr),
                "schedule:list" => CmdScheduleList(rest, stdout, stderr),
                "schedule:run" => CmdScheduleRun(rest, stdout, stderr),
                "schedule:work" => CmdScheduleWork(rest, stdout, stderr),
                "split:plan" => CmdSplitPlan(rest, stdout),
                "ui:list" => CmdUiList(stdout),
                "ui:add" => CmdUiAdd(rest, stdout, stderr),
                "ui:export" => CmdUiExport(rest, stdout, stderr),
                "ui:install" => CmdUiInstall(rest, stdout, stderr),
                _ => UnknownCommand(cmd, stderr)
            };
        }
        catch (Exception ex)
        {
            stderr.WriteLine("Error: " + Said(ex));
            return 1;
        }
    }

    /// <summary>An error for the terminal: one of the compiler's says where it is.</summary>
    private static string Said(Exception ex) => ex is LynErrors.CompileError ? ex.ToString() : ex.Message;

    private static int ReturnZero(Action a) { a(); return 0; }

    private static int UnknownCommand(string cmd, TextWriter stderr)
    {
        stderr.WriteLine("Unknown command: " + cmd);
        PrintHelp(stderr);
        return 1;
    }

    private static int CmdNew(string[] args, TextWriter stdout, TextWriter stderr)
    {
        const string usage = "Usage: lynfs new <dir> [--minimal|--api|--saas] [--ext=lynfs|lfs]";
        string? target = null, extension = null;
        string preset = "default";
        foreach (string a in args)
        {
            if (a.StartsWith("--", StringComparison.Ordinal) && AppScaffold.Presets.Contains(a[2..])) preset = a[2..];
            else if (a.StartsWith("--ext=", StringComparison.Ordinal))
            {
                extension = a[6..];
                if (!SourceFile.Extensions.Contains(extension)) { stderr.WriteLine($"Unknown extension '{LynResponse.LogSafe(extension, 40)}': Lyn F#'s source files end in {SourceFile.Known}"); return 1; }
            }
            else if (a.StartsWith('-')) { stderr.WriteLine($"Unknown option {a}. {usage}"); return 1; }
            else target ??= a;
        }
        if (string.IsNullOrWhiteSpace(target)) { stderr.WriteLine(usage); return 1; }

        string dir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(target));
        AppScaffold.Create(dir, preset, extension ?? SourceFile.Extensions[0]);
        stdout.WriteLine($"Created Lyn F# ({preset}) app in {dir}");
        if (preset is "saas" or "api") stdout.WriteLine($"Then: lynfs migrate {target}   (creates the {(preset == "saas" ? "projects" : "items")} table)");
        stdout.WriteLine($"Run: lynfs dev {target}   (then open http://127.0.0.1:{LynConfig.DefaultPort}/)");
        return 0;
    }

    private static int CmdServe(string[] args, TextWriter stdout, TextWriter stderr)
    {
        string dir = ".";
        string host = "127.0.0.1";
        int? portFlag = null;
        bool forceProd = false;
        bool serviceOnly = false;
        bool enableAdmin = false;
        bool? worker = null;
        string? splitSpec = null;
        int replicas = 1;
        int? splitPort = null;

        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (a == "--dir" && i + 1 < args.Length) dir = args[++i];
            else if (a.StartsWith("--dir=", StringComparison.Ordinal)) dir = a[6..];
            else if (a == "--port" && i + 1 < args.Length) portFlag = PortNumber(args[++i], "--port");
            else if (a.StartsWith("--port=", StringComparison.Ordinal)) portFlag = PortNumber(a[7..], "--port");
            else if (a == "--host" && i + 1 < args.Length) host = args[++i];
            else if (a.StartsWith("--host=", StringComparison.Ordinal)) host = a[7..];
            else if (a == "--prod") forceProd = true;
            else if (a == "--admin") enableAdmin = true;
            else if (a == "--service") serviceOnly = true;
            else if (a == "--worker") worker = true;
            else if (a == "--no-worker") worker = false;
            else if (a == "--split") splitSpec = i + 1 < args.Length && !args[i + 1].StartsWith('-') && LooksLikeSplitSpec(args[i + 1]) ? args[++i] : "*";
            else if (a.StartsWith("--split=", StringComparison.Ordinal)) splitSpec = a[8..];
            else if (a.StartsWith("--replicas=", StringComparison.Ordinal)) replicas = Math.Clamp(int.Parse(a[11..], CultureInfo.InvariantCulture), 1, 8);
            else if (a.StartsWith("--split-port=", StringComparison.Ordinal)) splitPort = PortNumber(a[13..], "--split-port");
            else if (!a.StartsWith('-')) dir = a;
            else { stderr.WriteLine($"Unknown option {a}: lynfs help lists them"); return 1; }
        }

        if (!Directory.Exists(dir)) { stderr.WriteLine($"No such folder: {dir}"); return 1; }
        if (forceProd) LynConfig.MarkProduction();
        var cfg = LynConfig.Load(dir);
        int port = portFlag ?? cfg.Port;
        if (forceProd)
        {
            cfg.Dev = false;
            cfg.Studio = false;
            if (!LynServer.Auth.LynAuth.HasSecret())
                stderr.WriteLine("WARNING: APP_KEY isn't set: signing or reading sessions will fail in production.");
        }
        if (serviceOnly) cfg.ServiceOnly = true;
        if (cfg.ServiceOnly && LynService.ServiceSecret() is null)
        {
            stderr.WriteLine("A service node (--service / \"service_only\": true) needs LYN_SERVICE_SECRET to verify callers.");
            return 1;
        }

        var app = new LynApp(cfg);
        // --split=billing=http://...: a service that runs elsewhere. --split=billing, or --split alone (every
        // [Service] the app has): started here as child `lynfs serve --service` processes, stopped with this one
        var children = new List<System.Diagnostics.Process>();
        if (!string.IsNullOrWhiteSpace(splitSpec))
        {
            var start = new List<string>();
            foreach (string entry in splitSpec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                int eq = entry.IndexOf('=');
                if (eq > 0) LynService.RegisterService(entry[..eq].Trim(), entry[(eq + 1)..].Trim());
                else if (entry == "*") start.AddRange(app.Project.ServerRegistry.All().Where(r => r.Service is not null).Select(r => r.Service!.Name));
                else start.Add(entry);
            }
            if (start.Count > 0)
            {
                try { children = StartServices(cfg.Root, start.Distinct(StringComparer.OrdinalIgnoreCase).ToList(), replicas, splitPort, forceProd, stdout); }
                catch (Exception ex)
                {
                    stderr.WriteLine("Could not start the split services: " + Said(ex));
                    return 1;
                }
            }
            else if (splitSpec == "*") stdout.WriteLine("  --split: the app has no functions with [<Service \"...\">]; running as one process.");
            stdout.WriteLine("  Split services: " + LynJson.Stringify(LynService.Services()));
        }
        using var stopChildren = new DisposeAction(() => { foreach (var c in children) LynServer.Util.ChildProcess.Kill(c); });

        bool startupRan;
        try
        {
            startupRan = app.RunStartup();
        }
        catch (Exception ex)
        {
            stderr.WriteLine("Startup failed: " + Said(ex));
            return 1;
        }
        // In development every app has a console; one that AppSetup configured keeps its guard and title
        if (enableAdmin && app.AdminPanel is null) app.Admin();
        if (OtherServer(host, port) is { } other) stderr.WriteLine(other);
        using var server = new DevServer(app, host, port);
        try { server.Start(); }
        catch (System.Net.Sockets.SocketException e)
        {
            stderr.WriteLine($"Can't listen on {host}:{port} ({e.Message}): another program may have it. Use --port={(port < 65535 ? port + 1 : LynConfig.DefaultPort)}, or \"port\" in lyn.json.");
            return 1;
        }
        stdout.WriteLine($"Lyn F# {LynConfig.Version} serving {cfg.Root} (.NET {Environment.Version})");
        stdout.WriteLine($"  App:           {server.BaseUrl}/");
        if (cfg.StudioEnabled())
            stdout.WriteLine($"  Studio:        {server.BaseUrl}/_lyn/studio{(cfg.StudioRemote ? "" : " (loopback clients only)")}");
        if (app.AdminPanel is not null)
            stdout.WriteLine($"  Lyn Admin UI:  {server.BaseUrl}{app.AdminPanel.Prefix}");
        stdout.WriteLine($"  Health:        {server.BaseUrl}/_lyn/health");
        if (startupRan) stdout.WriteLine("  Startup:       configure ran");

        // This process works the queue too (one job at a time), and runs scheduled tasks each minute: always while
        // developing (--no-worker leaves it), with --worker in production
        using var stopWorker = new CancellationTokenSource();
        Thread? workerThread = null;
        if (worker ?? (!forceProd && !cfg.ServiceOnly && !LynConfig.IsProductionEnv()))
        {
            workerThread = new Thread(() =>
            {
                string last = "";
                while (!stopWorker.IsCancellationRequested)
                {
                    try
                    {
                        LynQueue.Work(1000, 0, stopWhenEmpty: true, stopWorker.Token);
                        string minute = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
                        if (minute != last) { last = minute; LynSchedule.RunDue(); }
                    }
                    catch (Exception ex) { Console.Error.WriteLine("[lyn] worker: " + LynResponse.LogBlock(ex.Message)); }
                    stopWorker.Token.WaitHandle.WaitOne(500);
                }
            }) { IsBackground = true, Name = "lyn-worker" };
            workerThread.Start();
            if (worker == true) stdout.WriteLine("  Worker:        queue and schedule run in this process");
        }

        using var quit = new ManualResetEventSlim(false);
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; quit.Set(); };
        using var term = System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGTERM, c => { c.Cancel = true; quit.Set(); });
        quit.Wait();
        stopWorker.Cancel();
        workerThread?.Join(TimeSpan.FromSeconds(30));
        server.Stop();
        return 0;
    }

    /// <summary>
    /// macOS lets a server listen on 127.0.0.1 while another program has the port on all addresses, or on [::1]: a browser may
    /// then get that one's pages at localhost.
    /// </summary>
    internal static string? OtherServer(string host, int port)
    {
        if (port == 0 || host is not ("127.0.0.1" or "localhost" or "::1")) return null;
        foreach (var at in new[] { System.Net.IPAddress.Loopback, System.Net.IPAddress.IPv6Loopback })
        {
            try
            {
                using var probe = new System.Net.Sockets.Socket(at.AddressFamily, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp);
                if (probe.ConnectAsync(at, port).Wait(300)) return $"WARNING: another program answers at port {port} already, and http://localhost:{port} may lead to it. Use another --port.";
            }
            catch (Exception e) when (e is AggregateException or System.Net.Sockets.SocketException) { /* nobody there */ }
        }
        return null;
    }

    private static int PortNumber(string text, string flag) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int port) && port <= 65535 ? port
            : throw new ArgumentException($"{flag}: '{text}' is not a port (a number up to 65535)");

    private static bool LooksLikeSplitSpec(string a) => a.Contains('=') || !Directory.Exists(a);

    private sealed class DisposeAction(Action action) : IDisposable
    {
        public void Dispose() => action();
    }

    /// <summary>
    /// The command that runs this CLI again: the lynfs executable, or `dotnet lynfs.dll`. LYN_CLI (a path to
    /// lynfs or lynfs.dll) overrides it.
    /// </summary>
    internal static System.Diagnostics.ProcessStartInfo SelfCommand()
    {
        string? over = Environment.GetEnvironmentVariable("LYN_CLI");
        string? entry = over ?? System.Reflection.Assembly.GetEntryAssembly()?.Location;
        string? host = Environment.ProcessPath;
        if (!string.IsNullOrEmpty(entry) && entry.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            var dotnet = new System.Diagnostics.ProcessStartInfo(host is not null && Path.GetFileNameWithoutExtension(host).Equals("dotnet", StringComparison.OrdinalIgnoreCase) ? host : "dotnet");
            dotnet.ArgumentList.Add(entry);
            return dotnet;
        }
        return new System.Diagnostics.ProcessStartInfo(over ?? host ?? "lynfs");
    }

    /// <summary>
    /// Starts `lynfs serve --service` for each service (replicas each), on ports from <paramref name="basePort"/> up
    /// or free ones, signs with LYN_SERVICE_SECRET (made up when unset) and registers them with LynService once they
    /// answer. The processes are returned for the caller to stop.
    /// </summary>
    internal static List<System.Diagnostics.Process> StartServices(string dir, IReadOnlyList<string> services, int replicas, int? basePort, bool prod, TextWriter stdout)
    {
        string secret = LynService.ServiceSecret() ?? Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        Environment.SetEnvironmentVariable("LYN_SERVICE_SECRET", secret);
        var started = new List<System.Diagnostics.Process>();
        int next = basePort ?? 0;
        try
        {
            foreach (string name in services)
            {
                var urls = new List<string>();
                for (int r = 0; r < Math.Max(1, replicas); r++)
                {
                    int port = basePort is null ? FreePort() : next++;
                    var psi = SelfCommand();
                    foreach (string a in new[] { "serve", dir, "--service", "--host", "127.0.0.1", "--port", port.ToString(CultureInfo.InvariantCulture) })
                        psi.ArgumentList.Add(a);
                    if (prod) psi.ArgumentList.Add("--prod");
                    psi.Environment["LYN_SERVICE"] = name;
                    psi.Environment["LYN_SERVICE_SECRET"] = secret;
                    psi.UseShellExecute = false;
                    psi.RedirectStandardOutput = true;
                    psi.RedirectStandardError = true;
                    var proc = LynServer.Util.ChildProcess.Start(psi);
                    started.Add(proc);
                    string prefix = $"[{name}] ";
                    proc.OutputDataReceived += (_, e) => { if (e.Data is not null) Console.Out.WriteLine(prefix + e.Data); };
                    proc.ErrorDataReceived += (_, e) => { if (e.Data is not null) Console.Error.WriteLine(prefix + e.Data); };
                    proc.BeginOutputReadLine();
                    proc.BeginErrorReadLine();
                    string url = $"http://127.0.0.1:{port}";
                    WaitUntilUp(url, proc, TimeSpan.FromSeconds(120));
                    urls.Add(url);
                }
                LynService.RegisterService(name, string.Join(",", urls), secret);
                stdout.WriteLine($"  Service {name,-10} -> {string.Join(", ", urls)}");
            }
        }
        catch
        {
            foreach (var p in started) LynServer.Util.ChildProcess.Kill(p);
            throw;
        }
        return started;
    }

    private static int FreePort()
    {
        var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        l.Start();
        int port = ((System.Net.IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private static void WaitUntilUp(string baseUrl, System.Diagnostics.Process proc, TimeSpan limit)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        var until = DateTime.UtcNow + limit;
        while (DateTime.UtcNow < until)
        {
            if (proc.HasExited) throw new InvalidOperationException($"the service process at {baseUrl} exited ({proc.ExitCode})");
            try
            {
                using var res = http.GetAsync(baseUrl + "/_lyn/health").GetAwaiter().GetResult();
                if ((int)res.StatusCode < 500) return;
            }
            catch (HttpRequestException) { }
            catch (TaskCanceledException) { }
            Thread.Sleep(250);
        }
        throw new TimeoutException($"the service at {baseUrl} did not answer within {limit.TotalSeconds:0}s");
    }

    private static int CmdCheck(string[] args, TextWriter stdout, TextWriter stderr)
    {
        string dir = ".";
        string format = "text";
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (a == "--format" && i + 1 < args.Length) format = args[++i];
            else if (a.StartsWith("--format=", StringComparison.Ordinal)) format = a[9..];
            else if (!a.StartsWith('-')) dir = a;
        }

        if (!Directory.Exists(dir)) { stderr.WriteLine($"No such folder: {dir}"); return 1; }
        using var proj = new LynProject(LynConfig.Load(dir));
        var res = proj.CheckAll();

        if (format == "json")
        {
            stdout.WriteLine(LynJson.Stringify(new Dictionary<string, object?> { ["ok"] = res.Ok, ["files"] = res.Files, ["diagnostics"] = res.Diagnostics }));
        }
        else if (format == "github")
        {
            foreach (var d in res.Diagnostics)
                stdout.WriteLine($"::error file={d["file"]},line={d["line"]},col={d["col"]}::{OneLine(d["message"])}");
        }
        else
        {
            if (res.Ok)
            {
                proj.Load();
                stdout.WriteLine($"OK: {res.Files} source files compiled cleanly ({proj.Components.Count} components, {proj.PageRoutes.Count} pages, {proj.Endpoints.Count} endpoints)");
            }
            else
                foreach (var d in res.Diagnostics)
                    stderr.WriteLine($"{d["file"]}:{d["line"]}:{d["col"]}: {d["message"]}");
        }
        return res.Ok ? 0 : 1;
    }

    // (as GitHub's workflow commands want it)
    private static string OneLine(object? message) =>
        Convert.ToString(message)!.Replace("%", "%25").Replace("\r", "%0D").Replace("\n", "%0A");

    private static int CmdList(string[] args, TextWriter stdout, TextWriter stderr)
    {
        string dir = ".";
        bool json = false;
        foreach (string a in args)
        {
            if (a == "--json") json = true;
            else if (!a.StartsWith('-')) dir = a;
        }
        using var proj = LynProject.FromDir(dir);
        if (json)
        {
            stdout.WriteLine(LynJson.Stringify(new Dictionary<string, object?>
            {
                ["pages"] = proj.PageRoutes.Select(p => new Dictionary<string, object?> { ["pattern"] = p.Pattern, ["component"] = p.Comp, ["file"] = proj.DisplayPath(p.File) }).ToList(),
                ["endpoints"] = proj.Endpoints.Select(e => new Dictionary<string, object?> { ["methods"] = e.Methods, ["pattern"] = e.Pattern, ["fn"] = e.Name }).ToList(),
                ["rpcs"] = proj.ServerRegistry.All().Where(r => r.CalledFromBrowser).Select(r => r.Name).ToList(),
                ["services"] = proj.ServerRegistry.All().Where(r => !r.CalledFromBrowser && r.Service is not null).Select(r => r.Name).ToList(),
                ["components"] = proj.Components.Keys.ToList()
            }, pretty: true));
            return 0;
        }
        stdout.WriteLine($"Pages ({proj.PageRoutes.Count}):");
        foreach (var p in proj.PageRoutes) stdout.WriteLine($"  {p.Pattern,-24} -> <{p.Comp} />  ({proj.DisplayPath(p.File)})");
        stdout.WriteLine($"Endpoints ({proj.Endpoints.Count}):");
        foreach (var e in proj.Endpoints) stdout.WriteLine($"  {string.Join(",", e.Methods),-8} {e.Pattern,-22} -> {e.Name}()");
        // Only what browser code calls is an RPC; a [Service] function nothing in the browser calls is for the mesh
        var rpcs = proj.ServerRegistry.All().Where(r => r.CalledFromBrowser).ToList();
        stdout.WriteLine($"Server RPCs, called from the browser ({rpcs.Count}):");
        foreach (var r in rpcs) stdout.WriteLine($"  {r.Name}({string.Join(", ", r.Params.Select(p => p.Type + " " + p.Name))})");
        var mesh = proj.ServerRegistry.All().Where(r => !r.CalledFromBrowser && r.Service is not null).ToList();
        if (mesh.Count > 0)
        {
            stdout.WriteLine($"Service functions, signed mesh calls only ({mesh.Count}):");
            foreach (var r in mesh) stdout.WriteLine($"  [{r.Service!.Name}] {r.Name}({string.Join(", ", r.Params.Select(p => p.Type + " " + p.Name))})");
        }
        return 0;
    }

    private static int CmdCompile(string[] args, TextWriter stdout, TextWriter stderr)
    {
        string? file = null;
        bool showJs = false;
        foreach (string a in args)
        {
            if (a == "--js") showJs = true;
            else if (!a.StartsWith('-')) file = a;
        }
        if (string.IsNullOrEmpty(file) || !File.Exists(file))
        {
            stderr.WriteLine("Usage: lynfs compile <file.lynfs> [--js]");
            return 1;
        }
        string dir = Path.GetDirectoryName(Path.GetFullPath(file))!;
        for (string? d = dir; d is not null; d = Path.GetDirectoryName(d)) if (File.Exists(Path.Combine(d, "lyn.json"))) { dir = d; break; }
        stdout.WriteLine(Host.Compiler!.Show(LynConfig.Load(dir), Path.GetFullPath(file), showJs).TrimEnd());
        return 0;
    }

    private static int CmdClear(string[] args, TextWriter stdout, TextWriter stderr)
    {
        string dir = args.FirstOrDefault(a => !a.StartsWith('-')) ?? ".";
        var cfg = LynConfig.Load(dir);
        if ((cfg.Root + Path.DirectorySeparatorChar).StartsWith(cfg.CacheDir.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            stderr.WriteLine($"lyn.json's \"cache\" is {cfg.CacheDir}, which holds the app itself: nothing was deleted");
            return 1;
        }
        if (Directory.Exists(cfg.CacheDir)) Directory.Delete(cfg.CacheDir, true);
        stdout.WriteLine("Cleared cache: " + cfg.CacheDir);
        return 0;
    }

    /// <summary>The arguments that aren't flags; each command says in its usage line what they are.</summary>
    private static List<string> Positional(string[] args) => args.Where(a => !a.StartsWith("--", StringComparison.Ordinal)).ToList();

    private static LynConfig AppConfig(List<string> pos) => LynConfig.Load(pos.Count > 1 ? pos[1] : ".");

    private static int CmdMake(string cmd, string[] args, TextWriter stdout, TextWriter stderr)
    {
        bool isPage = cmd == "make:page";
        var pos = Positional(args);
        if (pos.Count == 0) { stderr.WriteLine(isPage ? "Usage: lynfs make:page <path> [dir] [--force]   (about, users/[id], blog/[...slug])" : $"Usage: lynfs {cmd} <Name> [dir] [--force]"); return 1; }
        var cfg = AppConfig(pos);
        bool force = args.Contains("--force");
        stdout.WriteLine("Created " + (isPage ? MakePage(cfg, pos[0], force) : MakeComponent(cfg, pos[0], force)));
        return 0;
    }

    private static string MakeComponent(LynConfig cfg, string asked, bool force)
    {
        if (!Re.IsMatch(asked, @"\A[A-Za-z][A-Za-z0-9_]*\z")) throw new ArgumentException($"make:component takes a name such as UserCard, not '{asked}'");
        string name = char.ToUpperInvariant(asked[0]) + asked[1..];
        return WriteNew(SourceFile.Target(Path.Combine(cfg.ComponentsDir(), name), cfg.Extension), $$"""
            let {{name}} (title: string) (children: LynNode) =
                <section>
                    <h2>{title}</h2>
                    {children}
                </section>

            """, force);
    }

    private static string MakePage(LynConfig cfg, string asked, bool force)
    {
        string pages = cfg.PagesDir() ?? throw new ArgumentException("lyn.json says \"pages\": false: write a component with [<Page \"/path\">] instead");
        string route = asked.Trim('/');
        route = SourceFile.Without(route);
        const string word = @"[A-Za-z0-9_-]+", param = @"\[(?:\.\.\.)?[A-Za-z_][A-Za-z0-9_]*\]";
        if (!Re.IsMatch(route, $@"\A(?:{word}|{param})(?:/(?:{word}|{param}))*\z")) throw new ArgumentException($"make:page takes a path such as about, users/[id] or blog/[...slug], not '{asked}'");
        var parameters = Re.Matches(route, @"\[(?:\.\.\.)?([A-Za-z_][A-Za-z0-9_]*)\]").Select(m => m.Groups[1].Value).ToList();
        string name = CrudScaffold.Pascal(Re.Replace(route, "[^A-Za-z0-9]+", "_"));
        if (char.IsAsciiDigit(name[0])) name = "P" + name;
        // Files are the URL's words: lower case, except in the brackets, where the parameter's name is
        string file = Re.Replace(route, @"(\[[^\]]*\])|[A-Z]+", m => m.Groups[1].Success ? m.Value : m.Value.ToLowerInvariant());
        return WriteNew(SourceFile.Target(Path.Combine(pages, file.Replace('/', Path.DirectorySeparatorChar)), cfg.Extension), $$"""
            let {{name}}Page {{(parameters.Count == 0 ? "()" : string.Join(" ", parameters.Select(p => $"({CrudScaffold.Word(p)}: string)")))}} =
                Page.title "{{name}}"

                <section>
                    <h1>{{name}}</h1>{{string.Concat(parameters.Select(p => $"\n        <p>{p}: {{{CrudScaffold.Word(p)}}}</p>"))}}
                </section>

            """, force);
    }

    // --- Generators: migrations, models, jobs, CRUD pages ---

    /// <summary>--fields=title:string,done:bool,note:text:nullable. A name or type that can't be used is an error here, before anything is written.</summary>
    private static List<CrudScaffold.Field> ParseFields(Dictionary<string, string> flags)
    {
        if (!flags.TryGetValue("fields", out string? spec) || string.IsNullOrWhiteSpace(spec)) return new();
        foreach (string part in spec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var bits = part.Split(':');
            if (!Re.IsMatch(bits[0], @"\A[A-Za-z_][A-Za-z0-9_]{0,62}\z") || CrudScaffold.ParseFields(bits[0]).Count == 0)
                throw new ArgumentException($"Invalid field name '{bits[0]}'");
            if (bits.Length > 1 && !Re.IsMatch(bits[1].Trim(), @"\A(?:string|text|int|integer|bigint|float|number|bool|boolean|email)\z", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                throw new ArgumentException($"Unknown field type '{bits[1]}' (string, text, int, bigint, float, bool, email)");
        }
        return CrudScaffold.ParseFields(spec);
    }

    private static string WriteNew(string path, string content, bool force)
    {
        if (File.Exists(path) && !force) throw new IOException($"{path} exists (pass --force to overwrite)");
        UiKit.Write(path, content.ReplaceLineEndings("\n"), force, null);
        return path;
    }

    private static string SnakeName(string name) =>
        Re.Replace(CrudScaffold.Snake(name.Trim()), "[^a-z0-9]+", "_").Trim('_') is { Length: > 0 } s && char.IsAsciiLetter(s[0]) ? s
            : throw new ArgumentException($"The name must start with a letter: '{name}'");

    private static int CmdMakeMigration(string[] args, TextWriter stdout, TextWriter stderr)
    {
        var pos = Positional(args);
        if (pos.Count == 0) { stderr.WriteLine("Usage: lynfs make:migration <name> [dir]   (create_notes writes a Schema.create, add_done_to_notes an ALTER TABLE)"); return 1; }
        string name = SnakeName(pos[0]);
        var create = Re.Match(name, @"\Acreate_([a-z0-9_]+?)(?:_table)?\z");
        var add = Re.Match(name, @"\Aadd_([a-z0-9_]+)_to_([a-z0-9_]+?)(?:_table)?\z");
        // add_index_to_notes isn't a column "index"
        if (Re.IsMatch(add.Groups[1].Value, @"(?:\A|_)(?:index|key|unique|constraint)\z")) add = System.Text.RegularExpressions.Match.Empty;
        string up = create.Success ? $"Schema.create \"{create.Groups[1].Value}\" (fun t -> t.Id().Timestamps())"
            : add.Success ? $"Schema.addColumn \"{add.Groups[2].Value}\" \"{add.Groups[1].Value}\" \"VARCHAR(255)\"" : "\n    // Db.run \"ALTER TABLE ...\" |> ignore\n    ()";
        string down = create.Success ? $"Schema.drop \"{create.Groups[1].Value}\""
            : add.Success ? $"Schema.dropColumn \"{add.Groups[2].Value}\" \"{add.Groups[1].Value}\"" : "()";
        stdout.WriteLine("Created " + CrudScaffold.MigrationFile(AppConfig(pos), name, up, down));
        return 0;
    }

    private static int CmdMakeModel(string[] args, TextWriter stdout, TextWriter stderr)
    {
        var (_, flags) = DirAndFlags(args);
        var pos = Positional(args);
        if (pos.Count == 0) { stderr.WriteLine("Usage: lynfs make:model <Name> [dir] [--fields=title:string,done:bool] [--migration] [--force]"); return 1; }
        string singular = CrudScaffold.Singular(SnakeName(pos[0])), table = CrudScaffold.Plural(singular), cls = CrudScaffold.Pascal(singular);
        var cfg = AppConfig(pos);
        var fields = ParseFields(flags);
        if (fields.Count == 0) fields = CrudScaffold.ParseFields("title:string");
        string module = CrudScaffold.Pascal(table);
        stdout.WriteLine("Created " + WriteNew(Path.Combine(cfg.NewCodeDir(), "Models", module + ".fs"), $$"""
            /// The {{table}} table: {{module}}.all (), .find id, .add {| ... |}, .save id {| ... |}, .remove id
            module {{module}}

            open Lyn

            type {{cls}} =
                { id: int64
                  {{string.Join("\n      ", fields.Select(f => $"{CrudScaffold.Word(f.Name)}: {CrudScaffold.TypeOf(f)}"))}} }

            let private columns = "id, {{string.Join(", ", fields.Select(f => f.Name))}}"

            let all () : {{cls}} list = Db.query $"SELECT {columns} FROM {{table}} ORDER BY id"

            let find (id: int64) : {{cls}} option = Db.first ($"SELECT {columns} FROM {{table}} WHERE id = ?", id)

            /// The new row's id: {{module}}.add {| {{string.Join("; ", fields.Take(2).Select(f => $"{CrudScaffold.Word(f.Name)} = ..."))}} |}
            let add (values: 'T) : int64 = Db.insertRow ("{{table}}", values)

            let save (id: int64) (values: 'T) : unit = Db.updateRow ("{{table}}", id, values) |> ignore

            let remove (id: int64) : unit = Db.deleteRow ("{{table}}", id) |> ignore

            """, flags.ContainsKey("force")));
        if (flags.ContainsKey("migration")) stdout.WriteLine("Created " + CrudScaffold.WriteMigration(cfg, $"create_{table}", table, fields));
        return 0;
    }

    private static int CmdMakeJob(string[] args, TextWriter stdout, TextWriter stderr)
    {
        var pos = Positional(args);
        if (pos.Count == 0) { stderr.WriteLine("Usage: lynfs make:job <Name> [dir] [--force]"); return 1; }
        string snake = SnakeName(pos[0]);
        if (snake.EndsWith("_job", StringComparison.Ordinal)) snake = snake[..^4];
        string cls = CrudScaffold.Pascal(snake) + "Job";
        var cfg = AppConfig(pos);
        stdout.WriteLine("Created " + WriteNew(Path.Combine(cfg.NewCodeDir(), "Jobs", cls + ".fs"), $$"""
            /// The job "{{snake}}": Queue.dispatch "{{snake}}" {| ... |} asks for it, and `lynfs queue:work` does it.
            module {{cls}}

            open Lyn

            let define () =
                Queue.define "{{snake}}" 3 (fun payload job ->
                    job.Progress(50, "Working")
                    // ... the work, with payload.text "..."
                    ())

            """, args.Contains("--force")));
        string startup = cfg.BootstrapFile() is { } b ? Path.GetRelativePath(cfg.Root, b) : Path.Combine(Path.GetRelativePath(cfg.Root, cfg.NewCodeDir()), "AppSetup.fs");
        stdout.WriteLine($"Next: add {cls}.define () to configure in {startup}");
        return 0;
    }

    /// <summary>
    /// A working page over a database table with its server functions, and the table's migration when it isn't there:
    /// what Studio's CRUD generator writes too.
    /// </summary>
    private static int CmdMakeCrud(string[] args, TextWriter stdout, TextWriter stderr)
    {
        var (_, flags) = DirAndFlags(args);
        var pos = Positional(args);
        if (pos.Count == 0) { stderr.WriteLine("Usage: lynfs make:crud <name> [dir] [--fields=title:string,done:bool,note:text:nullable] [--virtual] [--auth] [--force]"); return 1; }
        var fields = ParseFields(flags);
        var app = LoadApp(pos.Count > 1 ? pos[1] : ".", stderr); // with its database: an existing table's own columns are used
        if (app is null) return 1;
        using var project = app.Project;
        var made = CrudScaffold.Generate(project, pos[0], fields, flags.ContainsKey("virtual"), flags.ContainsKey("auth"), flags.ContainsKey("force"));
        if (made.Migration is not null) stdout.WriteLine("Created " + made.Migration);
        stdout.WriteLine($"Created {made.Path}  ({made.Route})");
        if (made.Migration is not null) stdout.WriteLine("Next: lynfs migrate");
        return 0;
    }

    private static int CmdMigrate(string what, string[] args, TextWriter stdout, TextWriter stderr)
    {
        var (dir, flags) = DirAndFlags(args);
        string? steps = flags.GetValueOrDefault("step") ?? flags.GetValueOrDefault("steps");
        if (steps is not null && (!int.TryParse(steps, NumberStyles.None, CultureInfo.InvariantCulture, out int n) || n < 1)) { stderr.WriteLine("--step takes a number from 1, as in --step=2"); return 1; }
        var app = LoadApp(dir, stderr);
        if (app is null) return 1;
        using var project = app.Project;
        if (!LynServer.Db.LynDb.HasConnection())
        {
            stderr.WriteLine("No database: set \"database\" in lyn.json (\"database/app.sqlite\"), or connect one in AppSetup.configure");
            return 1;
        }
        var migrator = new LynServer.Db.LynDb.Migrator().AddFrom(project);
        switch (what)
        {
            case "up":
                var ran = migrator.Up();
                stdout.WriteLine(ran.Count == 0 ? "Nothing to migrate." : "Migrated: " + string.Join(", ", ran));
                break;
            case "down":
                var rolled = steps is null ? migrator.DownBatch() : migrator.Down(int.Parse(steps, CultureInfo.InvariantCulture));
                stdout.WriteLine(rolled.Count == 0 ? "Nothing to roll back." : "Rolled back: " + string.Join(", ", rolled));
                break;
            default:
                var all = migrator.History();
                foreach (var m in all) stdout.WriteLine($"  [{(m["status"] is "ran" ? "applied" : "pending")}] {m["migration"]}");
                if (all.Count == 0) stdout.WriteLine($"No migrations in {Path.GetRelativePath(project.Config.Root, project.Config.MigrationsDir)} (lynfs make:migration create_notes writes one)");
                break;
        }
        return 0;
    }

    /// <summary>
    /// Loads the app as `lynfs serve` does (compiles it and runs AppSetup.configure), so the queue, job handlers,
    /// scheduled tasks and connections it sets up exist in this process too. Null when it can't start.
    /// </summary>
    internal static LynApp? LoadApp(string dir, TextWriter stderr)
    {
        if (!File.Exists(Path.Combine(dir, "lyn.json")) && !Directory.Exists(Path.Combine(dir, "ui")))
        {
            stderr.WriteLine($"No Lyn app in {Path.GetFullPath(dir)} (no lyn.json or ui/): pass the app's folder");
            return null;
        }
        var app = new LynApp(LynConfig.Load(dir));
        try
        {
            app.RunStartup();
        }
        catch (Exception ex)
        {
            stderr.WriteLine("Startup failed: " + Said(ex));
            return null;
        }
        return app;
    }

    /// <summary>The first argument that isn't a flag (the app's folder), and the --name / --name=value flags.</summary>
    private static (string Dir, Dictionary<string, string> Flags) DirAndFlags(IEnumerable<string> args)
    {
        string dir = ".";
        var flags = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string a in args)
        {
            if (!a.StartsWith("--", StringComparison.Ordinal)) { dir = a; continue; }
            int eq = a.IndexOf('=');
            if (eq > 0) flags[a[2..eq]] = a[(eq + 1)..];
            else flags[a[2..]] = "";
        }
        return (dir, flags);
    }

    private static int IntFlag(Dictionary<string, string> flags, string name, int fallback) =>
        flags.TryGetValue(name, out var v) && int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) ? n : fallback;

    private static int CmdQueueWork(string[] args, TextWriter stdout, TextWriter stderr)
    {
        var (dir, flags) = DirAndFlags(args);
        var app = LoadApp(dir, stderr);
        if (app is null) return 1;
        using var project = app.Project;
        LynServer.Studio.Activity.WorkerStarts(app.Config.CacheDir);
        bool once = flags.ContainsKey("once");
        bool stopWhenEmpty = once || flags.ContainsKey("stop-when-empty");
        int maxJobs = once ? 1 : IntFlag(flags, "max-jobs", 0);
        if (flags.ContainsKey("lease")) LynQueue.LeaseSeconds = IntFlag(flags, "lease", LynQueue.LeaseSeconds);
        using var stop = new CancellationTokenSource();
        ConsoleCancelEventHandler onCancel = (_, e) => { e.Cancel = true; stop.Cancel(); };
        Console.CancelKeyPress += onCancel;
        try
        {
            if (!stopWhenEmpty) stdout.WriteLine("Working the queue (Ctrl+C to stop)...");
            int processed = LynQueue.Work(IntFlag(flags, "sleep", 1000), maxJobs, stopWhenEmpty, stop.Token);
            stdout.WriteLine($"Processed {processed} queued job(s).");
        }
        finally { Console.CancelKeyPress -= onCancel; }
        return 0;
    }

    private static int CmdQueueStatus(string[] args, TextWriter stdout, TextWriter stderr)
    {
        var app = LoadApp(DirAndFlags(args).Dir, stderr);
        if (app is null) return 1;
        using var project = app.Project;
        stdout.WriteLine(LynJson.Stringify(LynQueue.Stats(), pretty: true));
        return 0;
    }

    private static int CmdQueueFailed(string[] args, TextWriter stdout, TextWriter stderr)
    {
        var app = LoadApp(DirAndFlags(args).Dir, stderr);
        if (app is null) return 1;
        using var project = app.Project;
        stdout.WriteLine(LynJson.Stringify(LynQueue.Failed(), pretty: true));
        return 0;
    }

    private static int CmdQueueRetry(string[] args, TextWriter stdout, TextWriter stderr)
    {
        var pos = args.Where(a => !a.StartsWith('-')).ToList();
        if (pos.Count == 0) { stderr.WriteLine("Usage: lynfs queue:retry <job-id|all> [dir]"); return 1; }
        var app = LoadApp(pos.Count > 1 ? pos[1] : ".", stderr);
        if (app is null) return 1;
        using var project = app.Project;
        if (pos[0] == "all")
        {
            int n = 0;
            foreach (var f in LynQueue.Failed()) if (LynQueue.Retry(f["id"]!.ToString()!)) n++;
            stdout.WriteLine($"Re-queued {n} failed job(s).");
            return 0;
        }
        bool ok = LynQueue.Retry(pos[0], force: args.Contains("--force"));
        stdout.WriteLine(ok ? $"Re-queued {pos[0]}" : $"Job '{pos[0]}' not found (or not failed: --force takes a running one)");
        return ok ? 0 : 1;
    }

    private static int CmdScheduleList(string[] args, TextWriter stdout, TextWriter stderr)
    {
        var app = LoadApp(DirAndFlags(args).Dir, stderr);
        if (app is null) return 1;
        using var project = app.Project;
        var tasks = LynSchedule.Tasks();
        if (tasks.Count == 0) stdout.WriteLine("No scheduled tasks.");
        foreach (var t in tasks) stdout.WriteLine($"  {t.Expression,-16} {t.Name}{(t.Problem is { } problem ? $"  (never runs: {problem})" : "")}");
        return 0;
    }

    private static int CmdScheduleRun(string[] args, TextWriter stdout, TextWriter stderr)
    {
        var (dir, flags) = DirAndFlags(args);
        if (flags.TryGetValue("studio", out string? one)) return RunForStudio(one, dir, stderr); // Studio's Run now
        var app = LoadApp(dir, stderr);
        if (app is null) return 1;
        using var project = app.Project;
        LynServer.Studio.Activity.WorkerStarts(app.Config.CacheDir);
        return RunDueOnce(stdout, DateTimeOffset.UtcNow);
    }

    private static int RunForStudio(string file, string dir, TextWriter stderr)
    {
        LynApp? app = null;
        try
        {
            return LynServer.Studio.StudioActivity.RunOne(file, dir, () =>
            {
                var why = new StringWriter();
                app = LoadApp(dir, why);
                if (app is null)
                {
                    stderr.Write(why);
                    return LynServer.Studio.Mask.Message(why.ToString().Trim());
                }
                LynServer.Studio.Activity.WorkerStarts(app.Config.CacheDir);
                return null;
            });
        }
        finally { app?.Project.Dispose(); }
    }

    private static int RunDueOnce(TextWriter stdout, DateTimeOffset at)
    {
        var ran = LynSchedule.RunDue(at);
        var failed = LynSchedule.LastFailures;
        string stamp = at.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        if (ran.Count == 0 && failed.Count == 0) stdout.WriteLine($"[{stamp}] No scheduled tasks due.");
        if (ran.Count > 0) stdout.WriteLine($"[{stamp}] Ran: {string.Join(", ", ran)}");
        if (failed.Count > 0) stdout.WriteLine($"[{stamp}] Failed: {string.Join(", ", failed)}");
        return failed.Count > 0 ? 1 : 0;
    }

    /// <summary>The scheduler in the foreground: runs what is due once at the start of every minute.</summary>
    private static int CmdScheduleWork(string[] args, TextWriter stdout, TextWriter stderr)
    {
        var (dir, flags) = DirAndFlags(args);
        var app = LoadApp(dir, stderr);
        if (app is null) return 1;
        using var project = app.Project;
        LynServer.Studio.Activity.WorkerStarts(app.Config.CacheDir);
        if (flags.ContainsKey("once")) return RunDueOnce(stdout, DateTimeOffset.UtcNow);
        using var stop = new CancellationTokenSource();
        ConsoleCancelEventHandler onCancel = (_, e) => { e.Cancel = true; stop.Cancel(); };
        Console.CancelKeyPress += onCancel;
        try
        {
            stdout.WriteLine("Running the scheduler (Ctrl+C to stop)...");
            string last = "";
            while (!stop.IsCancellationRequested)
            {
                var now = DateTimeOffset.UtcNow;
                string minute = now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
                if (minute != last)
                {
                    last = minute;
                    RunDueOnce(stdout, now);
                }
                stop.Token.WaitHandle.WaitOne(1000);
            }
        }
        finally { Console.CancelKeyPress -= onCancel; }
        return 0;
    }

    private static int CmdSplitPlan(string[] args, TextWriter stdout)
    {
        string dir = args.FirstOrDefault(a => !a.StartsWith('-')) ?? ".";
        using var proj = LynProject.FromDir(dir);
        var bySvc = proj.ServerRegistry.All()
            .Where(r => r.Service is not null)
            .GroupBy(r => r.Service!.Name)
            .ToDictionary(g => g.Key, g => g.Select(r => r.Name).ToList());
        stdout.WriteLine(LynJson.Stringify(new Dictionary<string, object?> { ["services"] = bySvc }, pretty: true));
        return 0;
    }

    private static int CmdUiList(TextWriter stdout)
    {
        stdout.WriteLine("Available Lyn F# UI Kit components:");
        foreach (var c in UiKit.Catalog) stdout.WriteLine($"  {c.Name,-14} {c.Summary}");
        return 0;
    }

    private static int CmdUiAdd(string[] args, TextWriter stdout, TextWriter stderr)
    {
        var (_, flags) = DirAndFlags(args);
        bool force = flags.ContainsKey("force");
        var pos = Positional(args);
        if (pos.Count == 0)
        {
            stderr.WriteLine("Usage: lynfs ui:add <Component> [dir] [--force]   |   lynfs ui:add <owner/repo>:<path/Name.lynfs> [dir] [--branch=main] [--force]");
            return 1;
        }
        using var project = new LynProject(LynConfig.Load(pos.Count > 1 ? pos[1] : ".")); // (not built: an error elsewhere in the app is no reason to refuse)
        string dest = project.Config.ComponentsDir();
        int colon = pos[0].IndexOf(':');
        if (colon < 0)
        {
            stdout.WriteLine("Added " + UiKit.Add(pos[0], dest, force, project));
            return 0;
        }
        var got = RemoteRegistry.InstallPinned(pos[0][(colon + 1)..], dest, pos[0][..colon], flags.GetValueOrDefault("branch", RemoteRegistry.DefaultBranch), null, force, project);
        stdout.WriteLine($"Added {got.Path}");
        stdout.WriteLine($"  from {got.Repo} at commit {got.Commit}, recorded in {Path.GetFileName(got.LockFile)}");
        return 0;
    }

    /// <summary>One component as a .lyn-ui.json to share; without a component, everything in the app's components folder.</summary>
    private static int CmdUiExport(string[] args, TextWriter stdout, TextWriter stderr)
    {
        var (_, flags) = DirAndFlags(args);
        var pos = Positional(args);
        string dir = pos.Count > 1 ? pos[1] : ".";
        if (pos.Count == 0 || pos[0].EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            stdout.WriteLine("Exported UI bundle to " + UiKit.ExportBundle(dir, pos.Count > 0 ? pos[0] : "lyn-ui-bundle.json"));
            return 0;
        }
        string file = SourceFile.Is(pos[0]) ? pos[0] : SourceFile.Target(Path.Combine(LynConfig.Load(dir).ComponentsDir(), pos[0]), null);
        var meta = new Dictionary<string, object?>();
        foreach (string key in new[] { "name", "version", "author", "description" })
            if (flags.TryGetValue(key, out string? v) && v.Length > 0) meta[key] = v;
        if (flags.TryGetValue("tags", out string? tags) && tags.Length > 0)
            meta["tags"] = tags.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList<object?>();
        string outFile = flags.GetValueOrDefault("out") is { Length: > 0 } o ? o : Path.Combine("dist", "ui", SourceFile.Name(file) + ".lyn-ui.json");
        UiKit.Export(file, outFile, meta);
        stdout.WriteLine("Exported " + Path.GetFullPath(outFile));
        return 0;
    }

    private static int CmdUiInstall(string[] args, TextWriter stdout, TextWriter stderr)
    {
        var pos = Positional(args);
        if (pos.Count == 0) { stderr.WriteLine("Usage: lynfs ui:install <bundle.json> [dir] [--force]"); return 1; }
        var written = UiKit.InstallBundle(pos.Count > 1 ? pos[1] : ".", pos[0], args.Contains("--force"));
        stdout.WriteLine($"Installed {written.Count} component(s).");
        return 0;
    }

    private static void PrintHelp(TextWriter w)
    {
        w.WriteLine($"""
Lyn F# (.lynfs) CLI v{LynConfig.Version} — web apps in F#, with markup

Usage: lynfs <command> [options]

Commands:
  new <dir> [--minimal|--api|--saas] [--ext=lynfs|lfs]   A new app
  dev|serve [dir] [--port=8080] [--prod] Start the app, with Studio and Admin while developing
              [--service] [--worker | --no-worker]   Work the queue and the schedule: on while developing
              [--split | --split=billing,reports | --split=billing=http://host:port] [--replicas=N]
  check [dir] [--format text|json|github] Check every .lynfs, .lfs and .fs file of the app
  list [dir] [--json]                   List discovered pages, [<Route>] endpoints, and RPCs
  compile <file.lynfs> [--js]           Shows the F# or the JavaScript that a file becomes
  build [dir] [--out=build]             A folder that runs without the compiler and the sources
  clear [dir]                           Clear .lyn-cache
  make:component <Name> [dir]           A component in ui/components
  make:page <path> [dir]                A page in ui/pages: about, users/[id], blog/[...slug]
  make:crud <name> [dir] [--fields=title:string,done:bool] [--virtual] [--auth]
                                        A page over a table, and the table's migration
                                        (--virtual: one scrolling list instead of pages)
  make:model <Name> [dir] [--fields=...] [--migration]   A record and its queries in app/Models
  make:migration <name> [dir]           A migration in database/migrations
  make:job <Name> [dir]                 A job in app/Jobs
  migrate|migrate:rollback [--step=N]|migrate:status [dir]
                                        Run the migrations, undo the last batch (or N of them), list them
  queue:work [dir] [--stop-when-empty|--once] [--sleep=ms] [--max-jobs=N] [--lease=s]
                                        Work the app's queue (loads the app; loops until Ctrl+C)
  queue:status|failed [dir]             Inspect the app's jobs
  queue:retry <id|all> [dir] [--force]  Queue failed jobs again (--force: one left running)
  schedule:list|run [dir]               List the app's cron tasks, or run the due ones (for crontab)
  schedule:work [dir] [--once]          Run due tasks every minute in the foreground
  split:plan [dir]                      The [<Service>] functions and their processes
  ui:list                               The UI kit: DataTable, VirtualList, Pagination, CrudPanel
  ui:add <Component> [dir]              Copy one into ui/components
  ui:add <owner/repo>:<path> [dir] [--branch=main]   Install one from GitHub, pinned to its commit
  ui:export <Component|file.lynfs> [dir] [--out=..] [--name=..] [--version=..] [--author=..] [--description=..]
  ui:install <bundle.json> [dir]        Install the components of a .lyn-ui.json
  lsp                                   Start built-in LSP 3.17 server over stdio
  version / help                        Show version or help
""");
    }
}
