using System.Collections.Frozen;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;

namespace Adjutant.Edge;

/// <summary>Pre-built TLS contexts by hostname, so a handshake never rebuilds a chain.</summary>
public sealed class CertStore
{
    private volatile FrozenDictionary<string, SslServerAuthenticationOptions> _byHost = FrozenDictionary<string, SslServerAuthenticationOptions>.Empty;
    private SslServerAuthenticationOptions? _fallback;
    private string _signature = "";

    public bool Has(string host) => _byHost.ContainsKey(host);

    public void SetFallback(X509Certificate2 cert) => _fallback = Options(cert, null);

    public void Load(IReadOnlyList<CertBundle> bundles)
    {
        var signature = string.Join('|', bundles.Select(b => $"{b.Host}:{b.NotAfter.ToUnixTimeSeconds()}"));
        if (signature == _signature) return;
        var map = new Dictionary<string, SslServerAuthenticationOptions>(StringComparer.OrdinalIgnoreCase);
        foreach (var b in bundles)
        {
            try
            {
                var all = X509CertificateLoader.LoadPkcs12Collection(Convert.FromBase64String(b.Pfx), null);
                var leaf = all.First(c => c.HasPrivateKey);
                map[b.Host] = Options(leaf, [.. all.Where(c => c != leaf)]);
            }
            catch (Exception e) { Log.Error("tls", $"certificate for {b.Host} is unusable", e); }
        }
        _byHost = map.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
        _signature = signature;
    }

    private static SslServerAuthenticationOptions Options(X509Certificate2 leaf, X509Certificate2Collection? chain) => new()
    {
        ServerCertificateContext = SslStreamCertificateContext.Create(leaf, chain, offline: true),
        ApplicationProtocols = [SslApplicationProtocol.Http2, SslApplicationProtocol.Http11],
        EnabledSslProtocols = System.Security.Authentication.SslProtocols.Tls12 | System.Security.Authentication.SslProtocols.Tls13,
    };

    public SslServerAuthenticationOptions Select(string? host) =>
        host is not null && _byHost.TryGetValue(host, out var o) ? o : _fallback ?? throw new InvalidOperationException("no certificate");
}
