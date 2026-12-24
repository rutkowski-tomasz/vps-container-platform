using System.Globalization;
using System.Net;
using System.Net.Mail;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Adjutant.Server;

/// <summary>Where alerts by email go: which mail server, as whom, and to whom.</summary>
public sealed record MailRoute(string Host, int Port, bool Tls, string User, string Password, string From, IReadOnlyList<string> To)
{
    /// <summary>smtp://user:password@host:587?from=a@example.com&amp;to=b@example.com, or smtps:// for servers that start with TLS.</summary>
    public static MailRoute Parse(string target)
    {
        if (!Uri.TryCreate(target, UriKind.Absolute, out var u) || u.Scheme is not ("smtp" or "smtps") || u.Host.Length == 0)
            throw new Refusal("Email needs smtp://user:password@host:587?from=you@example.com&to=you@example.com, with %40 for an @ in the user name.");
        var tls = u.Scheme == "smtps";
        var login = u.UserInfo.Split(':', 2);
        var user = Uri.UnescapeDataString(login[0]);
        var query = u.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Split('=', 2)).Where(p => p.Length == 2).ToLookup(p => p[0], p => Uri.UnescapeDataString(p[1]));
        var from = query["from"].FirstOrDefault() ?? (user.Contains('@') ? user : throw new Refusal("Which address should the email come from? Add from=…"));
        var to = query["to"].SelectMany(t => t.Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries)).Distinct().ToList();
        if (to.Count is 0 or > 20) throw new Refusal(to.Count == 0 ? "Who should get the email? Add to=…" : "That is more than 20 recipients. Use a mailing list.");
        // .NET takes 25 for granted, which is for servers among themselves. Only somebody who writes it gets it.
        var port = u.Port is 25 or <= 0 && !target.Contains(u.Host + ":25", StringComparison.OrdinalIgnoreCase) ? tls ? 465 : 587 : u.Port;
        return new(u.IdnHost, port, tls, user, login.Length > 1 ? Uri.UnescapeDataString(login[1]) : "", Clean(from), [.. to.Select(Clean)]);
    }

    /// <summary>A bare address and nothing that could become another line of the conversation.</summary>
    private static string Clean(string address) =>
        address.Length < 255 && address.All(c => c is > ' ' and < (char)127 and not ('<' or '>')) && MailAddress.TryCreate(address, out var a) && a.Address == address ? address : throw new Refusal($"'{Text.Clip(address, 80)}' is not an email address.");
}

