using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using LynServer.Compiler;
using LynServer.Json;
using LynServer.Ui;
using LynServer.Util;

namespace LynServer.Studio;

/// <summary>
/// Runs the demo of a component from the online registry, which is somebody else's code: never in the dev server's own
/// process, but in a .NET process of its own, which ends after it. What holds it back:
///
/// - the system's own sandbox: no network, no file written, and of the developer's files it sees none. That is sandbox-exec on
///   macOS, where it can't start another program either, and bubblewrap (bwrap) on Linux. Where there is neither, as on
///   Windows, the demo isn't run, and Studio says why;
/// - what it may use is a list (<see cref="DemoCode"/>), checked before any of it is loaded: no files, network, programs,
///   environment, reflection or native code;
/// - the process gets no value of .env and no other setting of the app, only the few environment variables .NET needs, and a
///   temporary folder of its own as home and working folder, deleted afterwards;
/// - time, memory and output are limited, and its page comes through a pipe.
///
/// These are layers, not a virtual machine: Studio asks before it runs the code of another repository. The page is shown in a
/// sandboxed frame.
/// </summary>
internal static class RemoteDemo
{
    /// <summary>For the whole process, .NET's start and the compiler included; the demo's own code gets <see cref="OwnSeconds"/>.</summary>
    private const int Seconds = 30, OwnSeconds = 10;
    private const int MaxBytes = 4 * 1024 * 1024, HeapMb = 400, Kept = 16;
    /// <summary>The programs that put another one in a sandbox, by their full names: not whatever PATH finds first.</summary>
    internal const string MacSandbox = "/usr/bin/sandbox-exec", LinuxSandbox = "/usr/bin/bwrap";
    internal const string NoSandbox = "Demos of online components aren't run on this system: they are other people's code, and it has no sandbox that Studio can use to keep them "
        + "from your files and the network. On Linux, install bubblewrap (" + LinuxSandbox + "); on Windows, use WSL. The preview shows the source, and the component can be installed all the same";
    private const string Failed = "[lyn-demo] ", Program = "LynDemo";
    /// <summary>The environment variables passed on: what a .NET process needs, nothing that could hold a secret.</summary>
    private static readonly string[] PassedOn = { "PATH", "LANG", "LC_ALL", "LC_CTYPE", "TZ", "SystemRoot", "SystemDrive", "windir", "PATHEXT", "ComSpec" };

    private static readonly object OneAtATime = new();
    /// <summary>The pages made last, so that opening a demo again (or twice at once) runs nothing.</summary>
    private static readonly List<(string Key, string Page)> Pages = new();
    private static byte[]? _program;
    /// <summary>The library the process runs with: a copy of this one. (A test run that measures coverage sets another: the measured one writes files.)</summary>
    internal static string Framework { get; set; } = typeof(RemoteDemo).Assembly.Location;

    /// <summary>The HTML page that shows <paramref name="demo"/>, .lynfs code that uses the component in <paramref name="component"/>.</summary>
    public static string Page(string title, string component, string demo)
    {
        string key = string.Join('\0', title, component, demo);
        lock (OneAtATime)
        {
            int at = Pages.FindIndex(p => p.Key == key);
            string page = at >= 0 ? Pages[at].Page : Run(title, component, demo, TimeSpan.FromSeconds(Seconds), MaxBytes);
            if (at >= 0) Pages.RemoveAt(at);
            Pages.Add((key, page));
            if (Pages.Count > Kept) Pages.RemoveAt(0);
            return page;
        }
    }

    /// <summary>The sandbox of the system, the first of the two (macOS) or the second (Linux); null when it has none.</summary>
    internal static string? Sandbox(OSPlatform os, string mac = MacSandbox, string linux = LinuxSandbox)
    {
        string? program = os == OSPlatform.OSX ? mac : os == OSPlatform.Linux ? linux : null;
        return program is not null && File.Exists(program) && (OperatingSystem.IsWindows() || (File.GetUnixFileMode(program) & UnixFileMode.OtherExecute) != 0) ? program : null;
    }

    internal static OSPlatform ThisSystem => OperatingSystem.IsMacOS() ? OSPlatform.OSX : OperatingSystem.IsLinux() ? OSPlatform.Linux : OSPlatform.Windows;

    internal static string? Sandbox() => Sandbox(ThisSystem);

