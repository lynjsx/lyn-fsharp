using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using LynServer.Db;
using LynServer.Queue;
using LynServer.Util;
using LynServer.Env;
using Activity = LynServer.Studio.Activity;

namespace LynServer.Schedule;

/// <summary>
/// Zero-dependency 5-field Cron Task Scheduler (`lynfs schedule:list|run|work`) with overlap locks.
/// Entries are read as wall-clock time in <see cref="TimeZone"/> (the machine's zone unless set). Around a
/// daylight-saving change an entry whose minute and hour are both fixed (e.g. `30 1 * * *`) runs once: not a
/// second time in the hour the clocks repeat, and late (in the first minute after the jump) rather than never
/// when its time was skipped. Entries with `*` in the minute or hour run on every real minute or hour.
/// </summary>
public static class LynSchedule
{
    public sealed class ScheduledTask
    {
        public string Name { get; }
        public string Expression { get; }
        public Action Action { get; }
        public bool WithoutOverlapping { get; private set; }

        internal readonly CronTime Time;
        private int _going, _locked;
        private volatile Activity.LastRun? _last;

        public ScheduledTask(string name, string expression, Action action) : this(name, expression, action, null) { }

        internal ScheduledTask(string name, string expression, Action action, string? problem)
        {
            Name = name;
            Expression = expression;
            Action = action;
            Time = new CronTime(expression, problem);
        }

        /// <summary>Skips a run while the one before it still goes on in this process.</summary>
        public ScheduledTask PreventOverlap() { WithoutOverlapping = true; return this; }

        /// <summary>Why the scheduler never runs it: its expression, or the zone it is read in, can't be read. Null when it can.</summary>
        public string? Problem => Time.Problem ?? ZoneProblem();

        /// <summary>The next minute after <paramref name="now"/> that it is due in; null when there is none within four years.</summary>
        public DateTimeOffset? NextRun(DateTimeOffset now) => Problem is null ? Time.Next(now, TimeZone) : null;

        /// <summary>Whether a run of it goes on in this process.</summary>
        public bool IsRunning => Volatile.Read(ref _going) > 0;

        /// <summary>Its last run in this process that ended.</summary>
        internal Activity.LastRun? Last { get => _last; set => _last = value; }

        internal bool Lock() => !WithoutOverlapping || Interlocked.CompareExchange(ref _locked, 1, 0) == 0;

        internal void Unlock() => Volatile.Write(ref _locked, 0);

        /// <summary>
        /// Runs it, and notes for Studio that it runs and how it ended. A transaction it left open is rolled back. The caller has
        /// its <see cref="Lock"/>, which is given back here (then <paramref name="released"/> is called), before it shows as
        /// ended: who sees that may run it again.
        /// </summary>
        internal void Run(Action? released = null)
        {
            bool held = true;
            void Release()
            {
                if (!held) return;
                held = false; // (once: somebody else may have it by then)
                Unlock();
                released?.Invoke();
            }
            try
            {
                var tasks = Tasks();
                int at = tasks.IndexOf(this);
                var run = at < 0 ? null : Activity.Keeping()?.RunStarted(Keys(tasks)[at]);
                long started = Activity.Now();
                var clock = Stopwatch.StartNew();
                Exception? failed = null;
                Interlocked.Increment(ref _going);
                var open = LynDb.OpenTransactions();
                try { Action(); }
                catch (Exception e)
                {
                    failed = e;
                    throw;
                }
                finally
                {
                    LynDb.RollBackAllBut(open);
                    Release();
                    Last = Activity.LastRun.Ended(started, clock.Elapsed, failed);
                    Interlocked.Decrement(ref _going);
                    run?.Ended(Last, Keys(Tasks()));
                }
            }
            finally { Release(); }
        }
    }

    /// <summary>The keys that Studio's <see cref="Activity"/> knows the tasks by, in their order.</summary>
    internal static List<string> Keys(IEnumerable<ScheduledTask> tasks) => Activity.TaskKeys(tasks.Select(t => t.Name));

