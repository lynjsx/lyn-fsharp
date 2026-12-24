using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using LynServer.Json;

namespace LynServer.Runtime;

public interface ILiveTransport
{
    void Publish(string channel, object? payload);
    List<Dictionary<string, object?>> Poll(long afterCursor, List<string> channels);
}

/// <summary>
/// Thread-safe realtime LiveHub backing live(), ETag 304 polling, native SSE, DB auto-tracking,
/// and pluggable scale-out transports (Redis RESP2 and Mercure HTTP hub).
/// </summary>
public sealed class LiveHub
{
    public sealed class LiveEvent
    {
        public long Id { get; }
        public string Channel { get; }
        public object? Payload { get; }
        public long Timestamp { get; }

        public LiveEvent(long id, string channel, object? payload, long timestamp)
        {
            Id = id;
            Channel = channel;
            Payload = payload;
            Timestamp = timestamp;
        }
    }

    public static readonly HashSet<string> Reserved = new(StringComparer.Ordinal) { "jobs" };

    private static LiveHub _global = new();
    public static LiveHub Global => _global;
    public static void ResetGlobal() => _global = new LiveHub();

    private static readonly AsyncLocal<HashSet<string>?> TrackedChannels = new();

    private readonly object _lock = new();
    private readonly int _maxEvents;
    private readonly LinkedList<LiveEvent> _events = new();
    private readonly HashSet<string> _allowed = new(StringComparer.Ordinal);
    private readonly List<string> _registered = new(); // the same, in the app's order
    private readonly HashSet<Follower> _followers = new();
    private readonly Dictionary<string, Func<string, object?, bool>> _channelGuards = new(StringComparer.Ordinal);
    private bool _allowAll = true;
    private long _cursor;
    private Func<string, object?, bool>? _authorizer;
    private ILiveTransport? _transport;

    public LiveHub(int maxEvents = 500)
    {
        _maxEvents = Math.Max(10, maxEvents);
    }

    public LiveHub UseTransport(ILiveTransport? transport)
    {
        _transport = transport;
        return this;
    }

    public LiveHub UseRedis(string host = "127.0.0.1", int port = 6379, string? password = null, string prefix = "lyn:live:") =>
        UseTransport(new RedisLiveTransport(host, port, password, prefix));

    public LiveHub UseMercure(string hubUrl, string publisherJwt) =>
        UseTransport(new MercureLiveTransport(hubUrl, publisherJwt));

    public LiveHub Allow(params string[] channels)
    {
        lock (_lock)
        {
            _allowAll = false;
            foreach (var ch in channels)
                if (!string.IsNullOrWhiteSpace(ch)) Register(ch.Trim());
        }
        return this;
    }

    /// <summary>
    /// Registers a channel pattern with a guard callback (e.g. "orders" or "orders:*").
    /// </summary>
    public LiveHub Channel(string pattern, Func<string, object?, bool>? guard = null)
    {
        lock (_lock)
        {
            _allowAll = false;
            string p = pattern.Trim();
            Register(p);
            if (guard is not null) _channelGuards[p] = guard;
        }
        return this;
    }

    private void Register(string name)
    {
        if (_allowed.Add(name)) _registered.Add(name);
    }

    public LiveHub Authorize(Func<string, object?, bool>? check)
    {
        _authorizer = check;
        return this;
    }

    public bool IsAllowed(string channel)
    {
        if (string.IsNullOrWhiteSpace(channel)) return false;
        lock (_lock)
        {
            if (Reserved.Contains(channel)) return _allowed.Contains(channel);
            if (_allowAll || _allowed.Contains(channel)) return true;
            int idx = channel.IndexOf(':');
            if (idx > 0)
            {
                string prefix = channel[..idx];
                return _allowed.Contains(prefix) || _allowed.Contains(prefix + ":*");
            }
            return false;
        }
    }

    public bool IsAuthorized(string channel, object? user)
    {
        lock (_lock)
        {
            if (_channelGuards.TryGetValue(channel, out var exactGuard))
                return exactGuard(channel, user);
            int idx = channel.IndexOf(':');
            if (idx > 0)
            {
                string prefix = channel[..idx];
                if (_channelGuards.TryGetValue(prefix + ":*", out var wildGuard))
                    return wildGuard(channel, user);
                if (_channelGuards.TryGetValue(prefix, out var prefGuard))
                    return prefGuard(channel, user);
            }
        }
        var auth = _authorizer;
        return auth is null || auth(channel, user);
    }

    public LiveEvent Notify(string channel, object? payload = null)
    {
        var ev = Add(channel, payload);
        try { _transport?.Publish(channel, payload); } catch { /* best-effort scale-out publish */ }
        return ev;
    }

