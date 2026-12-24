using System.Net;
using System.Net.Sockets;
using System.Text;

namespace LynServer.Http;

/// <summary>
/// Zero-dependency cross-platform HTTP/1.1 server built on TcpListener with SSE streaming support.
/// Works identically on macOS, Linux, and Windows without requiring HttpListener URLACL privileges.
/// </summary>
public sealed class DevServer : IDisposable
{
    private readonly LynApp _app;
    private readonly string _host;
    private readonly int _requestedPort;
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptLoop;

    public int Port { get; private set; }
    public string BaseUrl => $"http://{(_host == "0.0.0.0" ? "127.0.0.1" : _host)}:{Port}";

    public DevServer(LynApp app, string host = "127.0.0.1", int port = LynConfig.DefaultPort)
    {
        _app = app;
        _host = string.IsNullOrWhiteSpace(host) ? "127.0.0.1" : host.Trim();
        _requestedPort = port;
    }

    public void Start()
    {
        IPAddress ip = _host is "localhost" or "127.0.0.1" ? IPAddress.Loopback
            : (_host == "0.0.0.0" ? IPAddress.Any : IPAddress.Parse(_host));
        _listener = new TcpListener(ip, _requestedPort);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _cts = new CancellationTokenSource();
        _app.ServerStarts();
        // Without the caller's context: someone signed in with LynAuth.Login at startup isn't every visitor's user
        using (ExecutionContext.SuppressFlow())
            _acceptLoop = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    public void Stop()
    {
        try { _cts?.Cancel(); } catch { /* ignore */ }
        try { _listener?.Stop(); } catch { /* ignore */ }
        _listener = null;
    }

    public void Dispose() => Stop();

    /// <summary>Most connections served at once; a further one gets 503 and is closed.</summary>
    public int MaxConnections { get; set; } = 1000;
    /// <summary>Time a client has to send the whole request head.</summary>
    public TimeSpan HeaderTimeout { get; set; } = TimeSpan.FromSeconds(15);
    /// <summary>Longest pause while a client sends the body. On average it must also send 240 bytes a second, after
    /// this much grace.</summary>
    public TimeSpan BodyTimeout { get; set; } = TimeSpan.FromSeconds(15);
    /// <summary>Time a client has to take 64 KB of the response.</summary>
    public TimeSpan WriteTimeout { get; set; } = TimeSpan.FromSeconds(30);

    private const int MaxHeaderBytes = 65536;
    private const int MaxHeaderLines = 100;
    private const int MinBodyBytesPerSecond = 240;
    private const int WriteChunk = 65536;
    private int _connections;

    /// <summary>A request the server answers itself, without running the app.</summary>
    internal sealed class RefusedRequest : Exception
    {
        public int Status { get; }
        public RefusedRequest(int status, string message) : base(message) => Status = status;
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        var listener = _listener;
        if (listener is null) return;
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(ct); }
            catch { break; }
            _ = Task.Run(() => HandleClientAsync(client, ct), ct);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        int open = Interlocked.Increment(ref _connections);
        using (client)
        {
            try
            {
                using var stream = client.GetStream();
                if (open > MaxConnections)
                {
                    await RefuseAsync(client, stream, 503, "Too many connections", ct);
                    return;
                }
                string remoteIp = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "unknown";

                LynRequest? req;
                try { req = await ReadHttpRequestAsync(stream, remoteIp, _app.Config, HeaderTimeout, BodyTimeout, ct); }
                catch (RefusedRequest refused)
                {
                    await RefuseAsync(client, stream, refused.Status, refused.Message, ct);
                    return;
                }
                if (req is null) return;

                if (req.DeclaredBodyTooLarge)
                {
                    await RefuseAsync(client, stream, 413, "Request body too large", ct);
                    return;
                }
                var res = _app.Handle(req);
                await WriteHttpResponseAsync(stream, req.Method == "HEAD", res, ct);
            }
            catch { /* client disconnected or too slow */ }
            finally { Interlocked.Decrement(ref _connections); }
        }
    }

    private async Task RefuseAsync(TcpClient client, NetworkStream stream, int status, string message, CancellationToken ct)
    {
        var res = LynResponse.Json(new Dictionary<string, object?> { ["ok"] = false, ["error"] = message }, status,
            new Dictionary<string, string> { ["Cache-Control"] = "no-store", ["X-Content-Type-Options"] = "nosniff" });
        await WriteHttpResponseAsync(stream, false, res, ct);
        // Close politely: stop sending, then discard what the client is still sending for a moment, so closing with
        // unread data doesn't reset the connection before the client reads the answer
        client.Client.Shutdown(SocketShutdown.Send);
        using var drain = CancellationTokenSource.CreateLinkedTokenSource(ct);
        drain.CancelAfter(2000);
        var sink = new byte[16384];
        try { while (await stream.ReadAsync(sink, drain.Token) > 0) { } } catch (Exception) { /* gone */ }
    }