    private static readonly List<ScheduledTask> TaskList = new();
    private static readonly object LockObj = new();
    private static TimeZoneInfo? _timeZone;
    private static string? _zoneProblem;

    /// <summary>
    /// The zone cron entries are read in: UseTimeZone / TimeZone if set, else LYN_SCHEDULE_TZ (an IANA or Windows
    /// zone id), else the machine's local zone. Reading it throws when the one that was asked for doesn't exist: then no task runs,
    /// and each says so.
    /// </summary>
    public static TimeZoneInfo TimeZone
    {
        get => _zoneProblem is { } problem ? throw new InvalidOperationException(problem) : _timeZone ?? EnvZone() ?? TimeZoneInfo.Local;
        set => (_timeZone, _zoneProblem) = (value, null);
    }

    private static TimeZoneInfo? EnvZone()
    {
        string? id = LynEnv.Get("LYN_SCHEDULE_TZ");
        if (string.IsNullOrWhiteSpace(id)) return null;
        return Zone(id) ?? throw new InvalidOperationException($"LYN_SCHEDULE_TZ: unknown time zone '{id.Trim()}'");
    }

    private static TimeZoneInfo? Zone(string? id) => TimeZoneInfo.TryFindSystemTimeZoneById((id ?? "").Trim(), out var zone) ? zone : null;

    private static string? ZoneProblem()
    {
        try
        {
            _ = TimeZone;
            return null;
        }
        catch (InvalidOperationException e) { return e.Message; }
    }

    /// <summary>Reads entries in an IANA or Windows zone id, e.g. "America/New_York". One that doesn't exist is named on stderr, and
    /// no task runs (they would at another time than the app wants).</summary>
    public static void UseTimeZone(string id)
    {
        _timeZone = Zone(id);
        _zoneProblem = _timeZone is null ? $"unknown time zone '{id}'" : null;
        if (_zoneProblem is not null) Console.Error.WriteLine($"[lyn] the scheduled tasks never run: {LynServer.Http.LynResponse.LogBlock(_zoneProblem)}");
    }

    public static List<ScheduledTask> Tasks() { lock (LockObj) return new List<ScheduledTask>(TaskList); }

    /// <summary>
    /// Registers a task. The expression has five fields (minute, hour, day of the month, month, day of the week: 0 and 7 are
    /// Sunday), each <c>*</c>, a number, a range (<c>1-5</c>), a step (<c>*/10</c>, <c>8-18/2</c>), or several of them with commas.
    /// One that can't be read is named on stderr, and its task never runs.
    /// </summary>
    public static ScheduledTask Cron(string name, string expression, Action action) => Add(new ScheduledTask(name, expression, action));

    private static ScheduledTask Add(ScheduledTask t)
    {
        lock (LockObj) TaskList.Add(t);
        if (t.Time.Problem is { } problem) Console.Error.WriteLine($"[lyn] the scheduled task '{LynServer.Http.LynResponse.LogBlock(t.Name)}' never runs: {LynServer.Http.LynResponse.LogBlock(problem)}");
        return t;
    }

    public static ScheduledTask Call(string name, string expression, Action action) => Cron(name, expression, action);

    public static ScheduledTask Job(string name, string expression, string jobName, Dictionary<string, object?>? payload = null) =>
        Cron(name, expression, () => LynQueue.Dispatch(jobName, payload));

    /// <summary>
    /// Runs a command (no shell). A missing or non-executable binary, a non-zero exit code and a run longer than
    /// <paramref name="timeoutSeconds"/> (the process tree is then killed) all fail the task with an error naming it.
    /// </summary>
    public static ScheduledTask Command(string name, string expression, string fileName, string arguments = "", int timeoutSeconds = 3600) =>
        Cron(name, expression, () =>
        {
            ChildProcess.Result r;
            try
            {
                r = ChildProcess.Run(new ProcessStartInfo(ChildProcess.InstalledOrHere(fileName), arguments), null, TimeSpan.FromSeconds(Math.Max(1, timeoutSeconds)));
            }
            catch (Exception ex) when (ex is InvalidOperationException or TimeoutException)
            {
                throw new InvalidOperationException($"Scheduled command '{name}' failed: {ex.Message}", ex);
            }
            if (r.ExitCode != 0)
            {
                string err = r.Stderr.Trim();
                throw new InvalidOperationException(
                    $"Scheduled command '{name}' ({fileName}) exited with code {r.ExitCode}" + (err.Length > 0 ? ": " + err[..Math.Min(err.Length, 300)] : ""));
            }
        });

