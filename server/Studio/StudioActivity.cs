using System.Collections;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using LynServer.Cli;
using LynServer.Http;
using LynServer.Json;
using LynServer.Runtime;
using LynServer.Schedule;
using LynServer.Util;
using HttpError = LynServer.LynErrors.HttpError;

namespace LynServer.Studio;

/// <summary>
/// Studio's Activity tab: the live channels, the scheduled tasks with Run now, and the sent mail (docs/studio-api.md of
/// lyn-php, "Activity"). Reading any of it makes and changes nothing of the app's.
/// </summary>
internal sealed class StudioActivity
{
    private const int Events = 50, Channels = 200, Kept = 1000, MaxPayload = 64 << 10, ShownPayload = 8 << 10;

    private readonly LynProject _project;

    public StudioActivity(LynProject project) => _project = project;

    private Activity Store => new(_project.Config.CacheDir);

    /// <summary>Studio is in use: mails and runs are kept for the next day.</summary>
    public void Renew() => Store.Renew();

    private static Dictionary<string, object?> Map(params (string Key, object? Value)[] fields) => fields.ToDictionary(f => f.Key, f => f.Value, StringComparer.Ordinal);

    // -----------------------------------------------------------------------------------------------------------------
    // Live Hub

    public Dictionary<string, object?> Live()
    {
        var hub = _project.LiveHub;
        var kept = hub.Recent(Kept);
        var streams = hub.Streams();
        var channels = new List<Dictionary<string, object?>>();
        var listed = new HashSet<string>(StringComparer.Ordinal);
        foreach (string name in hub.Registered().Concat(kept.Select(e => e.Channel)).Concat(streams.SelectMany(s => s)))
        {
            if (channels.Count == Channels) break;
            if (!listed.Add(name)) continue;
            bool pattern = LiveHub.IsPattern(name);
            string start = pattern ? name[..^1] : name;
            channels.Add(Map(("name", name), ("pattern", pattern),
                ("subscribers", streams.Count(s => s.Any(c => pattern ? c.StartsWith(start, StringComparison.Ordinal) : c == name)))));
        }
        // Events are read from this process's memory, also where they are handed to a hub besides
        return Map(("transport", TransportName(hub.Transport)), ("scope", "process"), ("history", "all"), ("payloads", true), ("error", null), ("channels", channels),
            ("events", kept.Take(Events).Select(e => Map(("id", e.Id), ("channel", e.Channel), ("event", null),
                ("payload", Mask.Start(LynJson.Stringify(e.Payload), ShownPayload)), ("createdAt", e.Timestamp / 1000))).ToList()));
    }

    internal static string TransportName(ILiveTransport? t) => t switch
    {
        null => "memory",
        RedisLiveTransport => "redis",
        MercureLiveTransport => "mercure",
        _ => ClassName(t)
    };

    /// <summary>What the app calls a class of its own; "custom" where it has no name to show.</summary>
    internal static string ClassName(object of) => of.GetType().Name is var name && name.Contains('<') ? "custom" : name.Split('`')[0];

    public Dictionary<string, object?> Send(Dictionary<string, object?> body)
    {
        string channel = LynStudio.Text(body, "channel");
        string text = body.GetValueOrDefault("payload") as string ?? LynStudio.Text(body, "payload");
        if (channel.Length == 0) throw new HttpError("A channel is required", 400);
        if (LiveHub.IsPattern(channel)) throw new HttpError($"\"{Mask.Cut(channel, 100)}\" stands for many channels: write the name of one", 422);
        if (Mask.IsLonger(text, MaxPayload)) throw new HttpError("\"payload\" is longer than 64 KiB", 422);
        object? payload = Payload(text);
        try { _project.LiveHub.Publish(channel, payload); }
        catch (Exception e) { throw new HttpError("The event wasn't published: " + Mask.Message(e), 500); }
        return Map(("ok", true), ("registered", _project.LiveHub.IsAllowed(channel)));
    }

    private static object? Payload(string text)
    {
        if (text.AsSpan().Trim(" \t\r\n").Length == 0) return null;
        try
        {
            using var doc = JsonDocument.Parse(text);
            object? value = LynJson.ConvertElement(doc.RootElement);
            if (IsFinite(value)) return value;
        }
        catch (Exception e) when (e is JsonException or FormatException) { /* below */ }
        throw new HttpError("\"payload\" isn't valid JSON", 422);
    }

