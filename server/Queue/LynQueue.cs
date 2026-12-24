using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using LynServer.Json;
using LynServer.Runtime;

namespace LynServer.Queue;

/// <summary>
/// Durable zero-dependency Job Queue with priority, delayed jobs, uniqueKey deduplication,
/// exponential backoff retries, dead-letter failed tracking, and live UI progress broadcasting.
/// </summary>
public static class LynQueue
{
    private static readonly string[] ProgressKeys = { "id", "name", "status", "percent", "message", "attempts", "error", "result" };

    public sealed class JobContext
    {
        private readonly Manager _mgr;
        public string Id { get; }
        public string Name { get; }
        public Dictionary<string, object?> Payload { get; }
        public int Attempts { get; }

        internal JobContext(Manager mgr, Dictionary<string, object?> rec)
        {
            _mgr = mgr;
            Id = rec.GetValueOrDefault("id")?.ToString() ?? "";
            Name = rec.GetValueOrDefault("name")?.ToString() ?? "";
            Payload = rec.GetValueOrDefault("payload") as Dictionary<string, object?> ?? new Dictionary<string, object?>();
            Attempts = Convert.ToInt32(rec.GetValueOrDefault("attempts") ?? 0);
        }

        public void Progress(int percent, string message, object? result = null)
        {
            int pct = Math.Clamp(percent, 0, 100);
            _mgr.Reported(Id);
            _mgr.UpdateProgress(Id, pct, message, pct >= 100 ? "completed" : "running", result);
        }
    }

    private sealed record HandlerSpec(Func<Dictionary<string, object?>, JobContext, object?> Handler, int MaxAttempts);

    public sealed class Manager
    {
        private readonly object _lock = new();
        private readonly string? _storageDir;
        private readonly Dictionary<string, HandlerSpec> _handlers = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Dictionary<string, object?>> _jobs = new(StringComparer.Ordinal);
        private readonly List<string> _order = new();
        // Jobs this process runs now (its copy is the current one) and finished ones, oldest first
        private readonly HashSet<string> _running = new(StringComparer.Ordinal);
        private readonly Queue<string> _finished = new();
        private readonly Dictionary<string, (DateTime Time, long Size)> _seen = new(StringComparer.Ordinal);
        private long _lastRefresh;
        private static readonly Regex JobIdRe = new(@"^job_[0-9a-f]{32}\z", RegexOptions.CultureInvariant);

        /// <summary>Completed jobs kept for Progress() and Stats(); older ones are dropped, with their file.</summary>
        public const int MaxCompleted = 1000;

        internal bool InMemory => string.IsNullOrEmpty(_storageDir);

        public Manager(string? storageDir = null)
        {
            _storageDir = storageDir;
            if (!string.IsNullOrEmpty(_storageDir))
            {
                LynServer.Util.PrivateFiles.EnsureDir(_storageDir); // 0700: job payloads may be private
                lock (_lock) RefreshAll();
            }
        }

        // Several processes may share a storage directory (web and worker): whoever claims or adds a job holds its lock
        private IDisposable? LockStorage() =>
            string.IsNullOrEmpty(_storageDir) ? null : LynServer.Util.PrivateFiles.Lock(Path.Combine(_storageDir, ".lock"), TimeSpan.FromSeconds(30));

        public void Define(string name, int maxAttempts, Func<Dictionary<string, object?>, JobContext, object?> handler)
        {
            lock (_lock) _handlers[name] = new HandlerSpec(handler, Math.Max(1, maxAttempts));
        }

