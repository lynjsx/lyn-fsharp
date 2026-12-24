using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using LynServer.Json;
using LynServer.Util;

namespace LynServer.Studio;

/// <summary>
/// What Lyn Studio keeps itself so that its Activity tab has something to show: the last mails, and the last run of each
/// scheduled task. In files in the cache folder (.lyn-cache/studio), because mail is mostly sent by <c>lynfs queue:work</c> and
/// tasks run in <c>lynfs schedule:work</c>, which are other processes than the dev server.
///
/// Mails hold sign-in and reset links and people's addresses, so nothing is kept unless all of this is so:
///
/// - it isn't production;
/// - on.json says so, for this machine and a time that isn't over. The dev server writes it when it starts, and each request
///   that Studio answers makes it last 24 hours from then. A process without LYN_ENV can't tell where it is, and a folder
///   copied to a server would go on collecting mail there;
/// - the process is a Lyn server or one of the lynfs commands (<see cref="KeepIn"/>), not a test run.
///
/// Keeping never changes what the app does: every failure here is silent, and no lock is waited for longer than 100 ms.
/// </summary>
internal sealed class Activity
{
    private const long KeepSeconds = 24 * 3600, MaxBytes = 8 << 20;
    private const int MaxMails = 50, MaxBody = 256 << 10, MaxText = 1000, MaxItems = 100;

    // The texts of docs/studio-api.md, the same in every Lyn port
    public const string StillRunning = "Not run: it is still running";
    private const string TaskDied = "The task's process ended before it finished";

    /// <summary>Microseconds since 1970, and what this computer is called: replaced in tests.</summary>
    internal static Func<long> Clock = Micros;
    internal static Func<string> Machine = () => Environment.MachineName;

    private static volatile Activity? _kept;

    private readonly string _dir;

    /// <summary>The folder studio/ in a project's cache folder. Nothing is made until something is kept.</summary>
    public Activity(string cacheDir) => _dir = Path.Combine(Path.GetFullPath(cacheDir), "studio");

    /// <summary>Makes this process keep mails and runs in <paramref name="cacheDir"/>, as long as <see cref="Keeping"/> finds that
    /// it may; null ends that.</summary>
    public static void KeepIn(string? cacheDir) => _kept = cacheDir is null ? null : new Activity(cacheDir);

    /// <summary>One of lynfs' commands works for the app: what it sends and runs is kept while Studio is in use.</summary>
    public static void WorkerStarts(string cacheDir)
    {
        if (!InTestRun()) KeepIn(cacheDir);
    }

    /// <summary>A server of an app with Studio starts: what it and the app's workers send and run is kept from now on.</summary>
    public static void ServerStarts(string cacheDir)
    {
        if (InTestRun()) return;
        KeepIn(cacheDir);
        _kept?.Renew();
        _kept?.Prune();
    }