    internal static Task<LynRequest?> ReadHttpRequestAsync(Stream stream, string remoteIp, LynConfig config, CancellationToken ct) =>
        ReadHttpRequestAsync(stream, remoteIp, config, TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(15), ct);

    internal static async Task<LynRequest?> ReadHttpRequestAsync(
        Stream stream, string remoteIp, LynConfig config, TimeSpan headerTimeout, TimeSpan bodyTimeout, CancellationToken ct)
    {
        var headerBuf = new MemoryStream();
        byte[] tmp = new byte[4096];
        int headerEnd = -1;
        // One deadline for the whole head: a timeout per read lets a client send a byte every few seconds forever
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            deadline.CancelAfter(headerTimeout);
            while (headerBuf.Length < MaxHeaderBytes)
            {
                int n;
                try { n = await stream.ReadAsync(tmp, deadline.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    if (headerBuf.Length == 0) return null;
                    throw new RefusedRequest(408, "Request timeout");
                }
                if (n <= 0) return null;
                // Continue the search where the last one ended, not at the start of the buffer
                int from = (int)Math.Max(0, headerBuf.Length - 3);
                headerBuf.Write(tmp, 0, n);
                int at = headerBuf.GetBuffer().AsSpan(from, (int)headerBuf.Length - from).IndexOf("\r\n\r\n"u8);
                if (at >= 0) { headerEnd = from + at; break; }
            }
        }
        if (headerEnd < 0) throw new RefusedRequest(431, "Request header fields too large");

        byte[] all = headerBuf.GetBuffer();
        string[] lines = Encoding.Latin1.GetString(all, 0, headerEnd).Split("\r\n");
        if (lines.Length - 1 > MaxHeaderLines) throw new RefusedRequest(431, "Too many request header fields");
        // NUL, a bare CR or a bare LF: another server on the way may see a line break where this one doesn't
        foreach (string line in lines)
            foreach (char c in line)
                if (c is '\0' or '\r' or '\n') throw new RefusedRequest(400, "Invalid character in request header");

        string[] reqLine = lines[0].Split(' ');
        if (reqLine.Length != 3 || !LynResponse.IsToken(reqLine[0]) || reqLine[1].Length == 0
            || !reqLine[2].StartsWith("HTTP/1.", StringComparison.Ordinal)
            || reqLine[1].Any(c => c <= 0x20 || c >= 0x7f))
            throw new RefusedRequest(400, "Invalid request line");
        string method = reqLine[0].ToUpperInvariant();
        string rawTarget = reqLine[1];

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < lines.Length; i++)
        {
            // Also refuses a folded line (leading space) and a space before the colon
            int colon = lines[i].IndexOf(':');
            string k = colon > 0 ? lines[i][..colon] : "";
            if (!LynResponse.IsToken(k)) throw new RefusedRequest(400, "Invalid request header");
            string v = Encoding.ASCII.GetString(Encoding.Latin1.GetBytes(lines[i][(colon + 1)..])).Trim();
            if (!headers.TryGetValue(k, out var existing)) { headers[k] = v; continue; }
            if (k.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) || k.Equals("Host", StringComparison.OrdinalIgnoreCase))
                throw new RefusedRequest(400, $"Duplicate {k} header");
            headers[k] = existing + (k.Equals("Cookie", StringComparison.OrdinalIgnoreCase) ? "; " : ", ") + v;
        }

        int bodyStart = headerEnd + 4;
        int alreadyRead = (int)headerBuf.Length - bodyStart;
        long contentLength = 0;
        bool hasLength = headers.TryGetValue("content-length", out var clStr);
        if (headers.ContainsKey("transfer-encoding"))
        {
            // Not supported. Ignoring it would run the request without its body, and with both headers present a proxy
            // and this server would disagree about where the request ends
            if (hasLength) throw new RefusedRequest(400, "Both Content-Length and Transfer-Encoding");
            throw new RefusedRequest(501, "Transfer-Encoding is not supported: send a Content-Length");
        }
        if (hasLength && (clStr!.Length is 0 or > 18 || !clStr.All(char.IsAsciiDigit)
            || !long.TryParse(clStr, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out contentLength)))
            throw new RefusedRequest(400, "Invalid Content-Length");

        // A body declared larger than the route's limit (1 MiB for JSON/RPC, MaxBodyBytes otherwise) is not read
        // at all: the caller answers 413 at once.
        string targetPath = rawTarget.Split('?', 2)[0];
        headers.TryGetValue("content-type", out var ctype);
        long limit = config.BodyLimitFor(targetPath, ctype);
        if (contentLength > (limit > 0 ? limit : 20L * 1024L * 1024L))
            return new LynRequest(method, rawTarget, null, headers, Array.Empty<byte>(), remoteIp) { DeclaredBodyTooLarge = true };
        if (contentLength == 0)
            return new LynRequest(method, rawTarget, null, headers, Array.Empty<byte>(), remoteIp);

        using var bodyMs = new MemoryStream((int)Math.Min(contentLength, 1_048_576));
        if (alreadyRead > 0) bodyMs.Write(all, bodyStart, (int)Math.Min(alreadyRead, contentLength));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (bodyMs.Length < contentLength)
        {
            int want = (int)Math.Min(tmp.Length, contentLength - bodyMs.Length);
            var left = bodyTimeout + TimeSpan.FromSeconds((double)bodyMs.Length / MinBodyBytesPerSecond) - clock.Elapsed;
            if (left > bodyTimeout) left = bodyTimeout;
            if (left <= TimeSpan.Zero) throw new RefusedRequest(408, "Request timeout");
            int n;
            using (var pause = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                pause.CancelAfter(left);
                try { n = await stream.ReadAsync(tmp.AsMemory(0, want), pause.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new RefusedRequest(408, "Request timeout"); }
            }
            // The client went away before the end: half a request is not the request
            if (n <= 0) return null;
            bodyMs.Write(tmp, 0, n);
        }
        return new LynRequest(method, rawTarget, null, headers, bodyMs.ToArray(), remoteIp);
    }

    private async Task WriteHttpResponseAsync(NetworkStream network, bool isHead, LynResponse res, CancellationToken ct)
    {
        var stream = new TimedWriteStream(network, WriteTimeout);
        var sb = new StringBuilder();
        sb.Append($"HTTP/1.1 {res.Status} {ReasonPhrase(res.Status)}\r\n");
        foreach (var kv in res.Headers)
        {
            if (kv.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)
                || kv.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)) continue;
            sb.Append(kv.Key).Append(": ").Append(kv.Value).Append("\r\n");
        }
        foreach (string cookie in res.SetCookies)
            sb.Append("Set-Cookie: ").Append(cookie).Append("\r\n");

        if (res.StreamHandler is not null && !isHead)
        {
            sb.Append("Connection: close\r\n\r\n");
            byte[] hBytes = Encoding.ASCII.GetBytes(sb.ToString());
            await stream.WriteAsync(hBytes, ct);
            await stream.FlushAsync(ct);
            await res.StreamHandler(stream, ct);
            return;
        }

        sb.Append($"Content-Length: {res.BodyBytes.Length}\r\n");
        sb.Append("Connection: close\r\n\r\n");
        byte[] hdrBytes = Encoding.ASCII.GetBytes(sb.ToString());
        await stream.WriteAsync(hdrBytes, ct);
        if (!isHead && res.BodyBytes.Length > 0)
            await stream.WriteAsync(res.BodyBytes, ct);
        await stream.FlushAsync(ct);
    }

    /// <summary>Writes in pieces of 64 KB, each with its own deadline: a client that stops reading is dropped.</summary>
    private sealed class TimedWriteStream : Stream
    {
        private readonly NetworkStream _inner;
        private readonly TimeSpan _timeout;

        public TimedWriteStream(NetworkStream inner, TimeSpan timeout)
        {
            _inner = inner;
            _timeout = timeout;
            _inner.WriteTimeout = (int)Math.Max(1, timeout.TotalMilliseconds);
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            while (buffer.Length > 0)
            {
                int n = Math.Min(buffer.Length, WriteChunk);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(_timeout);
                await _inner.WriteAsync(buffer[..n], deadline.Token);
                buffer = buffer[n..];
            }
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();
        public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);
        public override void Flush() => _inner.Flush();
        public override Task FlushAsync(CancellationToken ct) => _inner.FlushAsync(ct);
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private static string ReasonPhrase(int status) => status switch
    {
        200 => "OK",
        201 => "Created",
        204 => "No Content",
        301 => "Moved Permanently",
        302 => "Found",
        303 => "See Other",
        304 => "Not Modified",
        307 => "Temporary Redirect",
        308 => "Permanent Redirect",
        400 => "Bad Request",
        401 => "Unauthorized",
        403 => "Forbidden",
        404 => "Not Found",
        409 => "Conflict",
        410 => "Gone",
        405 => "Method Not Allowed",
        408 => "Request Timeout",
        413 => "Payload Too Large",
        415 => "Unsupported Media Type",
        422 => "Unprocessable Entity",
        429 => "Too Many Requests",
        431 => "Request Header Fields Too Large",
        500 => "Internal Server Error",
        501 => "Not Implemented",
        503 => "Service Unavailable",
        _ => status < 400 ? "OK" : "Error"
    };
}