    public static ScheduledTask EveryMinute(string name, Action action) => Cron(name, "* * * * *", action);
    public static ScheduledTask EveryFiveMinutes(string name, Action action) => Cron(name, "*/5 * * * *", action);
    public static ScheduledTask Hourly(string name, int minute, Action action) => Cron(name, $"{minute} * * * *", action);

    public static ScheduledTask DailyAt(string name, string hhmm, Action action) => At(name, hhmm, "*", action);

    public static ScheduledTask Weekly(string name, int dayOfWeek, string hhmm, Action action) => At(name, hhmm, dayOfWeek.ToString(CultureInfo.InvariantCulture), action);

    private static readonly Regex TimeOfDay = new(@"\A\s*([0-9]{1,2})\s*:\s*([0-9]{1,2})\s*\z", RegexOptions.CultureInvariant);

    /// <summary>As with <see cref="Cron"/>, a time that can't be read is the task's problem, not the app's.</summary>
    private static ScheduledTask At(string name, string hhmm, string dayOfWeek, Action action)
    {
        var m = TimeOfDay.Match(hhmm ?? "");
        return m.Success ? Cron(name, $"{int.Parse(m.Groups[2].Value)} {int.Parse(m.Groups[1].Value)} * * {dayOfWeek}", action)
            : Add(new ScheduledTask(name, hhmm ?? "", action, $"\"{hhmm}\" isn't a time of day like 09:30"));
    }

    /// <summary>Plain wall-clock match of the fields of <paramref name="time"/> as given (no DST rules).</summary>
    public static bool Matches(string expression, DateTimeOffset time) => new CronTime(expression).Matches(time.DateTime);

    /// <summary>
    /// True if the entry should run in the minute containing the instant <paramref name="at"/>, read as wall-clock
    /// time in <paramref name="zone"/> (default <see cref="TimeZone"/>), with the daylight-saving rules above.
    /// </summary>
    public static bool IsDue(string expression, DateTimeOffset at, TimeZoneInfo? zone = null) => new CronTime(expression).IsDue(at, zone ?? TimeZone);

    public static List<ScheduledTask> DueTasks(DateTimeOffset? time = null)
    {
        var now = time ?? DateTimeOffset.UtcNow;
        if (ZoneProblem() is not null) return new(); // (each task's Problem)
        var zone = TimeZone;
        return Tasks().Where(t => t.Time.IsDue(now, zone)).ToList();
    }

    /// <summary>Names of the tasks that threw (a Command's non-zero exit, a timeout...) in the last RunDue.</summary>
    public static IReadOnlyList<string> LastFailures { get; private set; } = Array.Empty<string>();

    /// <summary>
    /// Runs the tasks due now and returns the names of those that completed. A task that throws is logged to
    /// stderr and listed in <see cref="LastFailures"/>, as is one whose expression can't be read; the others still run.
    /// </summary>
    public static List<string> RunDue(DateTimeOffset? time = null)
    {
        var ran = new List<string>();
        var failed = new List<string>();
        // One whose time can't be told is this task's problem: it is said, and the others run
        foreach (var t in Tasks())
        {
            if (t.Problem is not { } problem) continue;
            failed.Add(t.Name);
            Console.Error.WriteLine($"[lyn] scheduled task '{LynServer.Http.LynResponse.LogBlock(t.Name)}' failed: {LynServer.Http.LynResponse.LogBlock(problem)}");
        }
        foreach (var t in DueTasks(time))
        {
            if (!t.Lock()) continue;
            try
            {
                t.Run();
                ran.Add(t.Name);
            }
            catch (Exception e)
            {
                failed.Add(t.Name);
                Console.Error.WriteLine($"[lyn] scheduled task '{t.Name}' failed: {LynServer.Http.LynResponse.LogBlock(e.Message)}");
            }
        }
        LastFailures = failed;
        return ran;
    }

