using System.Buffers.Text;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace TauSharp.Remote;

/// <summary>
/// What the QR code says: where the computer is, how to recognize it, and a code that lets one phone in. The iPhone's camera opens
/// it in the app, because the app claims <c>tausharp:</c> links.
/// </summary>
/// <param name="Fingerprint">SHA-256 of the computer's certificate. A connection to anything else ends before the phone says a word.</param>
public sealed record PairingLink(string Name, IReadOnlyList<string> Hosts, int Port, string Fingerprint, string Code)
{
    public override string ToString() => $"tausharp://pair?n={Uri.EscapeDataString(Name)}&h={string.Join(',', Hosts.Select(Uri.EscapeDataString))}&p={Port}&f={Fingerprint}&c={Code}";

    public static PairingLink? Parse(string? text)
    {
        if (!Uri.TryCreate(text?.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != "tausharp" || uri.Host != "pair") return null;
        var fields = new Dictionary<string, string>();
        foreach (var part in uri.Query.TrimStart('?').Split('&'))
            if (part.Split('=', 2) is [var key, var value]) fields[key] = value;
        string Get(string key) => Uri.UnescapeDataString(fields.GetValueOrDefault(key) ?? "");
        var hosts = (fields.GetValueOrDefault("h") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).Select(Uri.UnescapeDataString).Take(12).ToList();
        return hosts.Count > 0 && int.TryParse(Get("p"), out var port) && port is > 0 and < 65536 && Secrets.IsKey(Get("f")) && Get("c").Length > 0
            ? new(Get("n") is { Length: > 0 } name ? name : hosts[0], hosts, port, Get("f"), Get("c")) : null;
    }
}

/// <summary>A computer that the phone is connected to, as the phone remembers it.</summary>
/// <param name="Phone">The phone's own id on this computer.</param>
/// <param name="Key">Proves that the computer let this phone in.</param>
public sealed record SavedComputer(string Name, IReadOnlyList<string> Hosts, int Port, string Fingerprint, string Phone, string Key);

public static class Secrets
{
    /// <summary>256 random bits.</summary>
    public static string NewKey() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
    /// <summary>128 random bits, which keeps the QR code small. A code works once and for a few minutes.</summary>
    public static string NewCode() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(16));
    public static string Hash(string secret) => Base64Url.EncodeToString(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));
    public static string Fingerprint(byte[] certificate) => Base64Url.EncodeToString(SHA256.HashData(certificate));
    public static bool Same(string a, string b) => CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));
    public static bool IsKey(string text) => text.Length == 43 && Base64Url.IsValid(text);
}

public static class Network
{
    /// <summary>Names and addresses under which a phone in the same network, or in the same tailnet, finds this computer.</summary>
    public static IReadOnlyList<string> Hosts()
    {
        var found = new List<(int Rank, string Host)>();
        try
        {
            foreach (var n in NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback))
            {
                var p = n.GetIPProperties();
                // Networks of virtual machines and containers have no gateway, and no phone is in them.
                var hasGateway = p.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));
                foreach (var a in p.UnicastAddresses.Select(u => u.Address).Where(a => a.AddressFamily == AddressFamily.InterNetwork && IsNear(a)))
                    if (IsTailscale(a)) found.Add((1, a.ToString()));
                    else if (hasGateway) found.Add((0, a.ToString()));
            }
        }
        catch (NetworkInformationException) { /* The name below may still work. */ }
        // The router can give the computer another address tomorrow. Its name stays, and iPhones find it without a server.
        var name = Dns.GetHostName();
        if (name.Length > 0 && !name.Contains('.')) name += ".local";
        return [.. found.OrderBy(f => f.Rank).Select(f => f.Host).Distinct().Take(6), .. name.Length > 0 ? [name.ToLowerInvariant()] : (string[])[]];
    }

    public static bool HasTailscale(IEnumerable<string> hosts) => hosts.Any(h => IPAddress.TryParse(h, out var a) && IsTailscale(a));

    /// <summary>Tailscale gives each device an address in 100.64.0.0/10, or fd7a:115c:a1e0::/48.</summary>
    public static bool IsTailscale(IPAddress a)
    {
        if (a.IsIPv4MappedToIPv6) a = a.MapToIPv4();
        var b = a.GetAddressBytes();
        return b.Length == 4 ? b[0] == 100 && (b[1] & 0xC0) == 64 : b is [0xfd, 0x7a, 0x11, 0x5c, 0xa1, 0xe0, ..];
    }

    /// <summary>Whether an address is in a private network. TauSharp does not talk to others, even if a router lets them through.</summary>
    public static bool IsNear(IPAddress a)
    {
        if (a.IsIPv4MappedToIPv6) a = a.MapToIPv4();
        if (IPAddress.IsLoopback(a) || a.IsIPv6LinkLocal || IsTailscale(a)) return true;
        var b = a.GetAddressBytes();
        return b.Length == 16 ? (b[0] & 0xFE) == 0xFC : b[0] == 10 || b[0] == 172 && (b[1] & 0xF0) == 16 || b[0] == 192 && b[1] == 168 || b[0] == 169 && b[1] == 254;
    }
}