    internal static string Run(string title, string component, string demo, TimeSpan limit, int maxBytes) => Run(title, component, demo, limit, maxBytes, Sandbox());

    internal static string Run(string title, string component, string demo, TimeSpan limit, int maxBytes, string? sandbox)
    {
        if (sandbox is null) throw new InvalidOperationException(NoSandbox);
        string dir = Directory.CreateTempSubdirectory("lyn-studio-demo-").FullName;
        try
        {
            dir = RealPath(dir);
            string ui = Directory.CreateDirectory(Path.Combine(dir, "ui")).FullName;
            File.WriteAllText(Path.Combine(ui, "component.lynfs"), component);
            File.WriteAllText(Path.Combine(ui, "demo.lynfs"), demo);
            File.WriteAllText(Path.Combine(dir, "title.txt"), title);
            string program = Prepared(dir, _program);
            var (code, page, said) = Watch(Command(ThisSystem, sandbox, DotnetProgram(), dir, program), limit, maxBytes);
            // Ubuntu 24.04 keeps programs without a profile of their own from making namespaces
            if (code != 0 && said.StartsWith("bwrap: ", StringComparison.Ordinal))
                throw new InvalidOperationException("Demos of online components run in bubblewrap, and this system doesn't let it start: " + Problem(said, dir));
            if (code != 0) throw new InvalidOperationException("The demo doesn't run: " + Problem(said, dir));
            if (page.Length == 0) throw new InvalidOperationException("The demo doesn't run: it ended without a page");
            return page;
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* a temporary folder */ }
        }
    }

    /// <summary>Puts a program into <paramref name="dir"/>, with the library and the settings of its runtime. Returns its path.</summary>
    internal static string Prepared(string dir, byte[] assembly)
    {
        string program = Path.Combine(dir, Program + ".dll");
        File.WriteAllBytes(program, assembly);
        File.Copy(Framework, Path.Combine(dir, "Lyn.Server.dll"));
        File.WriteAllText(Path.Combine(dir, Program + ".runtimeconfig.json"), LynJson.Stringify(new Dictionary<string, object?>
        {
            ["runtimeOptions"] = new Dictionary<string, object?>
            {
                ["framework"] = new Dictionary<string, object?> { ["name"] = "Microsoft.NETCore.App", ["version"] = Environment.Version.ToString() },
                ["configProperties"] = new Dictionary<string, object?>
                {
                    ["System.GC.HeapHardLimit"] = HeapMb * 1024 * 1024,
                    ["System.GC.Concurrent"] = false,
                    ["System.Runtime.TieredPGO"] = false
                }
            }
        }));
        return program;
    }

    /// <summary>Starts <paramref name="program"/>, a .dll in <paramref name="dir"/>, in <paramref name="sandbox"/>, the program that the system <paramref name="os"/> has for it.</summary>
    internal static ProcessStartInfo Command(OSPlatform os, string sandbox, string dotnet, string dir, string program)
    {
        // On both no core dump, and no file grows: what it makes comes through the pipe
        string[] limits = { "/bin/sh", "-c", "ulimit -c 0; ulimit -f 0; exec \"$@\"", "sh" };
        var command = new List<string>();
        if (os == OSPlatform.OSX) command.AddRange(limits.Concat(new[] { sandbox, "-p", MacProfile(dir, dotnet) }));
        else
        {
            // Nothing of the system is there but what is named: the programs, .NET and the demo, all read-only
            command.AddRange(new[] { sandbox, "--unshare-all", "--die-with-parent", "--new-session", "--proc", "/proc", "--dev", "/dev" });
            foreach (string path in new[] { "/usr", "/bin", "/lib", "/lib32", "/lib64", "/libx32", "/etc/ld.so.cache", "/etc/localtime", Path.GetDirectoryName(dotnet)!, dir })
                command.AddRange(new[] { "--ro-bind-try", path, path });
            command.AddRange(new[] { "--chdir", dir }.Concat(limits));
        }
        command.AddRange(new[] { dotnet, "exec", program, dir });
        var psi = new ProcessStartInfo(command[0]) { WorkingDirectory = dir, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true };
        foreach (string arg in command.Skip(1)) psi.ArgumentList.Add(arg);
        var pass = PassedOn.Select(n => (Name: n, Value: Environment.GetEnvironmentVariable(n))).Where(v => v.Value is not null).ToList();
        psi.Environment.Clear();
        foreach (var (name, value) in pass) psi.Environment[name] = value;
        foreach (string name in new[] { "HOME", "TMPDIR", "TMP", "TEMP", "USERPROFILE", "DOTNET_CLI_HOME" }) psi.Environment[name] = dir;
        psi.Environment["DOTNET_ROOT"] = Path.GetDirectoryName(dotnet);
        psi.Environment["DOTNET_EnableDiagnostics"] = "0"; // its debugger and profiler ports are files in the temporary folder
        psi.Environment["DOTNET_EnableWriteXorExecute"] = "0"; // which maps code through a file
        psi.Environment["DOTNET_gcServer"] = "0";
        return psi;
    }

    /// <summary>
    /// The dotnet program that this process's own runtime belongs to (&lt;root&gt;/shared/Microsoft.NETCore.App/&lt;version&gt;/), or the
    /// one it was started with.
    /// </summary>
    internal static string DotnetProgram()
    {
        string name = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        string root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(typeof(object).Assembly.Location) ?? "/", "..", "..", ".."));
        string own = Path.Combine(root, name);
        if (File.Exists(own)) return RealPath(own);
        return Environment.ProcessPath is { } p && Path.GetFileName(p).Equals(name, StringComparison.OrdinalIgnoreCase) ? RealPath(p)
            : throw new InvalidOperationException("The demo can't run: no dotnet program was found in " + root);
    }

    /// <summary>Everything allowed but network, other programs, writing, and reading beyond .NET, the system and its own folder.</summary>
    internal static string MacProfile(string dir, string dotnet)
    {
        static string Quote(string path) => "\"" + path.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
        // (/System/Volumes/Data would be everything once more)
        var read = new List<string> { "/System/Library", "/System/Cryptexes", "/System/Volumes/Preboot", "/usr/lib", "/usr/share", "/Library/Apple", "/private/etc/localtime", "/private/var/db/timezone",
            "/dev", Path.GetDirectoryName(dotnet)!, dir };
        // Homebrew's .NET uses libraries of other packages
        int brew = dotnet.IndexOf("/Cellar/", StringComparison.Ordinal);
        if (brew > 0) read.AddRange(new[] { dotnet[..brew] + "/Cellar", dotnet[..brew] + "/opt" });
        return $"""
            (version 1)
            (allow default)
            (deny network*)
            (deny mach-lookup)
            (allow mach-lookup (global-name "com.apple.cfprefsd.daemon"))
            (deny signal (target others))
            (deny process-fork)
            (deny process-exec*)
            (allow process-exec* (literal {Quote(dotnet)}))
            (deny file-write*)
            (allow file-write* (literal "/dev/null"))
            (deny file-read-data)
            (allow file-read-data (literal "/") {string.Join(' ', read.Distinct().Select(p => $"(subpath {Quote(p)})"))})
            """;
    }

    /// <summary>The path without symbolic links: macOS's temporary folder is one, and its sandbox compares real paths.</summary>
    internal static string RealPath(string path)
    {
        string full = Path.GetFullPath(path), real = Path.GetPathRoot(full)!;
        foreach (string part in full[real.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            real = Path.Combine(real, part);
            FileSystemInfo at = Directory.Exists(real) ? new DirectoryInfo(real) : new FileInfo(real);
            if (at.LinkTarget is not null && at.ResolveLinkTarget(true) is { } to) real = RealPath(to.FullName);
        }
        return real;
    }

    /// <summary>
    /// Runs it to its end, or kills it and what it started when it goes over a limit. Nothing here waits longer than the
    /// limit: not for output that never ends, nor for a process that left a pipe open behind it.
    /// </summary>
    internal static (int Code, string Out, string Err) Watch(ProcessStartInfo psi, TimeSpan limit, int maxBytes)
    {
        using var p = ChildProcess.Start(psi);
        p.StandardInput.Close();
        var clock = Stopwatch.StartNew();
        using var tooMuch = new CancellationTokenSource();
        Task<string> page = ReadUpTo(p.StandardOutput.BaseStream, maxBytes, tooMuch), said = ReadUpTo(p.StandardError.BaseStream, maxBytes, tooMuch);
        string? stopped = null;
        try
        {
            using var over = CancellationTokenSource.CreateLinkedTokenSource(tooMuch.Token);
            over.CancelAfter(limit);
            try
            {
                p.WaitForExitAsync(over.Token).GetAwaiter().GetResult();
                Task.WaitAll(new Task[] { page, said }, TimeSpan.FromSeconds(2));
            }
            catch (OperationCanceledException) { /* below */ }
            if (tooMuch.IsCancellationRequested) stopped = $"it wrote more than {maxBytes / 1024} KB";
            else if (!p.HasExited) stopped = $"it took longer than {limit.TotalSeconds:0.#} seconds";
        }
        finally { ChildProcess.Kill(p); }
        if (stopped is not null) throw new InvalidOperationException("The demo was stopped: " + stopped);
        return (p.ExitCode, page.IsCompletedSuccessfully ? page.Result : "", said.IsCompletedSuccessfully ? said.Result : "");
    }

    private static async Task<string> ReadUpTo(Stream from, int most, CancellationTokenSource tooMuch)
    {
        using var all = new MemoryStream();
        var part = new byte[64 * 1024];
        for (int n; (n = await from.ReadAsync(part).ConfigureAwait(false)) > 0;)
        {
            all.Write(part, 0, n);
            if (all.Length <= most) continue;
            tooMuch.Cancel();
            return "";
        }
        return Encoding.UTF8.GetString(all.ToArray());
    }

    /// <summary>What the process said last, without the temporary folder's name.</summary>
    internal static string Problem(string said, string dir)
    {
        int from = said.LastIndexOf(Failed, StringComparison.Ordinal);
        said = from >= 0 ? said[(from + Failed.Length)..] : said[Math.Max(0, said.Length - 2000)..];
        said = said.Replace(dir + Path.DirectorySeparatorChar, "").Replace(dir, "").Trim();
        return said.Length == 0 ? "it said nothing" : said.Length > 4000 ? said[..4000] + "…" : said;
    }

    // -----------------------------------------------------------------------------------------------------------------
    // In the other process

    /// <summary>What the program in the temporary folder calls: compiles, checks and renders the demo to standard output.</summary>
    private static int Child(string dir)
    {
        Limit(Seconds); // the dev server that would have stopped it may be gone
        try
        {
            using var output = Console.OpenStandardOutput();
            output.Write(Encoding.UTF8.GetBytes(Render(dir, () => Limit(OwnSeconds))));
            output.Flush();
            return End(0);
        }
        catch (Exception e)
        {
            var why = e is System.Reflection.TargetInvocationException { InnerException: { } inner } ? inner : e;
            Console.Error.WriteLine(Failed + why.Message);
            return End(1);
        }
    }

    private static int End(int code)
    {
        Environment.Exit(code); // threads of the demo must not keep it open
        return code;
    }

    private static void Limit(int seconds) =>
        new Thread(() =>
        {
            Thread.Sleep(TimeSpan.FromSeconds(seconds));
            Console.Error.WriteLine($"{Failed}it was stopped after {seconds} seconds");
            Environment.Exit(3);
        }) { IsBackground = true, Name = "lyn-demo-limit" }.Start();

    /// <summary>Compiles the two files in <paramref name="dir"/> as an app of their own and renders the demo's page.</summary>
    /// <param name="starting">Called once the code is compiled and checked, before any of it runs.</param>
    internal static string Render(string dir, Action starting)
    {
        using var project = new LynProject(new LynConfig(dir) { Navigation = "mpa", Dev = false, FilePages = false, Title = File.ReadAllText(Path.Combine(dir, "title.txt")) })
        {
            InspectAssembly = assembly =>
            {
                DemoCode.Check(assembly);
                starting();
            }
        };
        project.Load();
        string name = "Demo";
        if (!project.Components.ContainsKey(name))
            name = UiKit.ComponentNames(File.ReadAllText(Path.Combine(dir, "ui", "demo.lynfs")), "demo.lynfs").FirstOrDefault()
                ?? throw new ArgumentException("the demo's file defines no component");
        var route = new LynProject.PageRoute("/", new System.Text.RegularExpressions.Regex(@"\A/\z"), new(), name, new(), "", true);
        string html = project.RenderPage(route, new(), "/", new(), null).Html;
        return html.Replace("<body>", "<body style=\"margin:0;padding:16px;background:#f8fafc;font-family:ui-sans-serif,system-ui,sans-serif\">");
    }
}
