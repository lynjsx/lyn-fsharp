using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace LynServer.Util;

/// <summary>
/// Runs a child binary (sqlite3, node, dotnet csc, scheduled commands) with a hard timeout. A missing or
/// non-executable binary fails with an error naming the path, and a child that outlives its timeout is killed
/// with its whole process tree instead of hanging the caller.
/// </summary>
public static class ChildProcess
{
    public sealed record Result(int ExitCode, string Stdout, string Stderr);

    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(60);

    /// <param name="maxChars">Most characters of output to take; a child that writes more is killed (null: no limit).</param>
    public static Result Run(ProcessStartInfo psi, string? stdin = null, TimeSpan? timeout = null, int? maxChars = null)
    {
        psi.UseShellExecute = false;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.RedirectStandardInput = stdin is not null;
        var limit = timeout ?? DefaultTimeout;

        using var proc = Start(psi);
        StringBuilder stdout = new(), stderr = new();
        var reading = Task.WhenAll(Read(proc, proc.StandardOutput, stdout, maxChars), Read(proc, proc.StandardError, stderr, null));
        if (stdin is not null) _ = Task.Run(() => Write(proc, stdin)); // (one that never reads it doesn't hold the caller up)
        // (WaitForExit() without a limit would also wait for the output)
        if (!proc.WaitForExit((int)Math.Min(int.MaxValue, limit.TotalMilliseconds)))
        {
            Kill(proc);
            throw new TimeoutException($"'{psi.FileName}' did not finish within {limit.TotalSeconds:0.#}s and was killed");
        }
        // What it wrote is all there at once. A program it left running in the background can hold its output open for as long as
        // that runs: what was read until now is the result then
        Task.WaitAny(new Task[] { reading }, OutputTime);
        if (reading.IsFaulted) throw reading.Exception!.GetBaseException();
        return new Result(proc.ExitCode, Text(stdout), Text(stderr));
    }

    /// <summary>How long the output of a program that has ended is still waited for.</summary>
    private static readonly TimeSpan OutputTime = TimeSpan.FromSeconds(3);

    private static string Text(StringBuilder of) { lock (of) return of.ToString(); }

    private static void Write(Process proc, string stdin)
    {
        try
        {
            proc.StandardInput.Write(stdin);
            proc.StandardInput.Close();
        }
        catch (Exception e) when (e is IOException or InvalidOperationException) { /* the child exited early; its stderr says why */ }
    }

    private static async Task Read(Process proc, StreamReader from, StringBuilder text, int? most)
    {
        var part = new char[64 * 1024];
        int n;
        while ((n = await from.ReadAsync(part)) > 0)
        {
            lock (text) text.Append(part, 0, n);
            if (most is null || text.Length <= most) continue;
            Kill(proc);
            throw new InvalidOperationException($"The result is larger than {most / 1024 / 1024} MB: add a LIMIT");
        }
    }

    /// <summary>Process.Start with an error that names the binary when it is missing or not executable.</summary>
    public static Process Start(ProcessStartInfo psi)
    {
        string name = psi.FileName;
        string cannot = $"Could not start '{name}': ", check = ". Check that it is installed, on PATH and executable.";
        psi.FileName = OnPath(name)
            ?? throw new InvalidOperationException(cannot + "not found on PATH" + check);
        try
        {
            return Process.Start(psi) ?? throw new InvalidOperationException($"Could not start '{name}'");
        }
        catch (Win32Exception ex)
        {
            throw new InvalidOperationException(cannot + ex.Message + check, ex);
        }
    }

    /// <summary>
    /// The installed program of this name; a name with a folder in it stays as it is. The system would also look in the current
    /// folder, .NET even before PATH: a file "sqlite3" or "dotnet" in the folder of a project would be started instead.
    /// </summary>
    /// <param name="windowsExtensions">Windows' PATHEXT, null elsewhere</param>
    internal static string? Find(string name, string? path, string? windowsExtensions)
    {
        if (name.Contains('/') || (windowsExtensions is not null && (name.Contains('\\') || name.Contains(':')))) return name;
        if (name.Length == 0) return null;
        var files = (path ?? "").Split(windowsExtensions is null ? ':' : ';').Select(dir => dir.Trim('"')).Where(Path.IsPathRooted).Select(dir => Path.Combine(dir, name));
        if (windowsExtensions is null) return files.FirstOrDefault(CanRun);
        var endings = windowsExtensions.Split(';', StringSplitOptions.RemoveEmptyEntries).DefaultIfEmpty(".EXE").ToList();
        if (endings.Any(e => name.EndsWith(e, StringComparison.OrdinalIgnoreCase))) endings = new() { "" };
        return files.SelectMany(file => endings.Select(e => file + e)).FirstOrDefault(File.Exists);
    }

    /// <summary>For a command that the app names itself: one that isn't installed may be a program of the app's, in the current folder.</summary>
    internal static string InstalledOrHere(string name) => OnPath(name) is null && File.Exists(name) ? Path.GetFullPath(name) : name;

    private static string? OnPath(string name) =>
        Find(name, Environment.GetEnvironmentVariable("PATH"), OperatingSystem.IsWindows() ? Environment.GetEnvironmentVariable("PATHEXT") ?? "" : null);

    private static bool CanRun(string file)
    {
        const UnixFileMode run = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
        return File.Exists(file) && (OperatingSystem.IsWindows() || (File.GetUnixFileMode(file) & run) != 0);
    }

    public static void Kill(Process proc)
    {
        try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { /* already gone */ }
        try { proc.WaitForExit(5000); } catch { /* ignore */ }
    }
}
