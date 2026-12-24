using System.Net;

namespace LynServer.Http;

/// <summary>
/// Trusted reverse proxies (IPs and CIDR ranges, IPv4 and IPv6; never a DNS lookup). Only a request whose socket
/// peer is one of them may set the client address (X-Forwarded-For, read right to left past trusted hops), the
/// scheme (X-Forwarded-Proto) and the host (X-Forwarded-Host).
/// </summary>
public static class TrustedProxies
{
    public static bool IsTrusted(string? ip, IReadOnlyList<string>? proxies)
    {
        if (proxies is null || proxies.Count == 0 || string.IsNullOrWhiteSpace(ip)) return false;
        if (!TryParse(ip, out var addr)) return false;
        foreach (string entry in proxies)
        {
            if (Matches(addr, entry)) return true;
        }
        return false;
    }

    /// <summary>Sets req.ClientIp and req.IsHttps from forwarded headers when the peer is a trusted proxy.</summary>
    public static void Apply(LynRequest req, IReadOnlyList<string>? proxies)
    {
        if (!IsTrusted(req.RemoteAddr, proxies)) return;
        string? xff = req.Header("x-forwarded-for");
        if (!string.IsNullOrWhiteSpace(xff))
        {
            var hops = xff.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            string? client = null;
            for (int i = hops.Length - 1; i >= 0; i--)
            {
                if (!TryParse(hops[i], out _)) break; // garbage: stop at what we can't read
                client = hops[i];
                if (!IsTrusted(hops[i], proxies)) break;
            }
            if (client is not null) req.ClientIp = Normalize(client);
        }
        else
        {
            string? real = req.Header("x-real-ip")?.Trim();
            if (!string.IsNullOrEmpty(real) && TryParse(real, out _)) req.ClientIp = Normalize(real);
        }
        string? proto = req.Header("x-forwarded-proto");
        if (proto is not null && proto.Split(',')[0].Trim().Equals("https", StringComparison.OrdinalIgnoreCase))
            req.IsHttps = true;
    }

    /// <summary>
    /// What rate limits count an address as: an IPv4 address itself (also when written as ::ffff:a.b.c.d), an IPv6
    /// address by its /64 network, since one client usually holds a whole /64 and could use a new address per try.
    /// </summary>
    public static string RateKey(string? ip)
    {
        if (string.IsNullOrWhiteSpace(ip)) return "unknown";
        if (!TryParse(ip, out var addr)) return ip.Trim();
        if (addr.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6 || IPAddress.IsLoopback(addr)) return addr.ToString();
        byte[] b = addr.GetAddressBytes();
        Array.Clear(b, 8, 8);
        return new IPAddress(b) + "/64";
    }

    private static string Normalize(string ip)
    {
        string a = ip.Trim();
        if (a.StartsWith('[') && a.Contains(']')) a = a[1..a.IndexOf(']')];
        return a;
    }

    private static bool TryParse(string raw, out IPAddress addr)
    {
        string a = Normalize(raw);
        // "1.2.3.4:5678" from some proxies
        int colon = a.IndexOf(':');
        if (colon > 0 && a.IndexOf('.') > 0 && a.LastIndexOf(':') == colon) a = a[..colon];
        if (IPAddress.TryParse(a, out var parsed))
        {
            addr = parsed.IsIPv4MappedToIPv6 ? parsed.MapToIPv4() : parsed;
            return true;
        }
        addr = IPAddress.None;
        return false;
    }

    private static bool Matches(IPAddress addr, string entry)
    {
        string e = entry.Trim();
        int slash = e.IndexOf('/');
        if (slash < 0) return TryParse(e, out var single) && single.Equals(addr);
        if (!TryParse(e[..slash], out var network) || !int.TryParse(e[(slash + 1)..], out int bits)) return false;
        if (network.AddressFamily != addr.AddressFamily) return false;
        byte[] a = addr.GetAddressBytes();
        byte[] n = network.GetAddressBytes();
        if (bits < 0 || bits > a.Length * 8) return false;
        for (int i = 0; i < a.Length && bits > 0; i++, bits -= 8)
        {
            int mask = bits >= 8 ? 0xFF : (0xFF << (8 - bits)) & 0xFF;
            if ((a[i] & mask) != (n[i] & mask)) return false;
        }
        return true;
    }
}
