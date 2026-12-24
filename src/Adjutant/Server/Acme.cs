using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Adjutant.Server;

/// <summary>
/// Orders certificates once for the whole fleet (RFC 8555, HTTP-01). Every edge learns the challenge answer
/// before validation starts, so it does not matter which node the CA happens to reach.
/// </summary>
public sealed class Acme(Store store, Vault vault, Planner planner, Watch watch) : IDisposable
{
    private readonly SemaphoreSlim _one = new(1, 1);
    private readonly HttpClient _http = Client();
    private readonly ConcurrentQueue<string> _nonces = new();
    private JsonElement _dir;
    private string _dirUrl = "", _account = "";
    private ECDsa? _key;

    private static HttpClient Client()
    {
        var c = new HttpClient(new HttpClientHandler
        {
            // A private ACME directory (step-ca, Pebble) can bring its own root. It is trusted here and nowhere else.
            ServerCertificateCustomValidationCallback = Environment.GetEnvironmentVariable("ADJ_ACME_CA") is { Length: > 0 } root ? (_, cert, chain, errors) => errors == SslPolicyErrors.None || errors == SslPolicyErrors.RemoteCertificateChainErrors && SignedBy(root, cert!, chain!) : null,
        }) { Timeout = TimeSpan.FromSeconds(30) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("adjutant/" + App.Version);
        return c;
    }

    private static bool SignedBy(string rootFile, X509Certificate2 cert, X509Chain sent)
    {
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.ImportFromPemFile(rootFile);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        foreach (var e in sent.ChainElements) chain.ChainPolicy.ExtraStore.Add(e.Certificate);
        return chain.Build(cert);
    }

    public static bool Eligible(string host) => host.Contains('.') && !host.StartsWith("*.", StringComparison.Ordinal) && !IPAddress.TryParse(host, out _) && !host.EndsWith(".localhost", StringComparison.Ordinal) && !host.EndsWith(".internal", StringComparison.Ordinal) && !host.EndsWith(".local", StringComparison.Ordinal);

    /// <summary>Issues what is missing and renews what expires within 30 days. Safe to call often.</summary>
    public async Task Sweep(CancellationToken ct)
    {
        var settings = store.Settings;
        if (!await _one.WaitAsync(0, ct)) return;
        try
        {
            var wanted = store.Services.All.SelectMany(s => s.Domains.Select(d => d.Host)).Concat(planner.PanelHosts(settings)).Select(h => h.ToLowerInvariant()).Where(Eligible).Distinct().ToList();
            foreach (var stale in store.Certificates.All.Where(c => !wanted.Contains(c.Id)).ToList()) store.Certificates.Remove(stale.Id);
            if (!settings.AcmeEnabled) return; // but names nobody uses are forgotten all the same
            foreach (var host in wanted)
            {
                var have = store.Certificates.Find(host);
                if (have is { PfxSealed.Length: > 0 } && have.NotAfter > DateTimeOffset.UtcNow.AddDays(30)) continue;
                if (have?.RetryAt > DateTimeOffset.UtcNow) continue;
                try
                {
                    string pfx; DateTimeOffset until;
                    try { (pfx, until) = await Issue(host, settings, ct); }
                    catch (Refusal) when (_account.Length == 0) { (pfx, until) = await Issue(host, settings, ct); } // the CA forgot us, so register again
                    store.Certificates.Put(new Certificate { Id = host, PfxSealed = vault.Seal(pfx), NotAfter = until });
                    planner.PushNow();
                    watch.Close("certificate", host);
                    Log.Info("acme", $"certificate for {host}, valid until {until:yyyy-MM-dd}");
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    // CAs rate-limit failures, so back off for an hour instead of hammering.
                    store.Certificates.Put((have ?? new Certificate { Id = host, PfxSealed = "" }) with { LastError = e.Message, RetryAt = DateTimeOffset.UtcNow.AddHours(1) });
                    watch.Open("certificate", host, have?.PfxSealed.Length > 0 && have.NotAfter < DateTimeOffset.UtcNow.AddDays(7) ? Severity.Critical : Severity.Warning, $"No HTTPS certificate for {host}", $"{e.Message} Check that its DNS record points at one of your servers and port 80 is open. Next try in an hour.", null);
                    Log.Warn("acme", $"{host}: {e.Message}");
                }
            }
        }
        finally { _one.Release(); }
    }

    private async Task<(string Pfx, DateTimeOffset Until)> Issue(string host, Settings settings, CancellationToken ct)
    {
        await Prepare(settings, ct);
        var (order, orderUrl) = await Post(Url("newOrder"), new JsonObject { ["identifiers"] = new JsonArray(new JsonObject { ["type"] = "dns", ["value"] = host }) }, ct);
        foreach (var a in order.GetProperty("authorizations").EnumerateArray())
        {
            var url = a.GetString()!;
            var (authz, _) = await Post(url, null, ct);
            if (authz.GetProperty("status").GetString() == "valid") continue;
            var http = authz.GetProperty("challenges").EnumerateArray().First(c => c.GetProperty("type").GetString() == "http-01");
            var token = http.GetProperty("token").GetString()!;
            planner.SetChallenge(token, $"{token}.{Thumbprint()}");
            try
            {
                await Task.Delay(1500, ct); // time for remote edges to take the new spec
                await Post(http.GetProperty("url").GetString()!, new JsonObject(), ct);
                for (var i = 0; ; i++)
                {
                    await Task.Delay(Math.Min(500 * (i + 1), 5000), ct);
                    (authz, _) = await Post(url, null, ct);
                    var status = authz.GetProperty("status").GetString();
                    if (status == "valid") break;
                    if (status == "invalid") throw new Refusal(authz.GetProperty("challenges").EnumerateArray().Where(c => c.TryGetProperty("error", out _)).Select(c => c.GetProperty("error").GetProperty("detail").GetString()).FirstOrDefault() ?? "The CA could not validate the domain.");
                    if (i > 25) throw new Refusal("The CA did not finish validating in time.");
                }
            }
            finally { planner.SetChallenge(token, null); }
        }

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var csr = new CertificateRequest($"CN={host}", key, HashAlgorithmName.SHA256);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName(host);
        csr.CertificateExtensions.Add(san.Build());
        (order, _) = await Post(order.GetProperty("finalize").GetString()!, new JsonObject { ["csr"] = B64(csr.CreateSigningRequest()) }, ct);
        for (var i = 0; order.GetProperty("status").GetString() != "valid"; i++)
        {
            if (order.GetProperty("status").GetString() == "invalid" || i > 25) throw new Refusal("The CA refused to issue the certificate.");
            await Task.Delay(Math.Min(500 * (i + 1), 5000), ct);
            (order, _) = await Post(orderUrl!, null, ct);
        }
        var pem = await PostRaw(order.GetProperty("certificate").GetString()!, null, ct);
        var chain = new X509Certificate2Collection();
        chain.ImportFromPem(await pem.Content.ReadAsStringAsync(ct));
        using var leaf = chain[0].CopyWithPrivateKey(key);
        var bundle = new X509Certificate2Collection { leaf };
        for (var i = 1; i < chain.Count; i++) bundle.Add(chain[i]);
        return (Convert.ToBase64String(bundle.Export(X509ContentType.Pkcs12)!), new DateTimeOffset(chain[0].NotAfter.ToUniversalTime()));
    }

    // ── Protocol ────────────────────────────────────────────────────────────

    private string Url(string name) => _dir.GetProperty(name).GetString()!;

    private async Task Prepare(Settings settings, CancellationToken ct)
    {
        if (_dirUrl == settings.AcmeDirectory && _account.Length > 0) return;
        using var doc = JsonDocument.Parse(await _http.GetStringAsync(settings.AcmeDirectory, ct));
        _dir = doc.RootElement.Clone();
        var slot = "acme:" + Secrets.Sha256(settings.AcmeDirectory)[..12];
        _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        if (store.GetValue(slot) is { } saved) _key.ImportPkcs8PrivateKey(Convert.FromBase64String(vault.Unseal(saved)), out _);
        else store.SetValue(slot, vault.Seal(Convert.ToBase64String(_key.ExportPkcs8PrivateKey())));
        _account = "";
        var body = new JsonObject { ["termsOfServiceAgreed"] = true };
        if (settings.AcmeEmail.Length > 0) body["contact"] = new JsonArray("mailto:" + settings.AcmeEmail);
        using var res = await PostRaw(Url("newAccount"), body, ct);
        _account = res.Headers.Location!.ToString();
        _dirUrl = settings.AcmeDirectory;
    }

    private static string B64(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private JsonObject Jwk() { var p = _key!.ExportParameters(false); return new JsonObject { ["crv"] = "P-256", ["kty"] = "EC", ["x"] = B64(p.Q.X!), ["y"] = B64(p.Q.Y!) }; }
    private string Thumbprint() => B64(SHA256.HashData(Encoding.UTF8.GetBytes(Jwk().ToJsonString())));

    private async Task<(JsonElement Body, string? Location)> Post(string url, JsonObject? payload, CancellationToken ct)
    {
        using var res = await PostRaw(url, payload, ct);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
        return (doc.RootElement.Clone(), res.Headers.Location?.ToString());
    }

    private async Task<HttpResponseMessage> PostRaw(string url, JsonObject? payload, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            if (!_nonces.TryDequeue(out var nonce))
            {
                using var head = await _http.SendAsync(new HttpRequestMessage(HttpMethod.Head, Url("newNonce")), ct);
                nonce = head.Headers.GetValues("Replay-Nonce").First();
            }
            var header = new JsonObject { ["alg"] = "ES256", ["nonce"] = nonce, ["url"] = url };
            if (_account.Length > 0) header["kid"] = _account; else header["jwk"] = Jwk();
            var h = B64(Encoding.UTF8.GetBytes(header.ToJsonString()));
            var p = payload is null ? "" : B64(Encoding.UTF8.GetBytes(payload.ToJsonString()));
            var body = new JsonObject { ["protected"] = h, ["payload"] = p, ["signature"] = B64(_key!.SignData(Encoding.ASCII.GetBytes($"{h}.{p}"), HashAlgorithmName.SHA256)) };
            var content = new StringContent(body.ToJsonString());
            content.Headers.ContentType = new MediaTypeHeaderValue("application/jose+json");
            var res = await _http.PostAsync(url, content, ct);
            if (res.Headers.TryGetValues("Replay-Nonce", out var fresh)) _nonces.Enqueue(fresh.First());
            if (res.IsSuccessStatusCode) return res;
            var text = await res.Content.ReadAsStringAsync(ct);
            res.Dispose();
            if (text.Contains("badNonce", StringComparison.Ordinal) && attempt < 4) continue;
            if (text.Contains("accountDoesNotExist", StringComparison.Ordinal)) _account = "";
            string detail;
            try { using var doc = JsonDocument.Parse(text); detail = doc.RootElement.GetProperty("detail").GetString() ?? text; } catch (Exception e) when (e is JsonException or KeyNotFoundException) { detail = text; }
            throw new Refusal("The CA answered: " + Text.Clip(detail, 300));
        }
    }

    public void Dispose() { _http.Dispose(); _key?.Dispose(); }
}