    /// <summary>1e400 can be read, but no JSON can be made of what it becomes.</summary>
    private static bool IsFinite(object? value) => value switch
    {
        double d => double.IsFinite(d),
        Dictionary<string, object?> map => map.Values.All(IsFinite),
        List<object?> list => list.All(IsFinite),
        _ => true
    };

    // -----------------------------------------------------------------------------------------------------------------
    // Schedules

    public Dictionary<string, object?> Schedules()
    {
        var kept = Activity.Keeping()?.Runs();
        var all = LynSchedule.Tasks();
        var keys = LynSchedule.Keys(all);
        var now = DateTimeOffset.UtcNow;
        string? zone = null;
        try { zone = LynSchedule.TimeZone.Id; }
        catch (InvalidOperationException) { /* each task's problem says it */ }
        return Map(("scope", kept is null ? "process" : "shared"), ("tasks", all.Select((t, i) =>
        {
            string id = Activity.TaskId(i, t.Name);
            var known = kept?.GetValueOrDefault(keys[i]);
            var last = t.Last is { } own && !(known?.Last?.StartedAt >= own.StartedAt) ? own : known?.Last;
            return Map(("id", id), ("name", t.Name), ("description", null), ("expression", t.Expression), ("timezone", zone), ("problem", t.Problem),
                ("nextRun", t.NextRun(now)?.ToUnixTimeSeconds()), ("running", t.IsRunning || known?.Running == true || _running.ContainsKey(id)), ("lastRun", last?.ToMap()));
        }).ToList()));
    }

    /// <summary>How long schedules/run waits for the end of a task.</summary>
    internal static TimeSpan RunNowWait = TimeSpan.FromSeconds(30);

    private readonly ConcurrentDictionary<string, bool> _running = new(StringComparer.Ordinal);

    public Dictionary<string, object?> Run(Dictionary<string, object?> body)
    {
        string id = body.GetValueOrDefault("id") as string ?? LynStudio.Text(body, "id"); // (not trimmed: a name may end with a space)
        if (id.Length == 0) throw new HttpError("An id is required", 400);
        var tasks = LynSchedule.Tasks();
        int at = tasks.Select((t, i) => Activity.TaskId(i, t.Name)).ToList().IndexOf(id);
        if (at < 0) throw new HttpError("No task has this id", 404);
        return RunNow(id, tasks, at);
    }

    private static Dictionary<string, object?> Result(string status, double? durationMs = null, string? error = null) =>
        Map(("ok", status is "ran" or "running"), ("status", status), ("durationMs", durationMs), ("error", error));

    private static Dictionary<string, object?> Result(Activity.LastRun run) => Result(run.Status, run.DurationMs, run.Error);

    /// <summary>
    /// Runs the task away from the request: as <c>lynfs schedule:run</c> does, in a process of its own, where one that calls
    /// Environment.Exit doesn't take the server along. An app that isn't served by lynfs is a program only its developer knows
    /// how to start: there it runs on a thread, which has no signed-in user and no request either. One that takes long goes on
    /// when Studio has stopped waiting.
    /// </summary>
    private Dictionary<string, object?> RunNow(string id, List<LynSchedule.ScheduledTask> tasks, int at)
    {
        if (!_running.TryAdd(id, true)) return Result("skipped", error: Activity.StillRunning);
        var answer = new TaskCompletionSource<Dictionary<string, object?>>(TaskCreationOptions.RunContinuationsAsynchronously);
        new Thread(() =>
        {
            Dictionary<string, object?> res;
            try { res = HasCommand() ? InAnotherProcess(id, tasks[at]) : RunHere(Store, tasks, at) is { } ran ? Result(ran) : Result("skipped", error: Activity.StillRunning); }
            catch (Exception e) { res = Result("failed", error: Mask.Message(e)); }
            _running.TryRemove(id, out _);
            answer.SetResult(res);
        }) { IsBackground = true, Name = "lyn-run-now" }.UnsafeStart(); // unsafe: without what belongs to this request (AsyncLocal)
        return answer.Task.Wait(RunNowWait) ? answer.Task.Result : Result("running"); // its result will be in lastRun
    }

