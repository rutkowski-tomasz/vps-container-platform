using System.Net;

namespace Adjutant.Edge;

/// <summary>
/// Behind Cloudflare every visitor seems to come from Cloudflare, so one visitor limit would hit them all. It says who is
/// really asking in a header, and only its own servers are believed. The list is https://www.cloudflare.com/ips.
/// </summary>
public static class Cloudflare
{
    private static readonly IPNetwork[] V4 = [.. "173.245.48.0/20 103.21.244.0/22 103.22.200.0/22 103.31.4.0/22 141.101.64.0/18 108.162.192.0/18 190.93.240.0/20 188.114.96.0/20 197.234.240.0/22 198.41.128.0/17 162.158.0.0/15 104.16.0.0/13 104.24.0.0/14 172.64.0.0/13 131.0.72.0/22".Split(' ').Select(IPNetwork.Parse)];
    private static readonly IPNetwork[] V6 = [.. "2400:cb00::/32 2606:4700::/32 2803:f800::/32 2405:b500::/32 2405:8100::/32 2a06:98c0::/29 2c0f:f248::/32".Split(' ').Select(IPNetwork.Parse)];

    /// <summary>Puts the visitor's address where everything after this looks for it.</summary>
    public static void Unmask(HttpContext ctx)
    {
        if (ctx.Request.Headers["CF-Connecting-IP"] is not [{ Length: > 0 } said] || ctx.Connection.RemoteIpAddress is not { } from) return;
        if (Owns(from) && IPAddress.TryParse(said, out var visitor)) ctx.Connection.RemoteIpAddress = visitor;
    }

    public static bool Owns(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        foreach (var net in ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? V4 : V6) if (net.Contains(ip)) return true;
        return false;
    }
}
