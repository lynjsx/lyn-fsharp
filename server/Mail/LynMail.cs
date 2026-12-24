using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using LynServer.Json;
using LynServer.Queue;
using LynServer.Studio;

namespace LynServer.Mail;

/// <summary>
/// Zero-dependency Mailer supporting ArrayDriver (Fake), LogDriver, pure-C# TCP SmtpDriver
/// (STARTTLS / Implicit TLS + AUTH PLAIN/LOGIN), HTTP API driver (Resend, Postmark, Mailgun),
/// .lynfs HTML component emails, and queued delivery.
/// </summary>
public static class LynMail
{
    public sealed record Message(string To, string From, string Subject, string? Html = null, string? Text = null);

    public interface IDriver
    {
        void Deliver(Message msg);
    }

    public sealed class ArrayDriver : IDriver
    {
        private readonly List<Message> _sent = new();
        private readonly object _lock = new();
        /// <summary>Made by <see cref="Fake"/>, for a test.</summary>
        internal bool IsFake { get; init; }
        public void Deliver(Message msg) { lock (_lock) _sent.Add(msg); }
        public List<Message> Sent() { lock (_lock) return new List<Message>(_sent); }
        public void Clear() { lock (_lock) _sent.Clear(); }
    }

    public sealed class LogDriver : IDriver
    {
        private readonly TextWriter _out;
        public LogDriver(TextWriter? output = null) => _out = output ?? Console.Out;
        public void Deliver(Message msg) => _out.WriteLine($"[LynMail] To: {LynServer.Http.LynResponse.LogSafe(msg.To)} | From: {LynServer.Http.LynResponse.LogSafe(msg.From)} | Subject: {LynServer.Http.LynResponse.LogSafe(msg.Subject)}");
    }

    public sealed class HttpApiDriver : IDriver
    {
        private static readonly HttpClient Http = LynServer.Util.OutboundHttp.Create(TimeSpan.FromSeconds(15));
        private readonly string _provider;
        internal string Provider => _provider;
        private readonly string _apiKey;
        private readonly string _endpoint;

        public HttpApiDriver(string provider, string apiKey, string? endpoint = null)
        {
            _provider = provider.Trim().ToLowerInvariant();
            _apiKey = apiKey;
            _endpoint = endpoint ?? _provider switch
            {
                "resend" => "https://api.resend.com/emails",
                "postmark" => "https://api.postmarkapp.com/email",
                _ => throw new ArgumentException($"Specify endpoint for HTTP mail provider '{provider}'")
            };
        }