        public string Dispatch(string name, Dictionary<string, object?>? payload = null, long delaySeconds = 0, int priority = 0, string? uniqueKey = null)
        {
            lock (_lock)
            {
                using var held = LockStorage();
                if (!string.IsNullOrEmpty(uniqueKey))
                {
                    RefreshAll();
                    foreach (var existing in _jobs.Values)
                    {
                        string st = existing.GetValueOrDefault("status")?.ToString() ?? "";
                        if (st is "queued" or "running" && string.Equals(existing.GetValueOrDefault("unique_key")?.ToString(), uniqueKey, StringComparison.Ordinal))
                            return existing["id"]!.ToString()!;
                    }
                }

                string id = "job_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
                _handlers.TryGetValue(name, out var spec);
                long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                var rec = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["id"] = id,
                    ["name"] = name,
                    ["payload"] = payload ?? new Dictionary<string, object?>(),
                    ["priority"] = priority,
                    ["unique_key"] = uniqueKey,
                    ["status"] = "queued",
                    ["percent"] = 0,
                    ["message"] = "Queued",
                    ["attempts"] = 0,
                    ["max_attempts"] = spec?.MaxAttempts ?? 3,
                    ["available_at"] = now + delaySeconds * 1000L,
                    ["created_at"] = now,
                    ["error"] = null,
                    ["result"] = null
                };
                _jobs[id] = rec;
                _order.Add(id);
                Persist(rec);
                Publish(rec);
                return id;
            }
        }

        public void UpdateProgress(string id, int percent, string? message, string? status, object? result = null)
        {
            lock (_lock)
            {
                if (!_jobs.TryGetValue(id, out var rec)) return;
                rec["percent"] = percent;
                if (message is not null) rec["message"] = message;
                if (status is not null) rec["status"] = status;
                if (result is not null) rec["result"] = result;
                Persist(rec);
                Publish(rec);
            }
        }

        // Studio lists the progress of jobs that tell about it
        internal void Reported(string id)
        {
            lock (_lock)
                if (_jobs.TryGetValue(id, out var rec)) rec["reported"] = true;
        }

        public Dictionary<string, object?>? Progress(string id)
        {
            lock (_lock)
            {
                Refresh(id);
                if (!_jobs.TryGetValue(id, out var rec)) return null;
                var outMap = new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (string k in ProgressKeys) outMap[k] = rec.GetValueOrDefault(k);
                return outMap;
            }
        }

