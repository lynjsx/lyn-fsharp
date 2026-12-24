using System.Net.Http;
using System.Net.Sockets;

namespace LynServer.Util;

/// <summary>
/// Outbound connections made by the framework itself (service mesh, mail API, S3, Mercure, SMTP, Redis):
/// no automatic redirects (a redirect would carry signed or authorized requests to another host), a connect
/// timeout, and an overall timeout. TLS certificate checks stay on (the platform default).
/// </summary>
public static class OutboundHttp
{
    public static readonly TimeSpan DefaultConnectTimeout = TimeSpan.FromSeconds(10);

    public static HttpClient Create(TimeSpan timeout, TimeSpan? connectTimeout = null) =>
        new(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            ConnectTimeout = connectTimeout ?? DefaultConnectTimeout,
        })
        { Timeout = timeout };

    /// <summary>Opens a TCP connection, giving up after <paramref name="timeout"/> (default 10 s).</summary>
    public static TcpClient ConnectTcp(string host, int port, TimeSpan? timeout = null)
    {
        var client = new TcpClient();
        var limit = timeout ?? DefaultConnectTimeout;
        try
        {
            using var cts = new CancellationTokenSource(limit);
            client.ConnectAsync(host, port, cts.Token).AsTask().GetAwaiter().GetResult();
            return client;
        }
        catch (OperationCanceledException)
        {
            client.Dispose();
            throw new TimeoutException($"Connecting to {host}:{port} timed out after {limit.TotalSeconds:0} s");
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }
}

/// <summary>
/// Files only the app's own user should read: cache entries, queued jobs, token revocations.
/// On Unix they are created 0600 in 0700 directories; on Windows the default ACLs apply.
/// </summary>
public static class PrivateFiles
{
    public const UnixFileMode FileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    public const UnixFileMode DirMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    /// <summary>Creates the directory 0700 if it doesn't exist (an existing directory is left as it is).</summary>
    public static void EnsureDir(string dir)
    {
        if (OperatingSystem.IsWindows() || Directory.Exists(dir)) { Directory.CreateDirectory(dir); return; }
        Directory.CreateDirectory(dir, DirMode);
    }

    public static void WriteAllText(string path, string contents)
    {
        if (OperatingSystem.IsWindows()) { File.WriteAllText(path, contents); return; }
        var opts = new FileStreamOptions { Mode = System.IO.FileMode.Create, Access = FileAccess.Write, UnixCreateMode = FileMode };
        using (var fs = new FileStream(path, opts))
        using (var w = new StreamWriter(fs, new System.Text.UTF8Encoding(false)))
            w.Write(contents);
        Restrict(path);
    }

    public static void AppendAllText(string path, string contents)
    {
        if (OperatingSystem.IsWindows()) { File.AppendAllText(path, contents); return; }
        var opts = new FileStreamOptions { Mode = System.IO.FileMode.Append, Access = FileAccess.Write, UnixCreateMode = FileMode };
        using (var fs = new FileStream(path, opts))
        using (var w = new StreamWriter(fs, new System.Text.UTF8Encoding(false)))
            w.Write(contents);
        Restrict(path);
    }

    /// <summary>Replaces the file in one step (temp file in the same directory, then rename): a reader or a crash never
    /// sees half of it.</summary>
    public static void ReplaceAllText(string path, string contents)
    {
        string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            WriteAllText(tmp, contents);
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(tmp); } catch (Exception) { /* best effort */ }
            throw;
        }
    }

    /// <summary>Holds a lock file against other processes (and other holders in this one) until disposed.</summary>
    public static IDisposable Lock(string lockPath, TimeSpan timeout)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var opts = new FileStreamOptions { Mode = System.IO.FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) opts.UnixCreateMode = FileMode;
        while (true)
        {
            try { return new FileStream(lockPath, opts); }
            catch (Exception ex) when (ex is IOException and not DirectoryNotFoundException || ex is UnauthorizedAccessException && OperatingSystem.IsWindows())
            {
                if (clock.Elapsed > timeout) throw new TimeoutException($"Can't lock {lockPath}: {ex.Message}");
                Thread.Sleep(Random.Shared.Next(2, 12));
            }
        }
    }

    /// <summary>Sets 0600 on an existing file (e.g. one written by a temp-file-and-rename).</summary>
    public static void Restrict(string path)
    {
        if (OperatingSystem.IsWindows()) return;
        try { File.SetUnixFileMode(path, FileMode); } catch (Exception) { /* best effort */ }
    }
}