    /// <summary>Whether this program is lynfs, or knows where it is.</summary>
    internal static bool HasCommand() =>
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("LYN_CLI")) || Assembly.GetEntryAssembly()?.GetName().Name == "lynfs";

    /// <summary>
    /// Runs the task in this process, and gives how it went; null when it wasn't run because it still is. Of two Run now of one
    /// task the second isn't run, also when the task may overlap: a second click is a mistake.
    /// </summary>
    private static Activity.LastRun? RunHere(Activity store, List<LynSchedule.ScheduledTask> tasks, int at, Action? starts = null)
    {
        var task = tasks[at];
        string key = LynSchedule.Keys(tasks)[at];
        using var once = store.Once(key);
        if (once is null) return null;
        // Its lock is in the memory of one process; what another one runs is known when runs are kept
        if (task.WithoutOverlapping && Activity.Keeping()?.Runs().GetValueOrDefault(key)?.Running == true) return null;
        try
        {
            if (!LynSchedule.RunNow(task, starts, once.Dispose)) return null;
        }
        catch (Exception e) { Console.Error.WriteLine($"[lyn] scheduled task '{task.Name}' failed: {LynResponse.LogBlock(e.Message)}"); }
        return task.Last;
    }

    private Dictionary<string, object?> InAnotherProcess(string id, LynSchedule.ScheduledTask task)
    {
        if (!task.Lock()) return Result("skipped", error: Activity.StillRunning); // a worker in this process runs it (serve --worker)
        string? dir = null;
        FileStream? mine = null;
        Process? process = null;
        Task printed = Task.CompletedTask;
        try
        {
            RemoveOldFolders();
            dir = Directory.CreateTempSubdirectory(FolderName).FullName; // only this user can open it
            string file = Path.Combine(dir, "run.json");
            mine = Held(Path.Combine(dir, LockName));
            PrivateFiles.WriteAllText(file, LynJson.Stringify(Map(("id", id))));
            var psi = LynCli.SelfCommand();
            foreach (string a in new[] { "schedule:run", "--studio=" + file, _project.Config.Root }) psi.ArgumentList.Add(a);
            if (LynConfig.IsProductionEnv()) psi.Environment["LYN_ENV"] = "production"; // (serve --prod says so to this process only)
            psi.UseShellExecute = false;
            psi.RedirectStandardInput = psi.RedirectStandardOutput = psi.RedirectStandardError = true;
            process = ChildProcess.Start(psi);
            process.StandardInput.Close();
            // What the task prints is for the server's log. Not by inheriting it: a task that goes on would hold it open
            printed = Task.WhenAll(Pump(process.StandardOutput, Console.Out), Pump(process.StandardError, Console.Error));
            while (true)
            {
                bool ended = process.WaitForExit(50);
                var said = ReadAnswer(file);
                string? status = said?.GetValueOrDefault("status") as string;
                if (said is not null && status is not (null or "running")) // (the process may go on, for threads the task started)
                {
                    double? took = said.GetValueOrDefault("durationMs") is { } ms ? Convert.ToDouble(ms) : null;
                    string? error = said.GetValueOrDefault("error") as string;
                    if (said.GetValueOrDefault("startedAt") is { } started) task.Last = new Activity.LastRun(Convert.ToInt64(started), took, error);
                    return Result(status, took, error);
                }
                if (!ended) continue;
                int code = process.ExitCode;
                printed.Wait(TimeSpan.FromSeconds(1)); // its last words come before the answer
                return Result("failed", error: status is null ? $"The app ended before it ran the task (exit code {code}): the server's log may say why" : $"The task ended its process (exit code {code})");
            }
        }
        finally
        {
            task.Unlock();
            _ = printed.ContinueWith(_ => process?.Dispose(), TaskScheduler.Default); // (it may go on, and print)
            mine?.Dispose();
            try { if (dir is not null) Directory.Delete(dir, recursive: true); } catch (IOException) { /* a temporary folder, and its answer is known */ }
        }
    }

    private const string FolderName = "lyn-run-now-", LockName = "server.lock";

    /// <summary>A file that this server has open; no other one can open it as long as this one runs. Throws an IOException then.</summary>
    private static FileStream Held(string file) => new(file, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    /// <summary>Removes the folders that servers left behind which were killed while a task ran.</summary>
    internal static void RemoveOldFolders()
    {
        try
        {
            foreach (var dir in new DirectoryInfo(Path.GetTempPath()).EnumerateDirectories(FolderName + "*"))
            {
                try
                {
                    if (dir.LinkTarget is not null) continue;
                    string held = Path.Combine(dir.FullName, LockName);
                    // (without the file its server is just making it, or was killed right then)
                    if (File.Exists(held)) Held(held).Dispose();
                    else if (dir.CreationTimeUtc > DateTime.UtcNow.AddDays(-1)) continue;
                    dir.Delete(recursive: true);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* its server still runs, or it is another user's */ }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* a temporary folder that can't be read */ }
    }

    private static async Task Pump(StreamReader from, TextWriter to)
    {
        var part = new char[8192];
        try
        {
            for (int n; (n = await from.ReadAsync(part).ConfigureAwait(false)) > 0;)
            {
                await to.WriteAsync(part.AsMemory(0, n)).ConfigureAwait(false);
                await to.FlushAsync().ConfigureAwait(false);
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { /* it ended */ }
    }

    private static Dictionary<string, object?>? ReadAnswer(string file)
    {
        try { return LynJson.Parse(File.ReadAllText(file)) as Dictionary<string, object?>; }
        catch (Exception e) when (e is JsonException or IOException) { return null; } // half written
    }

    /// <summary>
    /// What <c>lynfs schedule:run --studio=&lt;file&gt; &lt;folder&gt;</c> does: runs the one task that the file names, and writes how it
    /// went into it. A file, because what the task prints goes to the server's log.
    /// </summary>
    /// <param name="load">Loads the app, which registers its tasks; gives why when it can't.</param>
    public static int RunOne(string file, string dir, Func<string?> load)
    {
        string? id = LynJson.ParseObject(File.ReadAllText(file)).GetValueOrDefault("id") as string;
        string? problem;
        try { problem = load(); }
        catch (Exception e) { problem = Mask.Message(e); }
        var tasks = LynSchedule.Tasks();
        int at = tasks.Select((t, i) => Activity.TaskId(i, t.Name)).ToList().IndexOf(id ?? "");
        if (problem is null && at < 0) problem = "`lynfs schedule:run` doesn't know this task: register it in app/LynStartup.cs";
        if (problem is not null)
        {
            Answer(file, Map(("status", "failed"), ("error", problem)));
            return 1;
        }
        var ran = RunHere(new Activity(LynConfig.Load(dir).CacheDir), tasks, at, () => Answer(file, Map(("status", "running"))));
        Answer(file, ran?.ToMap() ?? Map(("status", "skipped"), ("error", Activity.StillRunning)));
        return ran?.Error is null ? 0 : 1;
    }

    private static void Answer(string file, Dictionary<string, object?> how)
    {
        // Not made again when Studio has stopped waiting and deleted it: the run itself is noted elsewhere
        try
        {
            using var f = new FileStream(file, FileMode.Truncate, FileAccess.Write, FileShare.ReadWrite);
            f.Write(Encoding.UTF8.GetBytes(LynJson.Stringify(how)));
        }
        catch (IOException) { /* nobody waits */ }
    }

    // -----------------------------------------------------------------------------------------------------------------
    // Sent Mail

    private static readonly string[] InList = { "id", "sentAt", "to", "recipients", "subject", "transport", "status", "error" };

    public Dictionary<string, object?> Mail() =>
        Map(("scope", "shared"), ("messages", Store.Mails().Select(m => InList.ToDictionary(k => k, m.GetValueOrDefault, StringComparer.Ordinal)).ToList()));

    public Dictionary<string, object?> Message(string? id)
    {
        if (string.IsNullOrEmpty(id)) throw new HttpError("An id is required", 400);
        return Store.Mails().FirstOrDefault(m => id.Equals(m["id"])) ?? throw new HttpError("This mail is no longer kept", 404);
    }

    public Dictionary<string, object?> ClearMail()
    {
        Store.ClearMails();
        return Map(("ok", true));
    }
}