    /// <summary>As <see cref="Notify"/>, but what the transport throws comes out, and nobody gets the event then.</summary>
    internal void Publish(string channel, object? payload)
    {
        _transport?.Publish(channel, payload);
        Add(channel, payload);
    }

    private LiveEvent Add(string channel, object? payload)
    {
        lock (_lock)
        {
            // The number goes on from the clock: a browser that stayed open over a restart has seen higher ones than a count from 1
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            _cursor = Math.Max(_cursor + 1, now);
            var ev = new LiveEvent(_cursor, channel, payload, now);
            _events.AddLast(ev);
            while (_events.Count > _maxEvents) _events.RemoveFirst();
            return ev;
        }
    }

    // What Lyn Studio shows

    /// <summary>What events are also handed to, or null.</summary>
    internal ILiveTransport? Transport => _transport;

    /// <summary>Whether the name stands for many channels: "orders:*", as <see cref="IsAllowed"/> reads it.</summary>
    internal static bool IsPattern(string name) => name.IndexOf(':') is > 0 and var colon && name[colon..] == ":*";

    /// <summary>The channels and patterns given to <see cref="Allow"/> and <see cref="Channel"/>, in their order.</summary>
    internal List<string> Registered() { lock (_lock) return _registered.ToList(); }

    /// <summary>The events in memory, newest first, at most so many.</summary>
    internal List<LiveEvent> Recent(int limit) { lock (_lock) return _events.Reverse().Take(limit).ToList(); }

    /// <summary>The channels of each event stream that is open.</summary>
    internal List<IReadOnlyCollection<string>> Streams() { lock (_lock) return _followers.Select(f => f.Channels).ToList(); }

    /// <summary>Counts an event stream as open until the result is disposed.</summary>
    internal IDisposable Follow(IReadOnlyCollection<string> channels)
    {
        var f = new Follower(this, channels);
        lock (_lock) _followers.Add(f);
        return f;
    }

    private sealed class Follower(LiveHub hub, IReadOnlyCollection<string> channels) : IDisposable
    {
        public IReadOnlyCollection<string> Channels => channels;
        public void Dispose() { lock (hub._lock) hub._followers.Remove(this); }
    }

    public long Cursor
    {
        get { lock (_lock) return _cursor; }
    }

    /// <summary>
    /// The events after a number, those of a transport that receives too, and the number to ask with next. The hub's own go
    /// on from the transport's: a browser that has got one of those hears what this process sends next.
    /// </summary>
    internal (long Cursor, List<Dictionary<string, object?>> Events) Read(long afterCursor, List<string>? channels)
    {
        long upTo = Cursor; // before the transport is asked: what comes meanwhile is sent the next time, not lost
        var received = Received(afterCursor, channels);
        foreach (var ev in received) upTo = Math.Max(upTo, Id(ev));
        lock (_lock)
        {
            _cursor = Math.Max(_cursor, upTo);
            return (upTo, Kept(afterCursor, channels).Where(ev => Id(ev) <= upTo).Concat(received).OrderBy(Id).ToList());
        }
    }

