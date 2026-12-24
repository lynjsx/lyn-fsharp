using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using LynServer.Compiler;
using LynServer.Json;

namespace LynServer.Cache;

/// <summary>
/// Zero-dependency Cache supporting MemoryStore, FileStore, and pure-C# TCP RESP2 RedisStore.
/// </summary>
public static class LynCache
{
    public interface IStore
    {
        object? Get(string key);
        object? Put(string key, object? value, int? ttlSeconds = null);
        object? Remember(string key, int? ttlSeconds, Func<object?> loader)
        {
            object? v = Get(key);
            return v is not null ? v : Put(key, loader(), ttlSeconds);
        }
        long Increment(string key, long by = 1, int? ttlSeconds = null);
        void Forget(string key);
        void Flush();
    }

    /// <summary>One entry of <see cref="IListing"/>: the size of the stored value in bytes, and when it ends in Unix
    /// seconds (null: it stays until it is forgotten).</summary>
    public sealed record Listed(string Key, long Bytes, long? ExpiresAt);

    /// <summary>A store that can say which keys it holds, for Lyn Studio's Cache view: never the values.</summary>
    public interface IListing
    {
        /// <summary>Up to <paramref name="limit"/> entries that haven't expired, by key.</summary>
        List<Listed> Entries(int limit);
    }

    private static IStore _store = new MemoryStore();

    public static IStore Store => _store;
    public static void Use(IStore custom) => _store = custom;
    public static void Reset() => _store = new MemoryStore();

    public static object? Get(string key) => _store.Get(key);
    public static object? Put(string key, object? value, int? ttlSeconds = null) => _store.Put(key, value, ttlSeconds);
    public static object? Remember(string key, int? ttlSeconds, Func<object?> loader) => _store.Remember(key, ttlSeconds, loader);
    public static long Increment(string key, long by = 1, int? ttlSeconds = null) => _store.Increment(key, by, ttlSeconds);
    public static void Forget(string key) => _store.Forget(key);
    public static void Flush() => _store.Flush();

    private static long Size(object? value)
    {
        try { return Encoding.UTF8.GetByteCount(LynJson.Stringify(value)); }
        catch (Exception) { return 0; } // an object only this process can hold
    }

    public sealed class MemoryStore : IStore, IListing
    {
        private sealed record Entry(object? Value, long? ExpMs);
        private readonly ConcurrentDictionary<string, Entry> _map = new(StringComparer.Ordinal);
        private readonly object _incLock = new();
        private long _lastSweep = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        public object? Get(string key)
        {
            if (!_map.TryGetValue(key, out var e)) return null;
            if (e.ExpMs.HasValue && DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() > e.ExpMs.Value)
            {
                _map.TryRemove(key, out _);
                return null;
            }
            return e.Value;
        }

        public object? Put(string key, object? value, int? ttlSeconds = null)
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            long? exp = ttlSeconds.HasValue ? now + ttlSeconds.Value * 1000L : null;
            // An entry nobody asks for again would otherwise stay for good (keys often contain a user or address)
            long last = Interlocked.Read(ref _lastSweep);
            if (now - last > 60_000 && Interlocked.CompareExchange(ref _lastSweep, now, last) == last)
                foreach (var kv in _map)
                    if (kv.Value.ExpMs < now) _map.TryRemove(kv);
            _map[key] = new Entry(value, exp);
            return value;
        }

        public long Increment(string key, long by = 1, int? ttlSeconds = null)
        {
            lock (_incLock)
            {
                object? cur = Get(key);
                long next = (cur is int or long or double ? Convert.ToInt64(cur) : 0L) + by;
                Put(key, next, ttlSeconds);
                return next;
            }
        }

        public void Forget(string key) => _map.TryRemove(key, out _);
        public void Flush() => _map.Clear();

