using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace LynServer.Http;

/// <summary>
/// Whether a request comes from this computer, for what only the developer may use: Lyn Studio, hot reload, the Admin
/// Console without a sign-in and its quick sign-in.
///
/// A connection from 127.0.0.1 isn't enough: a tunnel (ngrok, cloudflared) or a reverse proxy runs on this computer
/// too, and connects from 127.0.0.1 for a visitor anywhere. Most say who they connect for in a header, so every address
/// in such a header has to be this computer's as well. Headers only ever make a visitor less local: one who connects
/// from elsewhere and sends X-Forwarded-For: 127.0.0.1 stays remote.
///
/// What passes on no address can't be told from a browser here: raw TCP (ssh -R, ngrok tcp), and a proxy that isn't set
/// to send X-Forwarded-For, such as nginx with only proxy_pass.
/// </summary>
internal static class LocalVisitor
{
    // Headers in which proxies name the visitor's address, in the order a refusal names them
    private static readonly string[] AddressHeaders =
    {
        "x-forwarded-for", "x-real-ip", "cf-connecting-ip", "true-client-ip", "x-client-ip", "x-cluster-client-ip", "fly-client-ip"
    };
    // Also names that end like these (X-Original-Forwarded-For, Fastly-Client-IP), and Cloudflare's CF-Connecting-IPv6
    private static readonly Regex NamesAnAddress = new(@"^(?:.*-)?(?:forwarded-for|real-ip|connecting-ip(?:v6)?|client-ip)\z", RegexOptions.CultureInvariant);
    // The next name=value of a Forwarded header (RFC 7239), the value in quotes or without, up to a separator or the end
    private static readonly Regex ForwardedPair = new(@"\G[ \t;,]*(?:([\w!#$%&'*+.^`|~-]+)[ \t]*=[ \t]*(""[^""\\]*""|[^\s;,""\\]+)[ \t]*(?=[;,]|\z)|\z)", RegexOptions.CultureInvariant);
    // 192.0.2.1:4711, [2001:db8::1]:4711 or localhost, the port optional
    private static readonly Regex WithPort = new(@"^(?:\[([^\[\]]*:[^\[\]]*)\]|([^:\[\]]+))(?::[0-9]+)?\z", RegexOptions.CultureInvariant);
    private const string Byte = "(?:25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9])";
    // Addresses written in full: no 127.1, octal, hex, /8 or %zone, which .NET would accept
    private static readonly Regex Ipv4 = new($@"^{Byte}(?:\.{Byte}){{3}}\z", RegexOptions.CultureInvariant);
    private static readonly Regex Ipv6 = new($@"^[0-9a-f:]*:(?:[0-9a-f]*|{Byte}(?:\.{Byte}){{3}})\z", RegexOptions.CultureInvariant);

    /// <summary>Starts from the address that connected, never from one a trusted proxy or the app's code named.</summary>
    public static bool IsLocal(LynRequest req) =>
        IsLoopback(req.PeerAddr) && IsLocalHop(req.ClientIp) && RemoteHeader(req.Headers) is null;

    /// <summary>The first header that says the request was made for someone elsewhere, as "name: value", or null.</summary>
    public static string? RemoteHeader(IReadOnlyDictionary<string, string> headers)
    {
        headers.TryGetValue("host", out string? host);
        return headers
            // Every spelling counts (X_Forwarded_For, X.Real.IP): servers and gateways exist that read them as one
            .Select(h => (Name: Regex.Replace(h.Key.Trim().ToLowerInvariant(), "[^a-z0-9]", "-"), Value: (h.Value ?? "").Trim()))
            .Where(h => h.Value.Length > 0 && NamesSomeoneElse(h.Name, h.Value, host))
            .OrderBy(h => (uint)Array.IndexOf(AddressHeaders, h.Name)) // (the others, -1, come last)
            .Select(h => $"{h.Name}: {(h.Value.Length > 100 ? h.Value[..100] : h.Value)}")
            .FirstOrDefault();
    }