    private static long Id(Dictionary<string, object?> ev) => Convert.ToInt64(ev["id"], System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>What the transport has after this number; nothing when it doesn't answer.</summary>
    private List<Dictionary<string, object?>> Received(long afterCursor, List<string>? channels)
    {
        if (_transport is not { } transport || channels is null || channels.Count == 0) return new();
        try
        {
            var events = transport.Poll(afterCursor > Cursor ? 0 : afterCursor, channels);
            foreach (var ev in events) Id(ev);
            return events;
        }
        catch { return new(); }
    }

    public List<Dictionary<string, object?>> Since(long afterCursor, List<string>? channels)
    {
        var kept = Kept(afterCursor, channels);
        return kept.Count > 0 ? kept : Received(afterCursor, channels);
    }

    private List<Dictionary<string, object?>> Kept(long afterCursor, List<string>? channels)
    {
        var outList = new List<Dictionary<string, object?>>();
        if (channels is null || channels.Count == 0) return outList;
        var want = new HashSet<string>(channels, StringComparer.Ordinal);
        lock (_lock)
        {
            // Ahead of the newest event: from before a restart, and the clock was put back since. It gets everything there is
            if (afterCursor > _cursor) afterCursor = 0;
            foreach (var ev in _events)
            {
                if (ev.Id <= afterCursor) continue;
                if (!want.Contains(ev.Channel)) continue;
                outList.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["id"] = ev.Id,
                    ["channel"] = ev.Channel,
                    ["payload"] = ev.Payload,
                    ["ts"] = ev.Timestamp
                });
            }
        }
        return outList;
    }

    public string EtagFor(List<string>? channels) => EtagFor(channels, Cursor);

    internal static string EtagFor(List<string>? channels, long cur)
    {
        var sorted = channels is null ? new List<string>() : new List<string>(channels);
        sorted.Sort(StringComparer.Ordinal);
        string key = string.Join(",", sorted) + ":" + cur;
        byte[] hash = SHA1.HashData(Encoding.UTF8.GetBytes(key));
        return "\"" + Convert.ToHexString(hash).ToLowerInvariant()[..16] + "\"";
    }

    public Dictionary<string, object?> Stats()
    {
        lock (_lock)
        {
            var chs = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var ev in _events) chs.Add(ev.Channel);
            var recent = new List<Dictionary<string, object?>>();
            var arr = _events.ToArray();
            int start = Math.Max(0, arr.Length - 20);
            for (int i = arr.Length - 1; i >= start; i--)
            {
                var ev = arr[i];
                recent.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["id"] = ev.Id,
                    ["channel"] = ev.Channel,
                    ["payload"] = ev.Payload,
                    ["ts"] = ev.Timestamp
                });
            }
            return new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["cursor"] = _cursor,
                ["channels"] = chs.ToList(),
                ["events"] = recent
            };
        }
    }

    // --- Auto-tracking queried DB tables/rows during SSR live() evaluation ---
    public static List<string> CaptureTrackedChannels(Action action)
    {
        var prev = TrackedChannels.Value;
        var set = new HashSet<string>(StringComparer.Ordinal);
        TrackedChannels.Value = set;
        try
        {
            action();
            return set.ToList();
        }
        finally
        {
            TrackedChannels.Value = prev;
        }
    }

    public static void TrackTable(string tableName)
    {
        if (!string.IsNullOrWhiteSpace(tableName))
            TrackedChannels.Value?.Add("table:" + tableName.Trim());
    }

    public static void TrackRow(string tableName, object? id)
    {
        if (!string.IsNullOrWhiteSpace(tableName) && id is not null)
            TrackedChannels.Value?.Add($"table:{tableName.Trim()}:{id}");
    }
}

/// <summary>
/// Pure-C# TCP RESP2 Redis live transport (zero external packages).
/// </summary>
public sealed class RedisLiveTransport : ILiveTransport
{
    private readonly string _host;
    private readonly int _port;
    private readonly string? _password;
    private readonly string _prefix;

    public RedisLiveTransport(string host = "127.0.0.1", int port = 6379, string? password = null, string prefix = "lyn:live:")
    {
        _host = host;
        _port = port;
        _password = password;
        _prefix = prefix;
    }

    public void Publish(string channel, object? payload)
    {
        string body = LynJson.Stringify(new Dictionary<string, object?>
        {
            ["channel"] = channel,
            ["payload"] = payload,
            ["ts"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        });
        SendCommand("PUBLISH", _prefix + channel, body);
    }

    public List<Dictionary<string, object?>> Poll(long afterCursor, List<string> channels) => new();

    private void SendCommand(params string[] args)
    {
        using var client = LynServer.Util.OutboundHttp.ConnectTcp(_host, _port);
        client.ReceiveTimeout = 2000;
        client.SendTimeout = 2000;
        using var stream = client.GetStream();
        if (!string.IsNullOrEmpty(_password))
        {
            WriteResp(stream, "AUTH", _password);
            Expect(stream);
        }
        WriteResp(stream, args);
        Expect(stream);
    }

    private static void Expect(NetworkStream stream)
    {
        string answer = ReadLine(stream);
        if (answer.Length == 0) throw new IOException("Redis closed the connection");
        if (answer.StartsWith('-')) throw new IOException("Redis: " + answer[1..]);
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

/// <summary>
/// Pure-C# HTTP Mercure Hub live transport (zero external packages).
/// </summary>
public sealed class MercureLiveTransport : ILiveTransport
{
    private static readonly HttpClient SharedHttp = LynServer.Util.OutboundHttp.Create(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
    private readonly string _hubUrl;
    private readonly string _publisherJwt;

    public MercureLiveTransport(string hubUrl, string publisherJwt)
    {
        _hubUrl = hubUrl;
        _publisherJwt = publisherJwt;
    }

    public void Publish(string channel, object? payload)
    {
        string data = LynJson.Stringify(new Dictionary<string, object?>
        {
            ["channel"] = channel,
            ["payload"] = payload,
            ["ts"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        });
        using var req = new HttpRequestMessage(HttpMethod.Post, _hubUrl);
        req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + _publisherJwt);
        req.Content = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("topic", "lyn/" + channel),
            new KeyValuePair<string, string>("data", data)
        });
        using var res = SharedHttp.Send(req);
        res.EnsureSuccessStatusCode();
    }

    public List<Dictionary<string, object?>> Poll(long afterCursor, List<string> channels) => new();
}
