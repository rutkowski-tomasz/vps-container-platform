using System.Net;
using System.Net.Sockets;

namespace Adjutant.Edge;

/// <summary>
/// A token bucket per client and address, in a fixed table: 64 KB per limited address and no allocation, however many
/// clients come by. When a flood fills the slots a client maps to, that client is let through rather than blamed for others.
/// </summary>
public sealed class RateLimiter
{
    private const int Slots = 4096, Probe = 4;
    // For each slot: who, and when that client's bucket is full again. One number is a whole token bucket.
    private struct Slot { public ulong Client; public long FullAt; }
    private readonly Slot[] _slots = new Slot[Slots];
    private readonly Lock[] _locks = [.. Enumerable.Range(0, 16).Select(_ => new Lock())];
    private readonly ulong _salt = (ulong)Random.Shared.NextInt64() | 1;

    /// <summary>Zero when the request may pass, otherwise how many milliseconds until the next one may.</summary>
    public long Take(ulong client, int perMinute, long nowMs)
    {
        var cost = Math.Max(1, 60_000 / perMinute);
        var at = (int)(client * _salt >> 52) & (Slots - Probe);
        lock (_locks[at / Probe % _locks.Length])
        {
            var free = -1;
            for (var i = at; i < at + Probe; i++)
            {
                ref var s = ref _slots[i];
                if (s.Client == client)
                {
                    var next = Math.Max(s.FullAt, nowMs) + cost;
                    if (next - nowMs > 60_000) return next - nowMs - 60_000;
                    s.FullAt = next;
                    return 0;
                }
                if (free < 0 && s.FullAt <= nowMs) free = i;
            }
            if (free >= 0) _slots[free] = new Slot { Client = client, FullAt = nowMs + cost };
            return 0;
        }
    }

    /// <summary>An IPv4 address, or the /64 that one IPv6 customer owns, as a number.</summary>
    public static ulong Client(IPAddress? ip)
    {
        if (ip is null) return 0;
        Span<byte> b = stackalloc byte[16];
        if (!ip.TryWriteBytes(b, out var n)) return 0;
        if (ip.AddressFamily == AddressFamily.InterNetworkV6 && ip.IsIPv4MappedToIPv6) { b[12..].CopyTo(b); n = 4; }
        return n == 4 ? 1UL << 32 | System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(b) : System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(b);
    }
}