    /// <summary>
    /// Runs one task once, now, whatever its expression says: for Studio's Run now. A <see cref="ScheduledTask.PreventOverlap"/>
    /// task isn't run while it still is: false. <paramref name="starts"/> is called when it may run. What the task throws comes out.
    /// </summary>
    /// <param name="released">Called when it may be run again, just before it shows as ended</param>
    internal static bool RunNow(ScheduledTask t, Action? starts = null, Action? released = null)
    {
        if (!t.Lock()) return false;
        try { starts?.Invoke(); }
        catch
        {
            t.Unlock();
            throw;
        }
        t.Run(released);
        return true;
    }

    public static void Reset()
    {
        lock (LockObj) TaskList.Clear();
        _timeZone = null;
        _zoneProblem = null;
        LastFailures = Array.Empty<string>();
    }

    /// <summary>A cron expression, read once: which minutes, hours and days it names, as bits.</summary>
    internal sealed class CronTime
    {
        private static readonly (string Name, int First, int Last)[] Fields =
        {
            ("minute", 0, 59), ("hour", 0, 23), ("day of the month", 1, 31), ("month", 1, 12), ("day of the week", 0, 7)
        };
        private static readonly Regex Part = new(@"\A(?:\*|([0-9]{1,9})(?:-([0-9]{1,9}))?)(?:/([0-9]{1,9}))?\z", RegexOptions.CultureInvariant);

        private readonly ulong[] _in = new ulong[5];
        private readonly bool _fixedTime;

        /// <summary>Why it can't be read; such an expression matches nothing.</summary>
        public string? Problem { get; }

        /// <param name="problem">Why it can't be read, when that is known already</param>
        public CronTime(string expression, string? problem = null)
        {
            Problem = problem;
            if (problem is not null) return;
            string[] fields = expression.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            Problem = fields.Length != 5 ? $"\"{expression}\" isn't five fields (minute, hour, day of the month, month, day of the week)"
                : fields.Select(Read).FirstOrDefault(p => p is not null);
            if (Problem is not null) return;
            _fixedTime = !fields[0].StartsWith('*') && !fields[1].StartsWith('*');
            if ((_in[4] & 1UL << 7) != 0) _in[4] |= 1; // 7 is Sunday too
        }

        private string? Read(string field, int i)
        {
            var (name, first, last) = Fields[i];
            foreach (string part in field.Split(','))
            {
                var m = Part.Match(part);
                int? Number(int group) => m.Groups[group].Success ? int.Parse(m.Groups[group].Value, CultureInfo.InvariantCulture) : null;
                int? from = Number(1), to = Number(2), step = Number(3);
                if (!m.Success || step is not null && from is not null && to is null) return $"the {name} \"{part}\" can't be read";
                foreach (int? n in new[] { from, to })
                    if (n < first || n > last) return $"the {name} {n} isn't between {first} and {last}";
                if (from > to) return $"the {name} {part} ends before it starts";
                if (step == 0) return $"the {name} {part} has the step 0";
                for (int n = from ?? first; n <= (to ?? from ?? last); n++)
                    if ((n - (from ?? 0)) % (step ?? 1) == 0) _in[i] |= 1UL << n;
            }
            return null;
        }

        private bool Has(int field, int n) => (_in[field] >> n & 1) != 0;

        private bool MatchesDay(DateTime day) => Has(2, day.Day) && Has(3, day.Month) && Has(4, (int)day.DayOfWeek);

        /// <summary>Whether the wall-clock time is one it names.</summary>
        public bool Matches(DateTime wall) => Problem is null && Has(0, wall.Minute) && Has(1, wall.Hour) && MatchesDay(wall);

        public bool IsDue(DateTimeOffset at, TimeZoneInfo tz)
        {
            if (Problem is not null) return false;
            // The second pass through a repeated hour: a fixed-time entry already ran in the first one
            if (Matches(TimeZoneInfo.ConvertTime(at, tz).DateTime)) return !(_fixedTime && InRepeatedHour(at, tz));
            return _fixedTime && MatchesSkippedTime(at, tz);
        }