        public void Deliver(Message msg)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, _endpoint);
            Dictionary<string, object?> body;
            if (_provider == "postmark")
            {
                req.Headers.TryAddWithoutValidation("X-Postmark-Server-Token", _apiKey);
                body = new Dictionary<string, object?> { ["From"] = msg.From, ["To"] = msg.To, ["Subject"] = msg.Subject, ["HtmlBody"] = msg.Html, ["TextBody"] = msg.Text };
            }
            else
            {
                req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + _apiKey);
                body = new Dictionary<string, object?> { ["from"] = msg.From, ["to"] = msg.To, ["subject"] = msg.Subject, ["html"] = msg.Html, ["text"] = msg.Text };
            }
            req.Content = new StringContent(LynJson.Stringify(body), Encoding.UTF8, "application/json");
            using var res = Http.Send(req);
            res.EnsureSuccessStatusCode();
        }
    }

    public sealed class SmtpDriver : IDriver
    {
        public enum TlsMode { None, StartTls, Implicit }

        private readonly string _host;
        private readonly int _port;
        private readonly string _domain;
        private TlsMode _tls = TlsMode.None;
        private string? _user;
        private string? _password;

        public SmtpDriver(string host, int port = 587, string domain = "localhost")
        {
            _host = host;
            _port = port;
            _domain = string.IsNullOrWhiteSpace(domain) ? "localhost" : domain;
        }

        public SmtpDriver StartTls() { _tls = TlsMode.StartTls; return this; }
        public SmtpDriver ImplicitTls() { _tls = TlsMode.Implicit; return this; }
        public SmtpDriver Auth(string user, string password) { _user = user; _password = password; return this; }

        public void Deliver(Message msg)
        {
            CheckHeader("from", msg.From);
            CheckHeader("to", msg.To);
            CheckHeader("subject", msg.Subject);

            using var client = LynServer.Util.OutboundHttp.ConnectTcp(_host, _port);
            client.ReceiveTimeout = 30_000;
            client.SendTimeout = 30_000;

            Stream stream = client.GetStream();
            bool secure = false;
            if (_tls == TlsMode.Implicit)
            {
                var ssl = new SslStream(stream, false);
                ssl.AuthenticateAsClient(_host);
                stream = ssl;
                secure = true;
            }

            var reader = new StreamReader(stream, Encoding.UTF8, false, 4096, leaveOpen: true);
            Expect(reader, "220");
            var ehlo = CmdLines(stream, reader, "EHLO " + _domain, "250");
            if (_tls == TlsMode.StartTls)
            {
                if (!ehlo.Any(l => l.Contains("STARTTLS", StringComparison.OrdinalIgnoreCase)))
                    throw new IOException($"SMTP server {_host} does not offer STARTTLS");
                CmdLines(stream, reader, "STARTTLS", "220");
                var ssl = new SslStream(stream, false);
                ssl.AuthenticateAsClient(_host);
                stream = ssl;
                secure = true;
                reader = new StreamReader(stream, Encoding.UTF8, false, 4096, leaveOpen: true);
                CmdLines(stream, reader, "EHLO " + _domain, "250");
            }

            if (_user is not null)
            {
                if (!secure && !Http.LynApp.IsLoopback(_host))
                    throw new IOException($"Refusing to send SMTP credentials to {_host} without TLS (use StartTls() or ImplicitTls())");
                string plain = $"\0{_user}\0{_password ?? ""}";
                CmdLines(stream, reader, "AUTH PLAIN " + Convert.ToBase64String(Encoding.UTF8.GetBytes(plain)), "235");
            }

            CmdLines(stream, reader, $"MAIL FROM:<{Envelope(msg.From)}>", "250");
            CmdLines(stream, reader, $"RCPT TO:<{Envelope(msg.To)}>", "250");
            CmdLines(stream, reader, "DATA", "354");

            string own = string.Concat(Headers(msg).Select(h => $"{h.Name}: {h.Value}\r\n"));
            string body = DotStuff(msg.Html ?? msg.Text ?? "");
            string mime = $"From: {msg.From}\r\nTo: {msg.To}\r\nSubject: {msg.Subject}\r\n{own}\r\n{body}\r\n.\r\n";
            byte[] mimeBytes = Encoding.UTF8.GetBytes(mime);
            stream.Write(mimeBytes, 0, mimeBytes.Length);
            stream.Flush();
            Expect(reader, "250");
            try { CmdLines(stream, reader, "QUIT", "221"); } catch { /* ignore */ }
        }

        /// <summary>The headers of the message besides the addresses and the subject.</summary>
        internal static List<(string Name, string Value)> Headers(Message msg) => new()
        {
            ("MIME-Version", "1.0"), ("Content-Type", (msg.Html is not null ? "text/html" : "text/plain") + "; charset=utf-8")
        };

        private static void CheckHeader(string name, string val)
        {
            if (string.IsNullOrEmpty(val) || val.Any(c => c < 0x20 && c != '\t' || c == 0x7f))
                throw new ArgumentException($"Invalid SMTP {name} header");
        }

        private static string Envelope(string addr)
        {
            // The brackets of a quoted name aren't those of the address: "Jo <other@y.test>" <me@x.test> goes to me@x.test
            string unnamed = QuotedNameRe.Replace(addr, "");
            if (unnamed.Contains('<')) addr = unnamed;
            int lt = addr.IndexOf('<');
            int gt = addr.IndexOf('>');
            string box = lt >= 0 && gt > lt ? addr.Substring(lt + 1, gt - lt - 1).Trim() : addr.Trim();
            // "a@b.c> NOTIFY=..." would end the address and add parameters to the SMTP command
            if (box.Length == 0 || box.Any(c => c is '<' or '>' || char.IsWhiteSpace(c) || char.IsControl(c)))
                throw new ArgumentException("Invalid SMTP mailbox address");
            return box;
        }

        /// <summary>
        /// The body as SMTP DATA: every line break (CRLF, bare LF, bare CR) becomes CRLF, and every line that starts
        /// with "." (the first line included) gets a second one, so no input can end DATA early (SMTP smuggling).
        /// </summary>
        internal static string DotStuff(string body)
        {
            string crlf = body.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n", "\r\n");
            if (crlf.StartsWith('.')) crlf = "." + crlf;
            return crlf.Replace("\r\n.", "\r\n..");
        }

        private static List<string> CmdLines(Stream stream, StreamReader reader, string cmd, string code)
        {
            byte[] b = Encoding.UTF8.GetBytes(cmd + "\r\n");
            stream.Write(b, 0, b.Length);
            stream.Flush();
            return Expect(reader, code);
        }

        private static List<string> Expect(StreamReader reader, string code)
        {
            var lines = new List<string>();
            while (true)
            {
                string? line = reader.ReadLine() ?? throw new IOException("SMTP connection closed unexpectedly");
                lines.Add(line);
                if (!line.StartsWith(code, StringComparison.Ordinal))
                    throw new IOException($"SMTP expected {code}, got: {line}");
                if (line.Length < 4 || line[3] == ' ') break;
            }
            return lines;
        }
    }

    private static IDriver _driver = new ArrayDriver();
    private static string _defaultFrom = "no-reply@localhost";

    public static IDriver Driver => _driver;
    public static void Use(IDriver driver) => _driver = driver;
    public static void DefaultFrom(string from) => _defaultFrom = from;

    public static ArrayDriver Fake()
    {
        var arr = new ArrayDriver { IsFake = true };
        _driver = arr;
        return arr;
    }

    public static void Reset()
    {
        _driver = new ArrayDriver();
        _defaultFrom = "no-reply@localhost";
    }

    public static void Send(string to, string subject, string? html = null, string? text = null, string? from = null)
    {
        var msg = new Message(OneAddress(to), from ?? _defaultFrom, subject, html, text);
        var driver = _driver;
        long at = Activity.Now();
        try { driver.Deliver(msg); }
        catch (Exception e)
        {
            Keep(msg, driver, at, e);
            throw;
        }
        Keep(msg, driver, at, null);
    }

    /// <summary>For Studio's Sent Mail, in development: <see cref="Activity"/> says when. The mail went out, or failed, whatever
    /// becomes of this.</summary>
    private static void Keep(Message msg, IDriver driver, long at, Exception? failed)
    {
        if (driver is ArrayDriver { IsFake: true } || Activity.Keeping() is not { } store) return;
        store.Add(new Activity.Mail(msg.From, msg.To, msg.Subject, msg.Text, msg.Html, Transport(driver),
            failed is not null ? "failed" : driver is ArrayDriver or LogDriver ? "logged" : "sent", failed?.Message,
            driver is SmtpDriver ? SmtpDriver.Headers(msg) : Array.Empty<(string, string)>()), at);
    }

    private static string Transport(IDriver driver) => driver switch
    {
        SmtpDriver => "smtp",
        LogDriver => "log",
        ArrayDriver => "memory",
        HttpApiDriver api => api.Provider is "resend" or "postmark" or "mailgun" ? api.Provider : "http",
        _ => driver.GetType().Name is { } own && own.Contains('<') ? "custom" : driver.GetType().Name
    };

    // "a@x.test, b@y.test" reaches both at a mail API, so a form field could add recipients. A comma or semicolon is
    // only part of one address inside a quoted name: "Doe, Jane" <jane@x.test>
    private static string OneAddress(string to)
    {
        string bare = QuotedNameRe.Replace(to ?? "", "");
        int brackets = bare.Count(c => c == '<');
        if (bare.Any(c => c is ',' or ';' || char.IsControl(c)) || brackets > 1 || (brackets == 0 && bare.Count(c => c == '@') > 1))
            throw new ArgumentException("A mail goes to one address: call LynMail.Send once for each recipient");
        return to!;
    }

    private static readonly System.Text.RegularExpressions.Regex QuotedNameRe = new("\"(?:[^\"\\\\]|\\\\.)*\"", System.Text.RegularExpressions.RegexOptions.NonBacktracking);

    public static void SendComponent(LynProject project, string componentName, Dictionary<string, object?> props, string to, string subject, string? from = null)
    {
        string html = project.RenderFragment(componentName, props).Html;
        Send(to, subject, html: html, from: from);
    }

    public static string Queue(string to, string subject, string? html = null, string? text = null, string? from = null)
    {
        LynQueue.Define(QueueJob, 3, SendQueued);
        return LynQueue.Dispatch(QueueJob, new Dictionary<string, object?>
        {
            ["to"] = OneAddress(to), ["from"] = from ?? _defaultFrom, ["subject"] = subject, ["html"] = html, ["text"] = text
        });
    }

    internal const string QueueJob = "lyn:mail";

    /// <summary>What a queue worker does with a mail of <see cref="Queue"/>, also in a process that has queued none itself.</summary>
    internal static object? SendQueued(Dictionary<string, object?> payload, LynQueue.JobContext job)
    {
        Send(
            payload.GetValueOrDefault("to")?.ToString() ?? "",
            payload.GetValueOrDefault("subject")?.ToString() ?? "",
            payload.GetValueOrDefault("html")?.ToString(),
            payload.GetValueOrDefault("text")?.ToString(),
            payload.GetValueOrDefault("from")?.ToString());
        return true;
    }
}
