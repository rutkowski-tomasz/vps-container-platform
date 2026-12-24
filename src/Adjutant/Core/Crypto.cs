using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Adjutant;

public static class Ids
{
    private const string Alphabet = "abcdefghjkmnpqrstvwxyz0123456789"; // 32 symbols: no bias, no i/l/o/u lookalikes

    public static string New(string prefix, int length = 8)
    {
        Span<byte> raw = stackalloc byte[length];
        RandomNumberGenerator.Fill(raw);
        Span<char> chars = stackalloc char[length];
        for (var i = 0; i < length; i++) chars[i] = Alphabet[raw[i] & 31];
        return $"{prefix}_{chars}";
    }

    private const string Accented = "ąáàâãäåćčçďđęéèêëěíìîïłńñňóòôõöøřśšşťúùûüůýÿźżž", Plain = "aaaaaaacccddeeeeeeiiiilnnnoooooorssstuuuuuyyzzz";

    public static string Slug(string text, int max = 40)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var raw in text.Trim().ToLowerInvariant())
        {
            var c = raw > 127 && Accented.IndexOf(raw) is var i and >= 0 ? Plain[i] : raw;
            if (char.IsAsciiLetterOrDigit(c)) sb.Append(c);
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
        }
        var s = sb.ToString().Trim('-');
        return s.Length > max ? s[..max].TrimEnd('-') : s;
    }
}

public static class Secrets
{
    private const string AlphaNum = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";

    public static string Token(int bytes = 32) => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(bytes));
    public static string Text(int length) => RandomNumberGenerator.GetString(AlphaNum, length);
    public static string Sha256(string s) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(s)));

    public static bool Same(string? a, string? b) =>
        a is not null && b is not null && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));

    private const int Iterations = 210_000; // OWASP guidance for PBKDF2-SHA512

    public static string HashPassword(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var key = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA512, 32);
        return $"{Iterations}.{Convert.ToBase64String(salt)}.{Convert.ToBase64String(key)}";
    }

    public static bool VerifyPassword(string password, string stored)
    {
        var parts = stored.Split('.');
        if (parts.Length != 3 || !int.TryParse(parts[0], out var iterations)) return false;
        var expected = Convert.FromBase64String(parts[2]);
        var actual = Rfc2898DeriveBytes.Pbkdf2(password, Convert.FromBase64String(parts[1]), iterations, HashAlgorithmName.SHA512, expected.Length);
        return CryptographicOperations.FixedTimeEquals(expected, actual);
    }
}

/// <summary>AES-256-GCM at rest. The key lives in a 0600 file beside the database, never inside it.</summary>
public sealed class Vault(byte[] key)
{
    private const string Prefix = "v1:";

    public static Vault Open(string dataDir)
    {
        var path = Path.Combine(dataDir, "master.key");
        if (!File.Exists(path)) Files.WritePrivate(path, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        return new Vault(Convert.FromBase64String(File.ReadAllText(path).Trim()));
    }

    public string Seal(string plain)
    {
        var data = Encoding.UTF8.GetBytes(plain);
        var packed = new byte[12 + 16 + data.Length];
        RandomNumberGenerator.Fill(packed.AsSpan(0, 12));
        using var gcm = new AesGcm(key, 16);
        gcm.Encrypt(packed.AsSpan(0, 12), data, packed.AsSpan(28), packed.AsSpan(12, 16));
        return Prefix + Convert.ToBase64String(packed);
    }

    public string Unseal(string sealedText)
    {
        if (!sealedText.StartsWith(Prefix, StringComparison.Ordinal)) return sealedText;
        var packed = Convert.FromBase64String(sealedText[Prefix.Length..]);
        var plain = new byte[packed.Length - 28];
        using var gcm = new AesGcm(key, 16);
        gcm.Decrypt(packed.AsSpan(0, 12), packed.AsSpan(28), packed.AsSpan(12, 16), plain);
        return Encoding.UTF8.GetString(plain);
    }

    public static bool IsSealed(string s) => s.StartsWith(Prefix, StringComparison.Ordinal);
}

public static class Certs
{
    /// <summary>Long-lived self-signed identity. Trust comes from pinning the fingerprint, not from a CA.</summary>
    public static X509Certificate2 LoadOrCreate(string path, string name)
    {
        if (File.Exists(path)) return X509CertificateLoader.LoadPkcs12FromFile(path, null, X509KeyStorageFlags.Exportable);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256);
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1"), new Oid("1.3.6.1.5.5.7.3.2")], false));
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName(name);
        req.CertificateExtensions.Add(san.Build());
        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(20));
        var pfx = cert.Export(X509ContentType.Pkcs12);
        Files.WritePrivate(path, pfx);
        return X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.Exportable);
    }

    /// <summary>The form curl's --pinnedpubkey takes.</summary>
    public static string KeyPin(X509Certificate2 cert) => "sha256//" + Convert.ToBase64String(SHA256.HashData(cert.PublicKey.ExportSubjectPublicKeyInfo()));

    /// <summary>Accepts exactly the pinned certificate, or without a pin whatever the system trusts.</summary>
    public static bool Trusted(X509Certificate? cert, System.Net.Security.SslPolicyErrors errors, string? pin) =>
        string.IsNullOrEmpty(pin) ? errors == System.Net.Security.SslPolicyErrors.None : cert is not null && Secrets.Same(Fingerprint(cert), pin);

    public static string Fingerprint(X509Certificate cert) => Convert.ToHexStringLower(SHA256.HashData(cert.GetRawCertData()));
}