        public List<Listed> Entries(int limit)
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            return _map.Where(kv => kv.Value.ExpMs is not { } exp || exp >= now)
                .OrderBy(kv => kv.Key, StringComparer.Ordinal).Take(limit)
                .Select(kv => new Listed(kv.Key, Size(kv.Value.Value), kv.Value.ExpMs / 1000)).ToList();
        }
    }

    public sealed class FileStore : IStore, IListing
    {
        private readonly string _dir;
        private readonly object _lock = new();

        public FileStore(string dir)
        {
            _dir = Path.GetFullPath(dir);
            LynServer.Util.PrivateFiles.EnsureDir(_dir); // 0700: cached values may be private
        }

        private string FileFor(string key) => Path.Combine(_dir, FileCompiler.Sha1Hex(key) + ".cache");

        public object? Get(string key)
        {
            string p = FileFor(key);
            if (!File.Exists(p)) return null;
            try
            {
                var m = LynJson.ParseObject(File.ReadAllText(p, Encoding.UTF8));
                if (m.TryGetValue("exp", out var exp) && exp is not null
                    && DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() > Convert.ToInt64(exp))
                {
                    File.Delete(p);
                    return null;
                }
                return m.GetValueOrDefault("val");
            }
            catch { return null; }
        }

        public object? Put(string key, object? value, int? ttlSeconds = null)
        {
            long? exp = ttlSeconds.HasValue ? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + ttlSeconds.Value * 1000L : null;
            string json = LynJson.Stringify(new Dictionary<string, object?> { ["key"] = key, ["val"] = value, ["exp"] = exp });
            LynServer.Util.PrivateFiles.ReplaceAllText(FileFor(key), json);
            Sweep();
            return value;
        }

        private static readonly Regex ExpRe = new("\"exp\":([0-9]{1,18})\\}$", RegexOptions.CultureInvariant);
        private long _lastSweep;

        // Expired entries nobody asks for again would otherwise fill the disk: some are removed every minute
        private void Sweep()
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            long last = Interlocked.Read(ref _lastSweep);
            if (now - last < 60_000 || Interlocked.CompareExchange(ref _lastSweep, now, last) != last) return;
            Span<byte> tail = stackalloc byte[32];
            int left = 5_000;
            foreach (string f in Directory.EnumerateFiles(_dir, "*.cache"))
            {
                if (left-- == 0) return;
                try
                {
                    int n;
                    using (var s = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    {
                        s.Seek(-Math.Min(tail.Length, s.Length), SeekOrigin.End);
                        n = s.ReadAtLeast(tail, tail.Length, throwOnEndOfStream: false);
                    }
                    var m = ExpRe.Match(Encoding.ASCII.GetString(tail[..n]));
                    if (m.Success && long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) < now) File.Delete(f);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* another process has it */ }
            }
        }

        public long Increment(string key, long by = 1, int? ttlSeconds = null)
        {
            lock (_lock)
            {
                // Other processes count in the same files
                using var held = LynServer.Util.PrivateFiles.Lock(Path.Combine(_dir, ".lock"), TimeSpan.FromSeconds(10));
                object? cur = Get(key);
                long next = (cur is int or long or double ? Convert.ToInt64(cur) : 0L) + by;
                Put(key, next, ttlSeconds);
                return next;
            }
        }

        public void Forget(string key) { try { File.Delete(FileFor(key)); } catch { /* ignore */ } }

        public void Flush()
        {
            if (!Directory.Exists(_dir)) return;
            foreach (string f in Directory.EnumerateFiles(_dir, "*.cache"))
                try { File.Delete(f); } catch { /* ignore */ }
        }

        /// <summary>Entries of lyn-fsharp 0.8 or older don't hold their key, and aren't listed.</summary>
        public List<Listed> Entries(int limit)
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var found = new SortedDictionary<string, Listed>(StringComparer.Ordinal);
            foreach (string f in Directory.EnumerateFiles(_dir, "*.cache"))
            {
                if (found.Count >= limit) break;
                try
                {
                    var m = LynJson.ParseObject(File.ReadAllText(f, Encoding.UTF8));
                    long? exp = m.GetValueOrDefault("exp") is { } e ? Convert.ToInt64(e, CultureInfo.InvariantCulture) : null;
                    if (m.GetValueOrDefault("key") is string key && !(exp < now))
                        found[key] = new Listed(key, Size(m.GetValueOrDefault("val")), exp / 1000);
                }
                catch (Exception) { /* removed meanwhile, or not a cache entry */ }
            }
            return found.Values.ToList();
        }
    }

    /// <summary>Pure-C# TCP RESP2 Redis client (zero NuGet packages).</summary>
    public sealed class RedisStore : IStore, IListing
    {
        private readonly string _host;
        private readonly int _port;
        private readonly string? _password;
        private readonly string _prefix;

        public RedisStore(string host = "127.0.0.1", int port = 6379, string? password = null, string prefix = "lyn:")
        {
            _host = host;
            _port = port;
            _password = password;
            _prefix = prefix ?? "lyn:";
        }

        public object? Get(string key)
        {
            object? raw = Command("GET", _prefix + key);
            return raw is string s ? LynJson.Parse(s) : null;
        }

        public object? Put(string key, object? value, int? ttlSeconds = null)
        {
            string json = LynJson.Stringify(value);
            if (ttlSeconds.HasValue)
                Command("SETEX", _prefix + key, ttlSeconds.Value.ToString(), json);
            else
                Command("SET", _prefix + key, json);
            return value;
        }

        public long Increment(string key, long by = 1, int? ttlSeconds = null)
        {
            object? res = Command("INCRBY", _prefix + key, by.ToString());
            if (ttlSeconds.HasValue) Command("EXPIRE", _prefix + key, ttlSeconds.Value.ToString());
            return res is long l ? l : 0;
        }

        public void Forget(string key) => Command("DEL", _prefix + key);

        /// <summary>Deletes the keys that start with this store's prefix: the server may hold those of other apps. Without a
        /// prefix the database is this store's, and is emptied.</summary>
        public void Flush()
        {
            if (_prefix.Length == 0) { Command("FLUSHDB"); return; }
            foreach (string key in Keys(int.MaxValue)) Command("DEL", key);
        }

        public List<Listed> Entries(int limit)
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var found = new List<Listed>();
            foreach (string key in Keys(limit).Order(StringComparer.Ordinal))
            {
                long left = Command("TTL", key) is long ttl ? ttl : -1;
                if (left == -2) continue; // expired meanwhile
                found.Add(new Listed(key[_prefix.Length..], Command("STRLEN", key) is long bytes ? bytes : 0, left < 0 ? null : now + left));
            }
            return found;
        }

        // This store's keys, prefix included, with SCAN: it doesn't hold up the server as KEYS does
        private HashSet<string> Keys(int limit)
        {
            string pattern = Regex.Replace(_prefix, @"([\\*?\[\]])", @"\$1") + "*";
            var found = new HashSet<string>(StringComparer.Ordinal);
            string cursor = "0";
            do
            {
                if (Command("SCAN", cursor, "MATCH", pattern, "COUNT", "500") is not List<object?> { Count: 2 } page) break;
                foreach (object? k in page[1] as List<object?> ?? new List<object?>())
                    if (k is string key && key.StartsWith(_prefix, StringComparison.Ordinal) && found.Count < limit) found.Add(key);
                cursor = page[0]?.ToString() ?? "0";
            } while (cursor != "0" && found.Count < limit);
            return found;
        }

        private object? Command(params string[] args)
        {
            using var client = LynServer.Util.OutboundHttp.ConnectTcp(_host, _port);
            client.ReceiveTimeout = 2000;
            client.SendTimeout = 2000;
            using var stream = client.GetStream();
            if (!string.IsNullOrEmpty(_password))
            {
                WriteResp(stream, "AUTH", _password);
                ReadResp(stream);
            }
            WriteResp(stream, args);
            return ReadResp(stream);
        }

        private static void WriteResp(NetworkStream stream, params string[] args)
        {
            var sb = new StringBuilder();
            sb.Append('*').Append(args.Length).Append("\r\n");
            foreach (string a in args)
            {
                byte[] bytes = Encoding.UTF8.GetBytes(a);
                sb.Append('$').Append(bytes.Length).Append("\r\n").Append(a).Append("\r\n");
            }
            byte[] packet = Encoding.UTF8.GetBytes(sb.ToString());
            stream.Write(packet, 0, packet.Length);
            stream.Flush();
        }

        private static object? ReadResp(NetworkStream stream)
        {
            int prefix = stream.ReadByte();
            if (prefix < 0) return null;
            string line = ReadLine(stream);
            switch ((char)prefix)
            {
                case '+': return line;
                case '-': throw new InvalidOperationException("Redis error: " + line);
                case ':': return long.Parse(line);
                case '$':
                {
                    int len = int.Parse(line);
                    if (len < 0) return null;
                    byte[] buf = new byte[len];
                    int read = 0;
                    while (read < len)
                    {
                        int n = stream.Read(buf, read, len - read);
                        if (n <= 0) break;
                        read += n;
                    }
                    stream.ReadByte();
                    stream.ReadByte();
                    return Encoding.UTF8.GetString(buf);
                }
                case '*':
                {
                    int count = int.Parse(line);
                    if (count < 0) return null;
                    var items = new List<object?>();
                    for (int i = 0; i < count; i++) items.Add(ReadResp(stream));
                    return items;
                }
                default: return line;
            }
        }

        private static string ReadLine(NetworkStream stream)
        {
            var bytes = new List<byte>();
            int b;
            while ((b = stream.ReadByte()) >= 0)
            {
                if (b == '\n') break;
                if (b != '\r') bytes.Add((byte)b);
            }
            return Encoding.UTF8.GetString(bytes.ToArray());
        }
    }
}