    /// <summary>Whether a test runner started this: what an app's tests send isn't mail anybody looks for.</summary>
    public static bool InTestRun() => RunnerOf(Assembly.GetEntryAssembly()?.GetName().Name, AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetName().Name));

    internal static bool RunnerOf(string? entry, IEnumerable<string?> loaded) =>
        entry is not null && Regex.IsMatch(entry, @"\Atesthost\b|\.Tests?\z", RegexOptions.IgnoreCase)
        || loaded.Any(a => a is not null && TestLibraries.Any(t => a.StartsWith(t, StringComparison.OrdinalIgnoreCase)));

    private static readonly string[] TestLibraries = { "xunit.", "nunit.framework", "Microsoft.VisualStudio.TestPlatform", "Microsoft.Testing.Platform", "TUnit" };

    /// <summary>The store of this process, or null when it keeps nothing (any more).</summary>
    public static Activity? Keeping()
    {
        if (_kept is not { } store || LynConfig.IsProductionEnv()) return null;
        try
        {
            if (Read(store.At("on.json")) is not { } on || Whole(on, "until") is not { } until) return null;
            if (until <= Clock() / 1_000_000)
            {
                store.ClearMails(); // nobody looks at them any more
                return null;
            }
            return Machine().Equals(on.GetValueOrDefault("machine")) && IsPrivate(store._dir) ? store : null;
        }
        catch (Exception) { return null; }
    }

    /// <summary>Studio is in use here: this computer keeps mails and runs for the next 24 hours.</summary>
    public void Renew()
    {
        if (LynConfig.IsProductionEnv()) return;
        try
        {
            long until = Clock() / 1_000_000 + KeepSeconds;
            if (Read(At("on.json")) is { } on && Machine().Equals(on.GetValueOrDefault("machine")) && Whole(on, "until") is { } had && Math.Abs(had - until) < 60)
                return; // (a page of Studio makes several requests)
            if (Folder(null) is not null) Write(At("on.json"), new() { ["machine"] = Machine(), ["until"] = until });
        }
        catch (Exception) { /* see above */ }
    }

    private static long _last;

    /// <summary>The time now. Never twice the same in this process, so that what is kept in one moment has an order.</summary>
    private static long Micros()
    {
        long now = (DateTime.UtcNow - DateTime.UnixEpoch).Ticks / 10;
        while (true)
        {
            long last = Interlocked.Read(ref _last), next = Math.Max(last + 1, now);
            if (Interlocked.CompareExchange(ref _last, next, last) == last) return next;
        }
    }

    public static long Now() => Clock();

    // -----------------------------------------------------------------------------------------------------------------
    // Mails

    /// <summary>A mail that the app's mailer handed over, as the app gave it: <see cref="Add"/> cuts and masks it. Status is sent,
    /// logged or failed.</summary>
    public sealed record Mail(string? From, string? To, string? Subject, string? Text, string? Html, string Transport, string Status, string? Error,
        IReadOnlyList<(string Name, string Value)> Headers);

    /// <summary>Keeps a mail that was handed over at <paramref name="at"/> (<see cref="Now"/>).</summary>
    public void Add(Mail m, long at)
    {
        try
        {
            if (Folder("mail") is not { } folder) return;
            var to = Short(m.To) is { } address ? new List<object?> { address } : new();
            Write(Path.Combine(folder, Stamp(at) + ".json"), new()
            {
                // Lyn F#'s messages have one address, and no Cc, Bcc, Reply-To or attachments
                ["sentAt"] = at / 1_000_000, ["from"] = Short(m.From), ["replyTo"] = null, ["to"] = to, ["cc"] = Array.Empty<object>(), ["bcc"] = Array.Empty<object>(),
                ["recipients"] = to.Count, ["subject"] = Short(m.Subject) ?? "", ["transport"] = Short(m.Transport), ["status"] = m.Status,
                ["error"] = m.Status != "failed" ? null : Mask.Message(m.Error) is { Length: > 0 } why ? why : "The mail wasn't sent",
                ["text"] = Body(m.Text), ["html"] = Body(m.Html),
                ["cut"] = m.Text is not null && Mask.IsLonger(m.Text, MaxBody) || m.Html is not null && Mask.IsLonger(m.Html, MaxBody),
                ["headers"] = m.Headers.Take(MaxItems).Select(h => new Dictionary<string, object?> { ["name"] = Short(h.Name) ?? "", ["value"] = Short(h.Value) ?? "" }).ToList(),
                ["attachments"] = Array.Empty<object>()
            });
            Prune();
        }
        catch (Exception) { /* see above */ }
    }

    private static string? Short(string? s) => string.IsNullOrEmpty(s) ? null : Mask.Cut(Mask.Start(s, 4 * MaxText), MaxText);

    private static string? Body(string? s) => string.IsNullOrEmpty(s) ? null : Mask.Start(s, MaxBody);

    /// <summary>The kept mails with their "id", newest first, after those that are too old or too many are gone.</summary>
    public List<Dictionary<string, object?>> Mails()
    {
        var all = new List<Dictionary<string, object?>>();
        foreach (string file in Prune())
        {
            if (Read(file) is not { } m || Whole(m, "sentAt") is null || m.GetValueOrDefault("status") is not ("sent" or "logged" or "failed")
                || new[] { "to", "cc", "bcc", "headers", "attachments" }.Any(list => m.GetValueOrDefault(list) is not List<object?>)) continue; // not one that this version wrote
            all.Add(new Dictionary<string, object?>(m) { ["id"] = Path.GetFileNameWithoutExtension(file) });
        }
        return all;
    }

    /// <summary>Empties the list.</summary>
    public void ClearMails()
    {
        foreach (string end in new[] { ".json", ".tmp" })
            foreach (string file in Files("mail", end)) Delete(file);
    }

    /// <summary>Deletes the mails that are too old or too many, and lists the files that stay, newest first.</summary>
    public List<string> Prune()
    {
        long now = Clock();
        foreach (string file in Files("mail", ".tmp")) // of a process that died while it wrote
            if ((File.GetLastWriteTimeUtc(file) - DateTime.UnixEpoch).TotalSeconds < now / 1_000_000 - 60) Delete(file);
        string oldest = $"{now - KeepSeconds * 1_000_000:D16}-";
        var stay = new List<string>();
        long size = 0;
        foreach (string file in Files("mail", ".json").AsEnumerable().Reverse())
        {
            var info = new FileInfo(file);
            size += info.Exists ? info.Length : 0;
            if (stay.Count >= MaxMails || size > MaxBytes || string.CompareOrdinal(Path.GetFileName(file), oldest) < 0) Delete(file);
            else stay.Add(file);
        }
        return stay;
    }

    // -----------------------------------------------------------------------------------------------------------------
    // Runs of scheduled tasks

    /// <summary>How a task's last run that ended went: when it started in Unix seconds, and an error when it failed.</summary>
    public sealed record LastRun(long StartedAt, double? DurationMs, string? Error)
    {
        /// <summary>A run that started at <paramref name="startedAt"/> (<see cref="Now"/>) and ended just now.</summary>
        public static LastRun Ended(long startedAt, TimeSpan took, Exception? failed) =>
            new(startedAt / 1_000_000, Profiler.Round(took.TotalMilliseconds), failed is null ? null : Mask.Message(failed));

        public string Status => Error is null ? "ran" : "failed";

        public Dictionary<string, object?> ToMap() => new() { ["startedAt"] = StartedAt, ["status"] = Status, ["durationMs"] = DurationMs, ["error"] = Error };
    }

    /// <summary>What is known of a task's runs; Last is null when none ended.</summary>
    public sealed record TaskState(bool Running, LastRun? Last);

    /// <summary>
    /// What schedules/run takes: the task's position and name, so that the id of a task that was moved or renamed since finds
    /// nothing rather than another one.
    /// </summary>
    public static string TaskId(int index, string name) => index.ToString(CultureInfo.InvariantCulture) + ":" + name;

    /// <summary>A key for each task that stays the same when another one is added or moved: its name, and which one of that name.</summary>
    public static List<string> TaskKeys(IEnumerable<string> names)
    {
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        return names.Select(name =>
        {
            int nth = seen[name] = seen.GetValueOrDefault(name) + 1;
            return Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes(name + "\n" + nth.ToString(CultureInfo.InvariantCulture))));
        }).ToList();
    }

    /// <summary>
    /// A run that goes on. It holds a lock that the system gives back when this process dies, so a run that never ends isn't
    /// taken for one that goes on.
    /// </summary>
    public sealed class Run
    {
        private readonly Activity _store;
        private readonly FileStream _lock;
        private readonly string _task, _at;

        internal Run(Activity store, FileStream held, string task, string at) => (_store, _lock, _task, _at) = (store, held, task, at);

        /// <summary>Notes how it ended. <paramref name="tasks"/> are the keys of all tasks there are: others are forgotten.</summary>
        public void Ended(LastRun last, IReadOnlyCollection<string> tasks)
        {
            try { _store.Remember(_task, new Noted(_at, last.DurationMs, last.Error), tasks); }
            catch (Exception) { /* see above */ }
            finally
            {
                Delete(_lock.Name);
                _lock.Dispose();
                Delete(_lock.Name); // Windows deletes no file that is open
            }
        }
    }

    /// <summary>Notes that the task with this key starts; null when that can't be kept.</summary>
    public Run? RunStarted(string task)
    {
        try
        {
            if (Folder("runs") is not { } folder) return null;
            string at = Stamp(Clock());
            if (LockSoon(Path.Combine(folder, $"{at}-{task}.run")) is not { } held) return null;
            held.WriteByte((byte)'1'); // empty: not locked yet
            held.Flush();
            return new Run(this, held, task, at);
        }
        catch (Exception) { return null; }
    }

    /// <summary>What is known of each task's runs, by key.</summary>
    public Dictionary<string, TaskState> Runs()
    {
        var (going, dead, _) = Marks();
        var all = Newest(LastRuns(), dead).ToDictionary(e => e.Key, e => new TaskState(false,
            new LastRun(long.Parse(e.Value.At.AsSpan(0, 16), CultureInfo.InvariantCulture) / 1_000_000, e.Value.DurationMs, e.Value.Error)), StringComparer.Ordinal);
        foreach (string task in going) all[task] = new TaskState(true, all.GetValueOrDefault(task)?.Last);
        return all;
    }

    /// <summary>
    /// Takes the lock of Run now for the task with this key; null while somebody else has it. Without a folder for locks there
    /// is none to wait for.
    /// </summary>
    public IDisposable? Once(string task)
    {
        try { return Folder("runs") is { } folder ? Lock(Path.Combine(folder, task + ".lock")) : new MemoryStream(); }
        catch (Exception) { return new MemoryStream(); }
    }

    /// <summary>A run that ended, as schedule.json has it: At is its <see cref="Stamp"/>.</summary>
    private sealed record Noted(string At, double? DurationMs, string? Error);

    private void Remember(string task, Noted run, IReadOnlyCollection<string> tasks)
    {
        using var held = LockSoon(At("schedule.lock"));
        if (held is null) return;
        var (_, dead, gone) = Marks();
        var all = Newest(Newest(LastRuns(), dead), new() { [task] = run });
        Write(At("schedule.json"), all.Where(e => tasks.Contains(e.Key)).ToDictionary(e => e.Key, e => (object?)new Dictionary<string, object?>
        {
            ["at"] = e.Value.At, ["status"] = e.Value.Error is null ? "ran" : "failed", ["durationMs"] = e.Value.DurationMs, ["error"] = e.Value.Error
        }, StringComparer.Ordinal));
        foreach (string file in gone) Delete(file);
    }

    private static readonly Regex Mark = new(@"\A([0-9]{16}-[0-9a-f]{8})-([0-9a-f]{40})\.run\z", RegexOptions.CultureInvariant);

    /// <summary>What schedule.json says; what can't be read isn't there.</summary>
    private Dictionary<string, Noted> LastRuns()
    {
        var runs = new Dictionary<string, Noted>(StringComparer.Ordinal);
        foreach (var (task, value) in Read(At("schedule.json")) ?? new())
        {
            if (value is not Dictionary<string, object?> run || run.GetValueOrDefault("at") is not string at || !Regex.IsMatch(at, @"\A[0-9]{16}-[0-9a-f]{8}\z")) continue;
            string? error = run.GetValueOrDefault("error") as string;
            if (run.GetValueOrDefault("status") as string != (error is null ? "ran" : "failed")) continue;
            runs[task] = new Noted(at, run.GetValueOrDefault("durationMs") is { } ms and (int or long or double) ? Convert.ToDouble(ms, CultureInfo.InvariantCulture) : null, error);
        }
        return runs;
    }

    /// <summary>Of each task the run that started last.</summary>
    private static Dictionary<string, Noted> Newest(Dictionary<string, Noted> runs, Dictionary<string, Noted> others)
    {
        foreach (var (task, run) in others)
            if (!runs.TryGetValue(task, out var had) || string.CompareOrdinal(run.At, had.At) > 0) runs[task] = run;
        return runs;
    }

    /// <summary>
    /// The files of runs that have no end yet: the tasks whose process still holds one, the last run of tasks whose process is
    /// gone, and the files of those.
    /// </summary>
    private (HashSet<string> Going, Dictionary<string, Noted> Dead, List<string> Gone) Marks()
    {
        var going = new HashSet<string>(StringComparer.Ordinal);
        var dead = new Dictionary<string, Noted>(StringComparer.Ordinal);
        var gone = new List<string>();
        foreach (string file in Files("runs", ".run"))
        {
            var m = Mark.Match(Path.GetFileName(file));
            if (!m.Success || Held(file) is not { } held) continue; // it ended just now, or it is about to be locked
            if (held) going.Add(m.Groups[2].Value);
            else
            {
                Newest(dead, new() { [m.Groups[2].Value] = new Noted(m.Groups[1].Value, null, TaskDied) });
                gone.Add(file);
            }
        }
        return (going, dead, gone);
    }

    // -----------------------------------------------------------------------------------------------------------------
    // Files

    /// <summary>Makes the file if needed and locks it; null at once when somebody else has it. The process's end gives it back.</summary>
    internal static FileStream? Lock(string file)
    {
        var how = new FileStreamOptions { Mode = FileMode.OpenOrCreate, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) how.UnixCreateMode = PrivateFiles.FileMode;
        try { return new FileStream(file, how); }
        catch (IOException e) when (e is not (DirectoryNotFoundException or FileNotFoundException or PathTooLongException)) { return null; }
    }

    /// <summary>As <see cref="Lock"/>, tried for half a second: enough on a busy computer, and the task isn't held up for longer.</summary>
    private static FileStream? LockSoon(string file)
    {
        for (var watch = Stopwatch.StartNew(); ;)
        {
            if (Lock(file) is { } held) return held;
            if (watch.ElapsedMilliseconds >= 500) return null;
            Thread.Sleep(5);
        }
    }

    /// <summary>Whether a process has the file locked; null when it is gone, or empty: not locked yet.</summary>
    private static bool? Held(string file)
    {
        try
        {
            if (new FileInfo(file) is not { Exists: true, LinkTarget: null }) return null;
            using var s = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete); // (many may look at once)
            return s.Length > 0 && File.Exists(file) ? false : null;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException) { return null; }
        catch (IOException) { return true; }
    }

    private string At(string file) => Path.Combine(_dir, file);

    /// <summary>The store's folder, or one in it, that only this user can open, made if needed; null when there can't be one.</summary>
    private string? Folder(string? name)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_dir)!);
        foreach (string d in name is null ? new[] { _dir } : new[] { _dir, At(name) })
        {
            PrivateFiles.EnsureDir(d);
            if (!OperatingSystem.IsWindows() && new DirectoryInfo(d).LinkTarget is null) File.SetUnixFileMode(d, PrivateFiles.DirMode);
            if (!IsPrivate(d)) return null;
        }
        return name is null ? _dir : At(name);
    }

    /// <summary>Whether it is a folder of this account's (not a link) that no other account can write to.</summary>
    private static bool IsPrivate(string dir)
    {
        if (new DirectoryInfo(dir) is not { Exists: true, LinkTarget: null }) return false;
        if (OperatingSystem.IsWindows()) return true; // the folder's access list applies
        if ((File.GetUnixFileMode(dir) & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0) return false;
        try
        {
            File.SetUnixFileMode(dir, PrivateFiles.DirMode); // only its owner can (and root, whose files are nobody else's)
            return true;
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException) { return false; }
    }

    /// <summary>A name that sorts by time: 16 digits of microseconds, and something that no other has.</summary>
    private static string Stamp(long at) => $"{at:D16}-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4))}";

    /// <summary>The files of a folder with this ending, oldest first.</summary>
    private List<string> Files(string folder, string end)
    {
        try { return Directory.GetFiles(At(folder)).Where(f => f.EndsWith(end, StringComparison.Ordinal)).OrderBy(f => f, StringComparer.Ordinal).ToList(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return new(); } // no such folder yet
    }

    private static void Delete(string file)
    {
        try { File.Delete(file); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* next time */ }
    }

    private static void Write(string file, Dictionary<string, object?> value) => PrivateFiles.ReplaceAllText(file, LynJson.Stringify(value));

    private static long? Whole(Dictionary<string, object?> of, string key) => of.GetValueOrDefault(key) is { } n and (int or long) ? Convert.ToInt64(n, CultureInfo.InvariantCulture) : null;

    /// <summary>A JSON object from a file; null when there is none. (A link or a pipe that somebody put there isn't read.)</summary>
    private static Dictionary<string, object?>? Read(string file)
    {
        try { return new FileInfo(file) is { Exists: true, LinkTarget: null, Length: > 0 } ? LynJson.Parse(File.ReadAllText(file)) as Dictionary<string, object?> : null; }
        catch (Exception) { return null; }
    }
}