        /// <summary>The first minute after <paramref name="now"/> that it is due in, or null when there is none within four years.</summary>
        public DateTimeOffset? Next(DateTimeOffset now, TimeZoneInfo tz)
        {
            var end = now.AddYears(4);
            for (var t = DateTimeOffset.FromUnixTimeSeconds((now.ToUnixTimeSeconds() / 60 + 1) * 60); t <= end;)
            {
                var day = TimeZoneInfo.ConvertTime(t, tz).DateTime;
                // A day that can't match is skipped whole. The day after one that can isn't: its first minute may be the one
                // after a change of the clocks, where a task of the skipped minutes runs
                if (MatchesDay(day) || MatchesDay(day.AddDays(-1)))
                {
                    if (IsDue(t, tz)) return TimeZoneInfo.ConvertTime(t, tz);
                    t = t.AddMinutes(1);
                    continue;
                }
                var midnight = t + (TimeSpan.FromDays(1) - day.TimeOfDay);
                var there = TimeZoneInfo.ConvertTime(midnight, tz).DateTime;
                // The clocks went forward that day, so this is an hour late: back to the first minute of the day
                if (there.Date > day.Date && TimeZoneInfo.ConvertTime(midnight - there.TimeOfDay, tz).DateTime.Date > day.Date) midnight -= there.TimeOfDay;
                t = midnight;
            }
            return null;
        }

        /// <summary>The clocks went back within the last 3 hours and <paramref name="at"/> is in the stretch they
        /// repeat: the same wall-clock time already happened once with the earlier offset.</summary>
        private static bool InRepeatedHour(DateTimeOffset at, TimeZoneInfo tz)
        {
            var tr = TransitionBefore(at, tz);
            if (tr is null) return false;
            var (instant, delta, _) = tr.Value;
            return delta < TimeSpan.Zero && at >= instant && at < instant - delta;
        }

        /// <summary>In the first minute after the clocks went forward: true if the entry's time fell in the wall-clock
        /// minutes that were skipped, so it runs late rather than not at all that day.</summary>
        private bool MatchesSkippedTime(DateTimeOffset at, TimeZoneInfo tz)
        {
            var tr = TransitionBefore(at, tz);
            if (tr is null) return false;
            var (instant, delta, offsetBefore) = tr.Value;
            if (delta <= TimeSpan.Zero || at < instant || at >= instant.AddMinutes(1)) return false;
            // The skipped wall-clock minutes: (instant + old offset) up to the jump, read as plain fields
            var wall = instant.UtcDateTime + offsetBefore;
            var end = wall + delta;
            for (; wall < end; wall = wall.AddMinutes(1))
            {
                if (Matches(wall)) return true;
            }
            return false;
        }

        /// <summary>
        /// The offset change of <paramref name="tz"/> in the 3 hours up to <paramref name="at"/> (the window Vixie cron
        /// uses), found by comparing the UTC offset at instants rather than reading transition tables, which some
        /// tz databases don't list for future years. Returns (first instant with the new offset, change, old offset).
        /// </summary>
        private static (DateTimeOffset Instant, TimeSpan Delta, TimeSpan OffsetBefore)? TransitionBefore(DateTimeOffset at, TimeZoneInfo tz)
        {
            long ts = at.ToUnixTimeSeconds();
            long lo = ts - 10800;
            TimeSpan OffsetAt(long t) => tz.GetUtcOffset(DateTimeOffset.FromUnixTimeSeconds(t));
            var before = OffsetAt(lo);
            var after = OffsetAt(ts);
            if (before == after) return null;
            long hi = ts;
            while (hi - lo > 1)
            {
                long mid = lo + (hi - lo) / 2;
                if (OffsetAt(mid) == before) lo = mid;
                else hi = mid;
            }
            return (DateTimeOffset.FromUnixTimeSeconds(hi), after - before, before);
        }
    }
}