        public Dictionary<string, object?>? WorkNext(long? nowMs = null)
        {
            long now = nowMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            Dictionary<string, object?>? rec;
            HandlerSpec? spec;
            string id;

            lock (_lock)
            {
                using var held = LockStorage();
                rec = NextReady(now);
                if (rec is null) return null;
                id = rec["id"]!.ToString()!;
                string name = rec["name"]?.ToString() ?? "";
                if (!_handlers.TryGetValue(name, out spec) && name == LynServer.Mail.LynMail.QueueJob) spec = new HandlerSpec(LynServer.Mail.LynMail.SendQueued, 3);
                rec["status"] = "running";
                rec["attempts"] = Convert.ToInt32(rec["attempts"] ?? 0) + 1;
                rec["message"] = "Running";
                // The lease: a worker that dies leaves the job "running"; once the lease is over another worker takes it
                rec["reserved_until"] = now + LeaseMs;
                rec["reserved_at"] = now;
                rec["reserved_by"] = $"{Environment.MachineName}:{Environment.ProcessId}";
                // Other workers see the claim in the file: without it the job would run twice, so this one may fail
                Persist(rec, required: true);
                _running.Add(id);
                Publish(rec);
            }

            // While the handler runs, this worker keeps renewing its lease
            using var heartbeat = string.IsNullOrEmpty(_storageDir) ? null : new Timer(_ =>
            {
                lock (_lock)
                {
                    if (!_running.Contains(id)) return;
                    rec["reserved_until"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + LeaseMs;
                    Persist(rec);
                }
            }, null, Math.Max(1000, LeaseMs / 3), Math.Max(1000, LeaseMs / 3));

            try
            {
                if (spec is null) throw new InvalidOperationException($"No queue handler registered for '{rec["name"]}'");
                var ctx = new JobContext(this, rec);
                object? result = spec.Handler(ctx.Payload, ctx);
                lock (_lock)
                {
                    rec["status"] = "completed";
                    rec["percent"] = 100;
                    rec["message"] = "Completed";
                    rec["result"] = result;
                    rec["error"] = null;
                    ForgetError(rec);
                    ForgetClaim(rec);
                    Persist(rec);
                    _running.Remove(id);
                    Publish(rec);
                    var progress = Progress(id);
                    Finished(id);
                    return progress;
                }
            }
            catch (Exception ex)
            {
                // Progress goes to browsers: they get no exception text (paths, SQL, addresses), in development neither, where a
                // tunnel or the network brings other visitors. HttpError and ValidationError are written for them.
                string shown = ex is LynErrors.HttpError or LynErrors.ValidationError ? ex.Message : "The job failed";
                if (shown != ex.Message)
                    Console.Error.WriteLine($"[lyn] job {id} ({LynServer.Http.LynResponse.LogSafe(rec["name"]?.ToString(), 100)}) failed: {LynServer.Http.LynResponse.LogBlock(ex.ToString())}");
                lock (_lock)
                {
                    int attempts = Convert.ToInt32(rec["attempts"] ?? 1);
                    int maxAttempts = Convert.ToInt32(rec["max_attempts"] ?? 3);
                    rec["error"] = shown;
                    rec["error_detail"] = ex.Message;
                    rec["error_class"] = ex.GetType().FullName;
                    string trace = ex.ToString();
                    rec["trace"] = trace.Length > MaxTrace ? trace[..MaxTrace] + "..." : trace;
                    ForgetClaim(rec);
                    if (attempts < maxAttempts)
                    {
                        long backoffMs = (long)Math.Pow(2, Math.Min(attempts, 30)) * 1000L;
                        rec["status"] = "queued";
                        rec["available_at"] = now + backoffMs;
                        rec["message"] = $"Retrying ({attempts}/{maxAttempts})";
                    }
                    else
                    {
                        rec["status"] = "failed";
                        rec["message"] = "Failed: " + shown;
                    }
                    Persist(rec);
                    _running.Remove(id);
                    Publish(rec);
                    return Progress(id);
                }
            }
        }

        private const int MaxTrace = 8_000;

        // What an attempt left in the record; for the app and Studio, never in job status answers and progress events
        private static void ForgetError(Dictionary<string, object?> rec)
        {
            foreach (string key in new[] { "error_detail", "error_class", "trace" }) rec.Remove(key);
        }

        private static void ForgetClaim(Dictionary<string, object?> rec)
        {
            foreach (string key in new[] { "reserved_until", "reserved_at", "reserved_by" }) rec.Remove(key);
        }

        private Dictionary<string, object?>? NextReady(long now)
        {
            bool refreshed = string.IsNullOrEmpty(_storageDir);
            if (!refreshed && Environment.TickCount64 - _lastRefresh > 1000) { RefreshAll(); refreshed = true; }
            while (true)
            {
                var ready = _order
                    .Select(id => _jobs.GetValueOrDefault(id))
                    .Where(j => j is not null && (IsDue(j, now) || LeaseExpired(j, now)))
                    .OrderByDescending(j => Convert.ToInt32(j!.GetValueOrDefault("priority") ?? 0))
                    .FirstOrDefault();
                if (ready is null)
                {
                    if (refreshed) return null;
                    RefreshAll();
                    refreshed = true;
                    continue;
                }
                // Another worker may have taken it since it was last read
                if (!Refresh(ready["id"]!.ToString()!)) return ready;
            }
        }

        private static bool IsDue(Dictionary<string, object?> j, long now) =>
            j.GetValueOrDefault("status")?.ToString() == "queued" && Convert.ToInt64(j.GetValueOrDefault("available_at") ?? 0) <= now;

        // "running" in the file, but no worker has renewed the lease: the worker died
        private bool LeaseExpired(Dictionary<string, object?> j, long now) =>
            j.GetValueOrDefault("status")?.ToString() == "running" && j.GetValueOrDefault("reserved_until") is not null
            && !_running.Contains(j["id"]!.ToString()!) && Convert.ToInt64(j["reserved_until"]) < now;

        public int WorkAll(long? nowMs = null)
        {
            int count = 0;
            while (WorkNext(nowMs) is not null) count++;
            return count;
        }

        public List<Dictionary<string, object?>> Failed()
        {
            lock (_lock)
            {
                RefreshAll();
                return _jobs.Values.ToList().Where(j => j.GetValueOrDefault("status")?.ToString() == "failed")
                    .Select(j =>
                    {
                        var p = Progress(j["id"]!.ToString()!)!;
                        p["error"] = j.GetValueOrDefault("error_detail") ?? p["error"]; // for the app and Studio, not browsers
                        return p;
                    }).ToList();
            }
        }

        /// <summary>
        /// Queues a failed job again. False for any other job: a queued or running one would run twice.
        /// <paramref name="force"/> also takes a job left "running" by a worker that died.
        /// </summary>
        public bool Retry(string id, bool force = false)
        {
            lock (_lock)
            {
                using var held = LockStorage();
                Refresh(id);
                if (!_jobs.TryGetValue(id, out var rec) || _running.Contains(id)) return false;
                string status = rec.GetValueOrDefault("status")?.ToString() ?? "";
                if (status != "failed" && !(force && status == "running")) return false;
                rec["status"] = "queued";
                rec["attempts"] = 0;
                rec["error"] = null;
                ForgetError(rec);
                ForgetClaim(rec);
                rec["percent"] = 0;
                rec["message"] = "Re-queued";
                rec["available_at"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                Persist(rec);
                Publish(rec);
                return true;
            }
        }

        public Dictionary<string, object?> Stats()
        {
            lock (_lock)
            {
                RefreshAll();
                int queued = 0, running = 0, completed = 0, failed = 0;
                foreach (var j in _jobs.Values)
                {
                    switch (j.GetValueOrDefault("status")?.ToString())
                    {
                        case "queued": queued++; break;
                        case "running": running++; break;
                        case "completed": completed++; break;
                        case "failed": failed++; break;
                    }
                }
                var recent = _order.TakeLast(25).Reverse().Select(id => Progress(id)).Where(p => p is not null).ToList();
                return new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["queued"] = queued,
                    ["running"] = running,
                    ["completed"] = completed,
                    ["failed"] = failed,
                    ["total"] = _jobs.Count,
                    ["jobs"] = recent
                };
            }
        }

        /// <summary>Puts every failed job back in the queue, with all its attempts, and says how many there were.</summary>
        public int RetryAll() => FailedIds().Count(id => Retry(id));

        /// <summary>Deletes a failed job. False when no failed job has this id.</summary>
        public bool Forget(string id)
        {
            lock (_lock)
            {
                using var held = LockStorage();
                Refresh(id);
                if (_jobs.GetValueOrDefault(id)?.GetValueOrDefault("status")?.ToString() != "failed") return false;
                if (!string.IsNullOrEmpty(_storageDir)) File.Delete(Path.Combine(_storageDir, id + ".json"));
                _jobs.Remove(id);
                _order.Remove(id);
                _seen.Remove(id);
                return true;
            }
        }

        /// <summary>Deletes every failed job and says how many there were.</summary>
        public int ForgetAll() => FailedIds().Count(Forget);

        private List<string> FailedIds()
        {
            lock (_lock) { return WithStatus("failed").Select(j => j["id"]!.ToString()!).ToList(); }
        }

        // Up to date with the storage directory: workers in other processes take jobs, finish them and add new ones
        private List<Dictionary<string, object?>> WithStatus(params string[] statuses)
        {
            RefreshAll();
            return _order.Select(id => _jobs.GetValueOrDefault(id)).OfType<Dictionary<string, object?>>()
                .Where(j => statuses.Length == 0 || statuses.Contains(j.GetValueOrDefault("status")?.ToString())).ToList();
        }

        private static long Ms(Dictionary<string, object?> j, string key) => j.GetValueOrDefault(key) is { } v ? Convert.ToInt64(v) : 0;

        private static long? Seconds(Dictionary<string, object?> j, string key) => j.GetValueOrDefault(key) is { } v ? Convert.ToInt64(v) / 1000 : null;

        // Records of lyn-fsharp 0.8 and older have no "updated_at"
        private static long Updated(Dictionary<string, object?> j) => j.GetValueOrDefault("updated_at") is null ? Ms(j, "created_at") : Ms(j, "updated_at");

        /// <summary>How many jobs wait (pending), wait for their time (delayed), run (reserved) and failed for good.</summary>
        internal Dictionary<string, object?> Counts()
        {
            lock (_lock)
            {
                long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                int pending = 0, delayed = 0, reserved = 0, failed = 0;
                foreach (var j in WithStatus())
                {
                    switch (j.GetValueOrDefault("status")?.ToString())
                    {
                        case "queued" when Ms(j, "available_at") > now: delayed++; break;
                        case "queued": pending++; break;
                        case "running": reserved++; break;
                        case "failed": failed++; break;
                    }
                }
                var queues = new Dictionary<string, object?>();
                if (pending + delayed + reserved > 0) queues["default"] = pending + delayed + reserved;
                return new Dictionary<string, object?> { ["pending"] = pending, ["delayed"] = delayed, ["reserved"] = reserved, ["failed"] = failed, ["queues"] = queues };
            }
        }

        /// <summary>The jobs that wait or run, oldest first. Times are Unix seconds.</summary>
        internal List<Dictionary<string, object?>> OpenJobs(int limit)
        {
            lock (_lock)
            {
                return WithStatus("queued", "running").OrderBy(j => Ms(j, "created_at")).Take(limit).Select(j => new Dictionary<string, object?>
                {
                    ["id"] = j["id"],
                    ["queue"] = "default",
                    ["name"] = j.GetValueOrDefault("name"),
                    ["payload"] = j.GetValueOrDefault("payload"),
                    ["attempts"] = j.GetValueOrDefault("attempts") ?? 0,
                    ["maxAttempts"] = j.GetValueOrDefault("max_attempts") ?? 3,
                    ["priority"] = j.GetValueOrDefault("priority") ?? 0,
                    ["availableAt"] = Seconds(j, "available_at") ?? 0,
                    ["reservedAt"] = Seconds(j, "reserved_at"),
                    ["reservedBy"] = j.GetValueOrDefault("reserved_by"),
                    ["uniqueKey"] = j.GetValueOrDefault("unique_key"),
                    ["lastError"] = j.GetValueOrDefault("error_detail") ?? j.GetValueOrDefault("error"),
                    ["createdAt"] = Seconds(j, "created_at") ?? 0
                }).ToList();
            }
        }

        /// <summary>The jobs that failed for good, newest first.</summary>
        internal List<Dictionary<string, object?>> FailedJobs(int limit)
        {
            lock (_lock)
            {
                return WithStatus("failed").OrderByDescending(Updated).Take(limit).Select(j => new Dictionary<string, object?>
                {
                    ["id"] = j["id"],
                    ["queue"] = "default",
                    ["name"] = j.GetValueOrDefault("name"),
                    ["payload"] = j.GetValueOrDefault("payload"),
                    ["attempts"] = j.GetValueOrDefault("attempts") ?? 0,
                    ["exception_class"] = j.GetValueOrDefault("error_class") ?? "",
                    ["error_message"] = j.GetValueOrDefault("error_detail") ?? j.GetValueOrDefault("error") ?? "",
                    ["trace"] = j.GetValueOrDefault("trace"),
                    ["failed_at"] = Updated(j) / 1000
                }).ToList();
            }
        }

        /// <summary>The progress of the jobs that reported some (JobContext.Progress), latest first.</summary>
        internal List<Dictionary<string, object?>> RecentProgress(int limit)
        {
            lock (_lock)
            {
                return WithStatus().Where(j => j.GetValueOrDefault("reported") is true).OrderByDescending(Updated).Take(limit).Select(j => new Dictionary<string, object?>
                {
                    ["jobId"] = j["id"],
                    ["queue"] = "default",
                    ["name"] = j.GetValueOrDefault("name"),
                    ["status"] = j.GetValueOrDefault("status"),
                    ["progress"] = j.GetValueOrDefault("percent") ?? 0,
                    ["message"] = j.GetValueOrDefault("message") ?? "",
                    ["result"] = j.GetValueOrDefault("result"),
                    ["error"] = j.GetValueOrDefault("error"),
                    ["updatedAt"] = Updated(j) / 1000
                }).ToList();
            }
        }

        // Jobs whose newest state couldn't be written (disk full, folder away): their files still say "running", and a job
        // that is done would run again after its lease or a restart
        private readonly HashSet<string> _unwritten = new(StringComparer.Ordinal);

        private void WriteUnwritten()
        {
            foreach (string id in _unwritten.ToList())
            {
                _unwritten.Remove(id);
                if (_running.Contains(id) || !_jobs.TryGetValue(id, out var rec)) continue;
                var info = new FileInfo(Path.Combine(_storageDir!, id + ".json"));
                // Another worker's news since then count more
                if (_seen.TryGetValue(id, out var known) && (!info.Exists || known != (info.LastWriteTimeUtc, info.Length))) continue;
                Persist(rec);
            }
        }

        private void Persist(Dictionary<string, object?> rec, bool required = false)
        {
            rec["updated_at"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (string.IsNullOrEmpty(_storageDir)) return;
            try
            {
                string id = rec["id"]!.ToString()!;
                string file = Path.Combine(_storageDir, id + ".json");
                LynServer.Util.PrivateFiles.ReplaceAllText(file, LynJson.Stringify(rec));
                var info = new FileInfo(file);
                _seen[id] = (info.LastWriteTimeUtc, info.Length);
                _unwritten.Remove(id);
            }
            catch when (!required) { _unwritten.Add(rec["id"]!.ToString()!); } // kept in memory, and written with the next look at the folder
        }

        private void RefreshAll()
        {
            if (string.IsNullOrEmpty(_storageDir) || !Directory.Exists(_storageDir)) return;
            _lastRefresh = Environment.TickCount64;
            WriteUnwritten();
            foreach (string f in Directory.EnumerateFiles(_storageDir, "job_*.json").OrderBy(x => x, StringComparer.Ordinal).ToList())
                Refresh(Path.GetFileNameWithoutExtension(f));
        }

        // Takes over what another process wrote about a job; true when that changed something here
        private bool Refresh(string id)
        {
            if (string.IsNullOrEmpty(_storageDir) || _running.Contains(id) || !JobIdRe.IsMatch(id)) return false;
            try
            {
                var info = new FileInfo(Path.Combine(_storageDir, id + ".json"));
                if (!info.Exists)
                {
                    if (_unwritten.Contains(id) || !Directory.Exists(_storageDir)) return false; // the folder is away, not the job
                    // Dropped by another process as an old completed job
                    if (!_seen.Remove(id)) return false;
                    _order.Remove(id);
                    return _jobs.Remove(id);
                }
                var stamp = (info.LastWriteTimeUtc, info.Length);
                if (_seen.TryGetValue(id, out var known) && known == stamp) return false;
                var rec = LynJson.ParseObject(File.ReadAllText(info.FullName, Encoding.UTF8));
                _seen[id] = stamp;
                if (rec.GetValueOrDefault("id")?.ToString() != id) return false;
                if (!_jobs.ContainsKey(id)) _order.Add(id);
                _jobs[id] = rec;
                if (rec.GetValueOrDefault("status")?.ToString() == "completed") Finished(id);
                return true;
            }
            catch { return false; }
        }

        private void Finished(string id)
        {
            _finished.Enqueue(id);
            while (_finished.Count > MaxCompleted)
            {
                string old = _finished.Dequeue();
                if (_jobs.GetValueOrDefault(old)?.GetValueOrDefault("status")?.ToString() != "completed") continue;
                _jobs.Remove(old);
                _order.Remove(old);
                _seen.Remove(old);
                if (!string.IsNullOrEmpty(_storageDir))
                    try { File.Delete(Path.Combine(_storageDir, old + ".json")); } catch { /* best effort */ }
            }
        }

        private static void Publish(Dictionary<string, object?> rec)
        {
            string id = rec.GetValueOrDefault("id")?.ToString() ?? "";
            var snap = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (string k in ProgressKeys) snap[k] = rec.GetValueOrDefault(k);
            LiveHub.Global.Notify("job:" + id, snap);
            LiveHub.Global.Notify("jobs", snap);
        }
    }

    private static long _leaseMs = 60_000;

    /// <summary>
    /// How long a claimed job stays reserved without its worker renewing it (the worker renews it while the job
    /// runs). A job whose worker died is taken again by another worker after this. Default 60 s.
    /// </summary>
    public static int LeaseSeconds
    {
        get => (int)(Interlocked.Read(ref _leaseMs) / 1000);
        set => Interlocked.Exchange(ref _leaseMs, Math.Max(1, value) * 1000L);
    }

    private static long LeaseMs => Interlocked.Read(ref _leaseMs);

    /// <summary>
    /// Runs jobs as they come: a worker. Stops after <paramref name="maxJobs"/> jobs (0: no limit), when the queue
    /// has nothing due and <paramref name="stopWhenEmpty"/>, or when <paramref name="stop"/> is cancelled.
    /// </summary>
    public static int Work(int sleepMs = 1000, int maxJobs = 0, bool stopWhenEmpty = false, CancellationToken stop = default)
    {
        int count = 0;
        while (!stop.IsCancellationRequested && (maxJobs <= 0 || count < maxJobs))
        {
            if (_default.WorkNext() is not null) { count++; continue; }
            if (stopWhenEmpty) break;
            stop.WaitHandle.WaitOne(Math.Max(10, sleepMs));
        }
        return count;
    }

    private static Manager _default = new();
    /// <summary>The app's storage/queue: where jobs wait for a worker in another process, unless Configure names another folder.</summary>
    public static string? AppFolder { get; set; }
    /// <summary>Keeps the jobs in the app's folder from now on, if they are still kept in memory only.</summary>
    public static void KeepInFolder()
    {
        if (_default.InMemory && AppFolder is not null) Configure(AppFolder);
    }

    public static Manager Default => _default;
    public static void Configure(string? storageDir) => _default = new Manager(storageDir);
    public static void Reset() => _default = new Manager();

    public static void Define(string name, int maxAttempts, Func<Dictionary<string, object?>, JobContext, object?> handler) =>
        _default.Define(name, maxAttempts, handler);
    public static void Register(string name, Func<Dictionary<string, object?>, JobContext, object?> handler, int maxAttempts = 3) =>
        _default.Define(name, maxAttempts, handler);
    public static string Dispatch(string name, Dictionary<string, object?>? payload = null, long delaySeconds = 0, int priority = 0, string? uniqueKey = null) =>
        _default.Dispatch(name, payload, delaySeconds, priority, uniqueKey);
    public static Dictionary<string, object?>? Progress(string id) => _default.Progress(id);
    public static Dictionary<string, object?>? WorkNext(long? nowMs = null) => _default.WorkNext(nowMs);
    public static int WorkAll(long? nowMs = null) => _default.WorkAll(nowMs);
    public static List<Dictionary<string, object?>> Failed() => _default.Failed();
    public static bool Retry(string id, bool force = false) => _default.Retry(id, force);
    /// <summary>Puts every failed job back in the queue and says how many there were.</summary>
    public static int RetryAll() => _default.RetryAll();
    /// <summary>Deletes a failed job; false when no failed job has this id.</summary>
    public static bool Forget(string id) => _default.Forget(id);
    /// <summary>Deletes every failed job and says how many there were.</summary>
    public static int ForgetAll() => _default.ForgetAll();
    public static Dictionary<string, object?> Stats() => _default.Stats();
}
