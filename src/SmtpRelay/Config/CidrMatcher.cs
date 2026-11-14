using System.Net;
using System.Net.Sockets;

namespace SmtpRelay.Config;

/// <summary>A single IP address or CIDR range (IPv4 or IPv6).</summary>
public sealed class CidrMatcher
{
    private readonly IPAddress _network;
    private readonly int _prefix;

    private CidrMatcher(IPAddress network, int prefix) { _network = network; _prefix = prefix; }

    public static bool TryParse(string text, out CidrMatcher? matcher)
    {
        matcher = null;
        var parts = text.Trim().Split('/');
        if (parts.Length > 2 || !IPAddress.TryParse(parts[0], out var ip)) return false;
        var wasMapped = ip.IsIPv4MappedToIPv6;
        ip = Normalize(ip);
        var max = ip.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
        var prefix = max;
        if (parts.Length == 2)
        {
            if (!int.TryParse(parts[1], out prefix) || prefix < 0 || prefix > max) return false;
            if (wasMapped) return false; // ambiguous prefix length for a mapped address
        }
        matcher = new CidrMatcher(ip, prefix);
        return true;
    }

    public bool Contains(IPAddress address)
    {
        address = Normalize(address);
        if (address.AddressFamily != _network.AddressFamily) return false;
        var a = address.GetAddressBytes();
        var n = _network.GetAddressBytes();
        var full = _prefix / 8;
        for (var i = 0; i < full; i++) if (a[i] != n[i]) return false;
        var rem = _prefix % 8;
        if (rem == 0) return true;
        var mask = (byte)(0xFF << (8 - rem));
        return (a[full] & mask) == (n[full] & mask);
    }

    // Treat ::ffff:1.2.3.4 as plain IPv4.
    private static IPAddress Normalize(IPAddress ip) => ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;
}
