using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Adjutant.Tests;

/// <summary>Alerts by email against a mail server that writes down what it hears.</summary>
public class MailTests
{
    private static readonly X509Certificate2 Cert = Make();
    private static X509ChainPolicy Trust => new() { TrustMode = X509ChainTrustMode.CustomRootTrust, CustomTrustStore = { Cert }, RevocationMode = X509RevocationMode.NoCheck };

    private static X509Certificate2 Make()
    {
        using var key = RSA.Create(2048);
        var q = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder(); names.AddDnsName("localhost"); names.AddIpAddress(IPAddress.Loopback);
        q.CertificateExtensions.Add(names.Build());
        q.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        return X509CertificateLoader.LoadPkcs12(q.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1)).Export(X509ContentType.Pkcs12), null);
    }

    private sealed class Server : IDisposable
    {
        private readonly TcpListener _l = new(IPAddress.Loopback, 0);
        public readonly List<string> Heard = [];
        public string Message = "";
        public bool Encrypted;
        public int Port => ((IPEndPoint)_l.LocalEndpoint).Port;

        public Server(bool tls = false, bool offer = true, string auth = "AUTH PLAIN LOGIN", string? refuse = null, string smuggle = "", bool hangUp = false)
        {
            _l.Start();
            _ = Task.Run(async () =>
            {
                using var c = await _l.AcceptTcpClientAsync();
                Stream s = c.GetStream();
                async Task Wrap() { var t = new SslStream(s); await t.AuthenticateAsServerAsync(Cert); s = t; Encrypted = true; }
                async Task Say(string x) => await s.WriteAsync(Encoding.ASCII.GetBytes(x + "\r\n"));
                async Task<string?> Line() { var b = new List<byte>(); var one = new byte[1]; while (await s.ReadAsync(one) == 1) { if (one[0] == '\n') return Encoding.ASCII.GetString([.. b]).TrimEnd('\r'); b.Add(one[0]); } return null; }
                if (tls) await Wrap();
                await Say("220 mail ready");
                while (await Line() is { } line)
                {
                    Heard.Add(line);
                    if (refuse is not null && line.StartsWith(refuse, StringComparison.Ordinal)) { await Say("550 5.7.1 not from you"); continue; }
                    if (line.StartsWith("EHLO", StringComparison.Ordinal)) await Say(offer && !Encrypted ? "250-mail\r\n250-SIZE 1000000\r\n250 STARTTLS" : $"250-mail\r\n250 {auth}");
                    else if (line == "STARTTLS") { await Say("220 go ahead" + smuggle); await Wrap(); }
                    else if (line.StartsWith("AUTH PLAIN", StringComparison.Ordinal)) await Say("235 ok");
                    else if (line == "AUTH LOGIN") { await Say("334 VXNlcm5hbWU6"); Heard.Add((await Line())!); await Say("334 UGFzc3dvcmQ6"); Heard.Add((await Line())!); await Say("235 ok"); }
                    else if (line == "DATA") { await Say("354 go on"); var m = new StringBuilder(); while (await Line() is { } l && l != ".") m.Append(l).Append("\r\n"); Message = m.ToString(); await Say("250 queued"); }
                    else if (line == "QUIT") { if (!hangUp) await Say("221 bye"); return; }
                    else await Say("250 ok");
                }
            });
        }

        public MailRoute Route(string scheme = "smtp") => MailRoute.Parse($"{scheme}://me%40example.com:p%3Ass%2Fw@localhost:{Port}?from=alerts@example.com&to=a@example.com,b@example.com");
        public string Body => Encoding.UTF8.GetString(Convert.FromBase64String(Message[(Message.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4)..].Replace("\r\n", "")));
        public void Dispose() => _l.Dispose();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_alert_travels_encrypted_and_arrives_whole(bool tls)
    {
        using var s = new Server(tls);
        var subject = "shop/żółw is down 🐢 " + new string('ü', 80);
        await Mail.Send(s.Route(tls ? "smtps" : "smtp"), subject, "It said:\r\n.\r\nQUIT\r\nżegnaj", TestContext.Current.CancellationToken, Trust);
        Assert.True(s.Encrypted);
        Assert.Equal("\0me@example.com\0p:ss/w", Encoding.UTF8.GetString(Convert.FromBase64String(s.Heard.Single(h => h.StartsWith("AUTH PLAIN "))[11..])));
        Assert.Contains("MAIL FROM:<alerts@example.com>", s.Heard);
        Assert.Contains("RCPT TO:<b@example.com>", s.Heard);
        Assert.Equal("It said:\r\n.\r\nQUIT\r\nżegnaj", s.Body);
        Assert.All(s.Message.Split("\r\n"), l => Assert.True(l.Length <= 78 && l.All(char.IsAscii), l));
        var words = s.Message.Split("Subject: ")[1].Split("\r\nDate:")[0].Split("\r\n ");
        Assert.Equal(subject, string.Concat(words.Select(w => Encoding.UTF8.GetString(Convert.FromBase64String(w[10..^2])))));
    }

    [Fact]
    public async Task One_dead_mailbox_does_not_silence_the_others()
    {
        using var s = new Server(refuse: "RCPT TO:<a@", hangUp: true);
        var e = await Assert.ThrowsAsync<Refusal>(() => Mail.Send(s.Route(), "x", "hello", TestContext.Current.CancellationToken, Trust));
        Assert.StartsWith("Everybody else got it, but not a@example.com: ", e.Message);
        Assert.Equal("hello", s.Body);
        using var none = new Server(refuse: "RCPT");
        Assert.DoesNotContain("Everybody", (await Assert.ThrowsAsync<Refusal>(() => Mail.Send(none.Route(), "x", "y", TestContext.Current.CancellationToken, Trust))).Message);
        Assert.Equal("", none.Message);
    }

    [Fact]
    public async Task A_password_never_travels_in_the_open_or_to_a_stranger()
    {
        using (var s = new Server())
        {
            Assert.Contains("not trusted", (await Assert.ThrowsAsync<Refusal>(() => Mail.Send(s.Route(), "x", "y", default))).Message);
            Assert.DoesNotContain(s.Heard, h => h.StartsWith("AUTH"));
        }
        using (var s = new Server(smuggle: "\r\n250 AUTH LOGIN"))
        {
            Assert.Contains("before encryption", (await Assert.ThrowsAsync<Refusal>(() => Mail.Send(s.Route(), "x", "y", default, Trust))).Message);
            Assert.DoesNotContain(s.Heard, h => h.StartsWith("AUTH"));
        }
    }

    [Fact]
    public async Task What_the_server_objects_to_is_passed_on()
    {
        using var s = new Server(tls: true, refuse: "MAIL FROM");
        Assert.Equal("The mail server said: 550 5.7.1 not from you", (await Assert.ThrowsAsync<Refusal>(() => Mail.Send(s.Route("smtps"), "x", "y", default, Trust))).Message);
        using var old = new Server(tls: true, auth: "AUTH LOGIN");
        await Mail.Send(old.Route("smtps"), "x", "y", default, Trust);
        Assert.Contains(Convert.ToBase64String("p:ss/w"u8), old.Heard);
    }

    [Theory]
    [InlineData("smtp://mail.example.com?from=a@example.com&to=b@example.com", 587, false)]
    [InlineData("smtp://mail.example.com:25?from=a@example.com&to=b@example.com", 25, false)]
    [InlineData("smtps://a%40example.com:x@mail.example.com?to=b@example.com", 465, true)]
    [InlineData("smtps://a%40example.com:x@mail.example.com:2465?to=b@example.com", 2465, true)]
    public void Ports_follow_the_scheme(string target, int port, bool tls)
    {
        var r = MailRoute.Parse(target);
        Assert.Equal((port, tls, "a@example.com"), (r.Port, r.Tls, r.From));
    }

    [Theory]
    [InlineData("https://hooks.example.com/x", "Email needs")]
    [InlineData("smtp://mail.example.com?from=a@example.com", "Who should get")]
    [InlineData("smtp://bot:x@mail.example.com?to=a@example.com", "come from")]
    [InlineData("smtp://m.example.com?from=a@example.com&to=b@example.com%3E%0D%0ADATA", "not an email address")]
    [InlineData("smtp://m.example.com?from=Eve%20%3Ca@example.com%3E&to=b@example.com", "not an email address")]
    public void What_cannot_work_is_said_at_once(string target, string why) => Assert.Contains(why, Assert.Throws<Refusal>(() => MailRoute.Parse(target)).Message);
}
