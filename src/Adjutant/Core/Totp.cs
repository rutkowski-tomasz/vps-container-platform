using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Adjutant;

/// <summary>The six digits of an authenticator app (RFC 6238 with SHA-1, 30 seconds: the one variant every app supports).</summary>
public static class Totp
{
    private const string Base32 = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    public static string NewSecret() => RandomNumberGenerator.GetString(Base32, 32); // 160 bits

    public static string Uri(string secret, string account, string host) =>
        $"otpauth://totp/{System.Uri.EscapeDataString("Adjutant:" + account)}?secret={secret}&issuer={System.Uri.EscapeDataString(host.Length > 0 ? "Adjutant " + host : "Adjutant")}";

    public static long Step(DateTimeOffset at) => at.ToUnixTimeSeconds() / 30;

    public static string Code(string secret, long step)
    {
        Span<byte> message = stackalloc byte[8], mac = stackalloc byte[20];
        BinaryPrimitives.WriteInt64BigEndian(message, step);
#pragma warning disable CA5350 // the standard fixes SHA-1 here; HMAC does not depend on its collision resistance
        HMACSHA1.HashData(Decode(secret), message, mac);
#pragma warning restore CA5350
        var n = BinaryPrimitives.ReadInt32BigEndian(mac[(mac[19] & 15)..]) & int.MaxValue;
        return (n % 1_000_000).ToString("D6");
    }

    /// <summary>The step a code belongs to, allowing for clocks half a minute apart, or null. Steps up to <paramref name="after"/> were used already.</summary>
    public static long? Match(string secret, string? code, DateTimeOffset now, long after)
    {
        code = code?.Replace(" ", "", StringComparison.Ordinal);
        if (code is not { Length: 6 }) return null;
        long? found = null;
        for (var step = Step(now) - 1; step <= Step(now) + 1; step++) if (Secrets.Same(Code(secret, step), code) && step > after) found = step;
        return found;
    }

    private static byte[] Decode(string text)
    {
        var bytes = new byte[text.Length * 5 / 8];
        int buffer = 0, bits = 0, at = 0;
        foreach (var c in text)
        {
            buffer = (buffer << 5 | Base32.IndexOf(c)) & 0xFFFF;
            if ((bits += 5) >= 8) bytes[at++] = (byte)(buffer >> (bits -= 8));
        }
        return bytes;
    }
}
