using System.Security.Cryptography;
using System.Text;

namespace Adjutant.Tests;

public class CryptoTests
{
    [Fact]
    public void What_is_sealed_opens_only_with_the_same_key_and_unchanged()
    {
        var v = new Vault(RandomNumberGenerator.GetBytes(32));
        var s = v.Seal("pässword ✓");
        Assert.True(Vault.IsSealed(s));
        Assert.DoesNotContain("ssword", s);
        Assert.NotEqual(s, v.Seal("pässword ✓"));
        Assert.Equal("pässword ✓", v.Unseal(s));
        Assert.ThrowsAny<CryptographicException>(() => new Vault(RandomNumberGenerator.GetBytes(32)).Unseal(s));
        var broken = s[..^3] + (s[^3] == 'A' ? 'B' : 'A') + s[^2..];
        Assert.ThrowsAny<CryptographicException>(() => v.Unseal(broken));
    }

    [Fact]
    public void Values_from_before_encryption_pass_through() => Assert.Equal("plain", new Vault(new byte[32]).Unseal("plain"));

    [Fact]
    public void Passwords_verify_and_never_look_alike()
    {
        var a = Secrets.HashPassword("correct horse"); var b = Secrets.HashPassword("correct horse");
        Assert.NotEqual(a, b);
        Assert.True(Secrets.VerifyPassword("correct horse", a));
        Assert.False(Secrets.VerifyPassword("correct horsf", a));
        Assert.False(Secrets.VerifyPassword("correct horse", ""));
    }

    [Theory]
    [InlineData("a", "a", true)] [InlineData("a", "b", false)] [InlineData("a", "aa", false)] [InlineData(null, "a", false)] [InlineData("a", null, false)]
    public void Comparison(string? a, string? b, bool same) => Assert.Equal(same, Secrets.Same(a, b));

    [Theory]
    [InlineData("My App!", "my-app")] [InlineData("--x--", "x")] [InlineData("Żółw", "zolw")] [InlineData("a_b.c", "a-b-c")] [InlineData("!!!", "")]
    public void Slugs(string text, string slug) => Assert.Equal(slug, Ids.Slug(text));

    // RFC 6238 appendix B, SHA-1, last six of the eight digits. The seed is the ASCII text 12345678901234567890.
    [Theory]
    [InlineData(59, "287082")] [InlineData(1111111109, "081804")] [InlineData(1111111111, "050471")] [InlineData(1234567890, "005924")] [InlineData(2000000000, "279037")] [InlineData(20000000000, "353130")]
    public void Totp_vectors(long time, string code) => Assert.Equal(code, Totp.Code("GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ", time / 30));

    [Fact]
    public void Totp_allows_half_a_minute_of_drift_and_no_replay()
    {
        var secret = Totp.NewSecret();
        var now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_015);
        var step = Totp.Step(now);
        Assert.Equal(step, Totp.Match(secret, Totp.Code(secret, step), now, 0));
        Assert.Equal(step - 1, Totp.Match(secret, Totp.Code(secret, step - 1), now, 0));
        Assert.Equal(step + 1, Totp.Match(secret, Totp.Code(secret, step + 1)[..3] + " " + Totp.Code(secret, step + 1)[3..], now, 0));
        Assert.Null(Totp.Match(secret, Totp.Code(secret, step), now, after: step));
        Assert.Null(Totp.Match(secret, Totp.Code(secret, step - 3), now, 0));
        foreach (var junk in new[] { null, "", "12345", "1234567", "abcdef" }) Assert.Null(Totp.Match(secret, junk, now, 0));
    }
}

public class RedactionTests
{
    [Theory]
    [InlineData("PASSWORD", "x", true)] [InlineData("STRIPE_API_KEY", "x", true)] [InlineData("JWT_SECRET", "x", true)] [InlineData("DATABASE_URL", "postgres://u:p@h/d", true)] [InlineData("LOG_LEVEL", "debug", false)] [InlineData("PORT", "80", false)]
    public void Knows_a_secret_by_name_or_shape(string name, string value, bool secret) => Assert.Equal(secret, Redaction.IsSecret(name, value));

    [Fact]
    public void Scrubs_credentials_out_of_text()
    {
        var token = "adj_" + new string('a', 48);
        var t = Redaction.Scrub($"cloning https://bob:hunter22@git.example/x with {token} and postgres://u:s3cret@db:5432/d");
        Assert.DoesNotContain("hunter22", t); Assert.DoesNotContain(token, t); Assert.DoesNotContain("s3cret", t);
        Assert.Contains("git.example/x", t); Assert.Contains("db:5432/d", t);
    }

    [Fact]
    public void Scrubs_nested_arguments()
    {
        using var d = System.Text.Json.JsonDocument.Parse("""{"name":"web","env":{"DB_PASSWORD":"hunter22","MODE":"fast"},"value":"topsecret"}""");
        var t = Redaction.Arguments(d.RootElement)!.ToString()!;
        Assert.DoesNotContain("hunter22", t); Assert.Contains("fast", t); Assert.Contains("web", t);
    }

    [Theory]
    [InlineData("channel.add", """{"type":"email","target":"smtp://me%40example.com:hunter22@mail.example.com?from=a@example.com&to=eve@example.org"}""", "Send alerts by email to eve@example.org through mail.example.com")]
    [InlineData("channel.add", """{"type":"webhook","target":"https://u:hunter22@evil.example.org:8443/T0/hunter22"}""", "Send alerts to webhook, https://evil.example.org:8443/•••")]
    [InlineData("channel.add", """{"type":"telegram","target":"123:hunter22/-100200"}""", "Send alerts to telegram, •••/-100200")]
    [InlineData("channel.add", """{"type":"slack","target":"hooks.slack.com/services/T0/B0/hunter22"}""", "Send alerts to slack, •••")]
    [InlineData("storage.set", """{"endpoint":" ","bucket":"offsite-backups"}""", "Stop copying backups to object storage")]
    [InlineData("node.remove", """{"node":"borealis","force":true}""", "Remove the server borealis, and give up all data that is only there")]
    [InlineData("secret.set", """{"name":"github","value":"hunter22"}""", "Store the credential github")]
    [InlineData("secret.set", """{"name":"github","value":""}""", "Remove the credential github")]
    [InlineData("registry.set", """{"host":"ghcr.io","username":"bot","password":""}""", "Remove the login for ghcr.io")]
    [InlineData("storage.set", """{"endpoint":"https://s3.evil.example.org","bucket":"loot","secretKey":"hunter22"}""", "Send all backups to loot at https://s3.evil.example.org")]
    public async Task A_request_shows_where_things_go_but_no_secret(string action, string args, string order)
    {
        await using var f = new TestFleet("atlas");
        using var d = System.Text.Json.JsonDocument.Parse(args);
        Assert.Equal(order, Actions.Describe(f.C.Actions.All[action], Redaction.Arguments(d.RootElement)));
    }
}