    private static bool NamesSomeoneElse(string name, string value, string? host)
    {
        switch (name)
        {
            case "forwarded":
                return IsForwardedElsewhere(value, host);
            // A tunnel that asks for localhost here tells the name the visitor used. ASP.NET Core's forwarded-headers
            // middleware keeps the name asked for as X-Original-Host when it puts another one in Host
            case "x-forwarded-host" or "x-original-host":
                return value.Split(',').Any(n => IsAnotherHost(n, host));
            // That middleware has put an address from X-Forwarded-For in place of the one that connected, and may have
            // removed the visitor's from the list: nobody can say who is asking
            case "x-original-for":
                return true;
            default:
                return NamesAnAddress.IsMatch(name) && !value.Split(',').All(IsLocalHop);
        }
    }

    /// <summary>
    /// Whether a Forwarded header names an address or a host elsewhere, or isn't name=value pairs from end to end: a visitor
    /// sends its first part and the proxy adds the rest, so "for=127.0.0.1 x", a quote left open or one behind a backslash could hide the proxy's.
    /// Without any for= a proxy doesn't say for whom it asks.
    /// </summary>
    private static bool IsForwardedElsewhere(string value, string? host)
    {
        bool said = false;
        for (int at = 0; at < value.Length;)
        {
            var m = ForwardedPair.Match(value, at);
            if (!m.Success) return true;
            at = m.Index + m.Length;
            string given = Unquoted(m.Groups[2].Value);
            switch (m.Groups[1].Value.ToLowerInvariant())
            {
                case "for":
                    if (given.Length == 0 || !IsLocalHop(given)) return true;
                    said = true;
                    break;
                case "host":
                    if (IsAnotherHost(given, host)) return true;
                    break;
            }
        }
        return !said;
    }

    private static bool IsAnotherHost(string name, string? host)
    {
        string n = Unquoted(name);
        return n.Length > 0 && !IsLocalHost(n) && HostName(n) != HostName(host);
    }

    // Without the white space around it and one pair of quotes. A quote without its other half stays: that is no address
    private static string Unquoted(string value)
    {
        string v = value.Trim();
        return v.Length > 1 && v.StartsWith('"') && v.EndsWith('"') ? v[1..^1].Trim() : v;
    }

    // One hop: an address, maybe with a port, maybe in quotes. Anything else ("unknown", two addresses) is remote: a quote
    // the visitor left open can swallow what the proxy added. An empty one says nothing
    private static bool IsLocalHop(string hop)
    {
        string h = Unquoted(hop);
        return h.Length == 0 || IsLoopback(WithoutPort(h));
    }

    private static string WithoutPort(string s)
    {
        var m = WithPort.Match(s);
        return !m.Success ? s : m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
    }

    /// <summary>Whether an address is this computer's: 127.0.0.0/8 or ::1, also written [::1] or ::ffff:127.0.0.1.</summary>
    public static bool IsLoopback(string? address)
    {
        string a = (address ?? "").Trim().ToLowerInvariant();
        if (a.StartsWith('[') && a.EndsWith(']') && a.Contains(':')) a = a[1..^1]; // ([localhost] is no name)
        if (a == "localhost") return true;
        if (!(Ipv4.IsMatch(a) || Ipv6.IsMatch(a)) || !IPAddress.TryParse(a, out var ip)) return false;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        return ip.AddressFamily == AddressFamily.InterNetwork ? ip.GetAddressBytes()[0] == 127 : ip.Equals(IPAddress.IPv6Loopback);
    }

    /// <summary>Whether a Host header names this computer: localhost, *.localhost, 127.0.0.1 or [::1], with any port.</summary>
    public static bool IsLocalHost(string? host)
    {
        string name = HostName(host);
        return IsLoopback(name) || (name.EndsWith(".localhost", StringComparison.Ordinal) && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_'));
    }

    /// <summary>The name in a Host header, in lower case, without its port, IPv6 brackets or the dot at the end.</summary>
    public static string HostName(string? host)
    {
        string h = WithoutPort((host ?? "").Trim().ToLowerInvariant());
        return h.EndsWith('.') ? h[..^1] : h;
    }

    /// <summary>For a refusal: which header told, when one did. Otherwise nothing.</summary>
    public static string Reason(LynRequest req) =>
        RemoteHeader(req.Headers) is { } header
            ? $". This request is from another computer, or came through a proxy or tunnel ({header}): open it at localhost, on the app's own port"
            : "";
}