/// <summary>As much SMTP as an alert needs: one message, one connection, and never a password without TLS.</summary>
public static class Mail
{
    /// <param name="trust">Which certificates to accept, if not those the system trusts.</param>
    public static async Task Send(MailRoute r, string subject, string body, CancellationToken ct, X509ChainPolicy? trust = null)
    {
        using var tcp = new TcpClient();
        try { await tcp.ConnectAsync(r.Host, r.Port, ct); }
        catch (SocketException e) { throw new Refusal($"{r.Host}:{r.Port} cannot be reached: {e.Message}.{(r.Port is 25 or 465 ? " Many hosters block this port; 587 usually works." : "")}", 502); }
        var talk = new Conversation(tcp.GetStream());
        try
        {
            if (r.Tls) await talk.Secure(r.Host, trust, ct);
            await talk.Expect("220", ct);
            var me = tcp.Client.LocalEndPoint is IPEndPoint { Address: var ip } ? ip.AddressFamily == AddressFamily.InterNetworkV6 && !ip.IsIPv4MappedToIPv6 ? $"[IPv6:{ip}]" : $"[{ip.MapToIPv4()}]" : "[127.0.0.1]";
            var can = await talk.Say($"EHLO {me}", "250", ct);
            if (!r.Tls && Has(can, "STARTTLS"))
            {
                await talk.Say("STARTTLS", "220", ct);
                await talk.Secure(r.Host, trust, ct);
                can = await talk.Say($"EHLO {me}", "250", ct); // what was said before could have come from anybody
            }
            else if (!r.Tls && !(tcp.Client.RemoteEndPoint is IPEndPoint { Address: var there } && IPAddress.IsLoopback(there))) throw new Refusal($"{r.Host} does not offer encryption on port {r.Port}, so nothing was sent.", 502);
            if (r.User.Length > 0)
            {
                if (can.FirstOrDefault(l => l.StartsWith("AUTH", StringComparison.OrdinalIgnoreCase))?.Contains("PLAIN", StringComparison.OrdinalIgnoreCase) == true)
                    await talk.Say("AUTH PLAIN " + Base64($"\0{r.User}\0{r.Password}"), "235", ct);
                else
                {
                    await talk.Say("AUTH LOGIN", "334", ct);
                    await talk.Say(Base64(r.User), "334", ct);
                    await talk.Say(Base64(r.Password), "235", ct);
                }
            }
            await talk.Say($"MAIL FROM:<{r.From}>", "250", ct);
            var refused = new List<string>();
            foreach (var to in r.To) try { await talk.Say($"RCPT TO:<{to}>", "25", ct); } catch (Refusal e) { refused.Add($"{to}: {e.Message}"); }
            if (refused.Count == r.To.Count) throw new Refusal(string.Join(" ", refused), 502);
            await talk.Say("DATA", "354", ct);
            await talk.Say(Compose(r, subject, body, DateTimeOffset.UtcNow) + "\r\n.", "250", ct);
            try { await talk.Say("QUIT", "221", ct); } catch (Exception e) when (e is IOException or Refusal or OperationCanceledException) { /* it has the message */ }
            // One mailbox that is gone must not silence the alerts for everybody else.
            if (refused.Count > 0) throw new Refusal($"Everybody else got it, but not {string.Join(" ", refused)}", 502);
        }
        catch (System.Security.Authentication.AuthenticationException e) { throw new Refusal($"The certificate of {r.Host} is not trusted, so nothing was sent: {e.InnerException?.Message ?? e.Message}", 502); }
        catch (IOException) { throw new Refusal($"{r.Host} hung up.{(r.Tls ? "" : " If it expects TLS from the start, use smtps:// and port 465.")}", 502); }
        finally { await talk.DisposeAsync(); }
    }

    /// <summary>Everything that people wrote is base64, so no text of theirs can end the message or add a header.</summary>
    public static string Compose(MailRoute r, string subject, string body, DateTimeOffset at)
    {
        var m = new StringBuilder();
        m.Append("From: Adjutant <").Append(r.From).Append(">\r\nTo: ").Append(string.Join(",\r\n ", r.To)).Append("\r\nSubject: ");
        // A line with an encoded word may be 76 characters long, and a word must not cut a character in two.
        var words = new List<string>(); var word = new StringBuilder(); var size = 0;
        foreach (var rune in Text.Clip(subject, 200).EnumerateRunes())
        {
            if (size + rune.Utf8SequenceLength > 39) { words.Add(word.ToString()); word.Clear(); size = 0; }
            word.Append(rune); size += rune.Utf8SequenceLength;
        }
        words.Add(word.ToString());
        m.Append(string.Join("\r\n ", words.Select(w => $"=?utf-8?B?{Base64(w)}?=")));
        m.Append("\r\nDate: ").Append(at.ToString("ddd, dd MMM yyyy HH:mm:ss +0000", CultureInfo.InvariantCulture)).Append("\r\nMessage-ID: <").Append(Secrets.Token(16)).Append(r.From.AsSpan(r.From.IndexOf('@'))).Append('>');
        m.Append("\r\nAuto-Submitted: auto-generated\r\nMIME-Version: 1.0\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Transfer-Encoding: base64\r\n\r\n");
        return m.Append(Convert.ToBase64String(Encoding.UTF8.GetBytes(body), Base64FormattingOptions.InsertLineBreaks)).ToString();
    }

    private static string Base64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s));
    private static bool Has(List<string> can, string word) => can.Any(l => l.Equals(word, StringComparison.OrdinalIgnoreCase));

    private sealed class Conversation(Stream stream) : IAsyncDisposable
    {
        private readonly byte[] _buffer = new byte[4096];
        private int _from, _to;

        public async Task Secure(string host, X509ChainPolicy? trust, CancellationToken ct)
        {
            if (_from < _to) throw new Refusal($"{host} said something before encryption began, so nothing was sent.", 502);
            var tls = new SslStream(stream);
            stream = tls;
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = host, CertificateChainPolicy = trust }, ct);
        }

        public async Task<List<string>> Say(string line, string expect, CancellationToken ct)
        {
            await stream.WriteAsync(Encoding.ASCII.GetBytes(line + "\r\n"), ct);
            await stream.FlushAsync(ct);
            return await Expect(expect, ct);
        }

        /// <summary>One answer, which can have several lines; each comes back without its code.</summary>
        public async Task<List<string>> Expect(string code, CancellationToken ct)
        {
            var lines = new List<string>();
            while (lines.Count < 100)
            {
                var line = await Line(ct);
                lines.Add(line.Length > 4 ? line[4..].Trim() : "");
                if (line.Length > 3 && line[3] == '-') continue;
                return line.StartsWith(code, StringComparison.Ordinal) ? lines : throw new Refusal($"The mail server said: {Text.Clip(line, 300)}", 502);
            }
            throw new Refusal("The mail server does not stop talking.", 502);
        }

        private async Task<string> Line(CancellationToken ct)
        {
            var line = new StringBuilder();
            while (line.Length < 2000)
            {
                if (_from == _to) { _from = 0; _to = await stream.ReadAsync(_buffer, ct); if (_to == 0) throw new IOException("closed"); }
                var c = (char)_buffer[_from++];
                if (c == '\n') return line.ToString().TrimEnd('\r');
                line.Append(char.IsAscii(c) && !(char.IsControl(c) && c != '\r') ? c : '?');
            }
            throw new Refusal("The mail server does not speak SMTP.", 502);
        }

        public ValueTask DisposeAsync() => stream.DisposeAsync();
    }
}
