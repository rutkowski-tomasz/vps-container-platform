using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Adjutant.Node;

namespace Adjutant.Edge;

/// <summary>
/// Node-to-node traffic without a VPN. Each node has one self-signed certificate; the control plane tells
/// every node its peers' fingerprints, and both sides of a connection check them. A connection starts with
/// one line naming the target service, then carries raw bytes, so HTTP and databases share the same path.
/// </summary>
public sealed class Gate(Runtimes runtimes, Func<string, Task<bool>> wake, X509Certificate2 identity) : IDisposable
{
    private volatile Dictionary<string, Peer> _peers = [];
    private volatile HashSet<string> _pins = [];
    private readonly ConcurrentDictionary<string, HttpMessageInvoker> _invokers = new();
    private readonly Dictionary<int, (TcpGate Gate, TcpListener Listener)> _open = [];
    private string _self = "";

    public string Fingerprint { get; } = Certs.Fingerprint(identity);
    public bool Knows(string node) => _peers.ContainsKey(node);

    // A server that does not answer costs one request the wait, not every request.
    private readonly ConcurrentDictionary<string, long> _down = new();
    public bool Suspect(string node) => _down.TryGetValue(node, out var until) && Stopwatch.GetTimestamp() < until;

    // HttpClient pools by host name, so every distinct target gets a small synthetic one.
    private readonly ConcurrentDictionary<(string Service, string? Group, int Port), string> _names = new();
    private readonly ConcurrentDictionary<string, (string Service, string? Group, int Port)> _targets = new();
    public string Prefix(string service, string? group, int? port) => "http://" + _names.GetOrAdd((service, group, port ?? 0), t => { var name = $"t{_targets.Count}-{Guid.NewGuid().ToString("n")[..6]}.gate"; _targets[name] = t; return name; });

    /// <summary>Who the other servers are. Known before the first request is served, so that a restart does not turn it away.</summary>
    public void Meet(NodeSpec spec)
    {
        _self = spec.NodeId;
        var before = _peers;
        _peers = spec.Peers.ToDictionary(p => p.NodeId);
        _pins = [.. spec.Peers.Select(p => p.Fingerprint)];
        foreach (var gone in before.Where(b => !_peers.TryGetValue(b.Key, out var now) || now != b.Value)) if (_invokers.TryRemove(gone.Key, out var i)) i.Dispose();
    }

    public void Load(NodeSpec spec, string gateway)
    {
        if (gateway.Length > 0) lock (_open) Reopen(spec.Gates, IPAddress.Parse(gateway));
    }

    // ── Outgoing ────────────────────────────────────────────────────────────

    public HttpMessageInvoker Invoker(string node) => _invokers.GetOrAdd(node, n => new HttpMessageInvoker(new SocketsHttpHandler
    {
        UseProxy = false, UseCookies = false, AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.None, ActivityHeadersPropagator = null,
        PooledConnectionIdleTimeout = TimeSpan.FromSeconds(15), // idle tunnels must not keep a service awake
        ConnectCallback = async (c, ct) =>
        {
            var t = _targets[c.DnsEndPoint.Host];
            return await Dial(n, t.Service, t.Group, t.Port, ct);
        },
    }));

    public async Task<Stream> Dial(string node, string service, string? group, int port, CancellationToken ct)
    {
        if (!_peers.TryGetValue(node, out var peer)) throw new HttpRequestException(HttpRequestError.ConnectionError, $"unknown peer {node}");
        var tcp = new TcpClient { NoDelay = true };
        if (_down.ContainsKey(node)) _down[node] = Stopwatch.GetTimestamp() + 5 * Stopwatch.Frequency; // this call is the probe
        try
        {
            GiveUpSoon(tcp.Client);
            await tcp.ConnectAsync(peer.Address, peer.Port, ct).AsTask().WaitAsync(TimeSpan.FromSeconds(2), ct);
            _down.TryRemove(node, out _);
            var ssl = new SslStream(tcp.GetStream(), false, (_, cert, _, _) => cert is not null && Secrets.Same(Certs.Fingerprint(cert), peer.Fingerprint));
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "node", ClientCertificates = [identity] }, ct);
            await ssl.WriteAsync(Encoding.ASCII.GetBytes($"{service} {group ?? "-"} {port}\n"), ct);
            await ssl.FlushAsync(ct);
            var ok = new byte[1];
            if (await ssl.ReadAsync(ok, ct) != 1 || ok[0] != (byte)'+') throw new IOException("the service is not available on that node");
            return ssl;
        }
        catch (Exception e) when (e is SocketException or IOException or TimeoutException or System.Security.Authentication.AuthenticationException)
        {
            if (!tcp.Connected) _down[node] = Stopwatch.GetTimestamp() + 5 * Stopwatch.Frequency;
            tcp.Dispose();
            throw new HttpRequestException(HttpRequestError.ConnectionError, $"peer {node}: {e.Message}", e);
        }
    }

    /// <summary>Notices within seconds that the other server vanished, instead of after the kernel's fifteen minutes.</summary>
    private static void GiveUpSoon(Socket s)
    {
        s.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
        s.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 10);
        s.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 3);
        s.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 3);
        const int ipprotoTcp = 6, tcpUserTimeout = 18;
        if (OperatingSystem.IsLinux()) s.SetRawSocketOption(ipprotoTcp, tcpUserTimeout, BitConverter.GetBytes(5000));
    }

    // ── Incoming ────────────────────────────────────────────────────────────

    /// <param name="inherited">A listening socket systemd holds for us, so other nodes queue while this one restarts.</param>
    public async Task Listen(int port, SafeSocketHandle? inherited, CancellationToken ct)
    {
        Socket listener;
        if (inherited is not null) listener = new Socket(inherited);
        else
        {
            listener = new Socket(SocketType.Stream, ProtocolType.Tcp); // both families where there are two
            listener.Bind(new IPEndPoint(Socket.OSSupportsIPv6 ? IPAddress.IPv6Any : IPAddress.Any, port));
            listener.Listen(512);
        }
        using (listener)
            try { while (true) _ = Serve(await listener.AcceptAsync(ct), ct); }
            catch (OperationCanceledException) { }
    }

    private async Task Serve(Socket client, CancellationToken ct)
    {
        using var _ = client;
        client.NoDelay = true;
        GiveUpSoon(client);
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(10));
            await using var ssl = new SslStream(new NetworkStream(client), false, (_, cert, _, _) => cert is not null && _pins.Contains(Certs.Fingerprint(cert)));
            await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = identity, ClientCertificateRequired = true }, limit.Token);
            var line = await Line(ssl, limit.Token);
            var p = line.Split(' ');
            if (p.Length != 3 || !int.TryParse(p[2], out var port)) return;
            limit.CancelAfter(TimeSpan.FromSeconds(75)); // may have to wake the service first
            if (await Target(p[0], p[1] == "-" ? null : p[1], port, limit.Token) is not var (rt, ep, socket)) { await ssl.WriteAsync("-"u8.ToArray(), ct); return; }
            using (socket)
            {
                await ssl.WriteAsync("+"u8.ToArray(), ct);
                await Splice(rt, ep, ssl, new NetworkStream(socket), ct);
            }
        }
        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or System.Security.Authentication.AuthenticationException) { Log.Debug("gate", e.Message); }
    }

    private static async Task<string> Line(Stream s, CancellationToken ct)
    {
        var sb = new StringBuilder();
        var one = new byte[1];
        while (sb.Length < 256 && await s.ReadAsync(one, ct) == 1 && one[0] != '\n') sb.Append((char)one[0]);
        return sb.ToString();
    }

    private async Task<(ServiceRuntime, Backend, Socket)?> Target(string service, string? group, int port, CancellationToken ct)
    {
        var rt = runtimes.Find(service);
        if (rt is null) return null;
        rt.Touch();
        if (rt.Endpoints.Length == 0 && (rt.State != RunState.Asleep || !await rt.Wake(wake))) return null;
        Backend? last = null;
        for (var i = 0; i < 3; i++)
        {
            if (rt.Pick(group, last) is not { } ep) return null;
            last = ep;
            var s = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try { await s.ConnectAsync(ep.Address, port > 0 ? port : ep.Port, ct); return (rt, ep, s); }
            catch (SocketException) { s.Dispose(); Volatile.Write(ref ep.BadUntil, Stopwatch.GetTimestamp() + 5 * Stopwatch.Frequency); }
        }
        return null;
    }

    /// <summary>Copies both ways. Counts as activity only while bytes move, so an idle pooled connection lets the service sleep.</summary>
    private static async Task Splice(ServiceRuntime? rt, Backend? ep, Stream a, Stream b, CancellationToken ct)
    {
        // Bytes towards the service mean somebody waits for an answer; bytes back mean the answer has begun.
        var asked = 0;
        void Asked() { if (ep is not null && Interlocked.Exchange(ref asked, 1) == 0) Interlocked.Increment(ref ep.InFlight); }
        void Answered() { if (ep is null) return; Volatile.Write(ref ep.LastByte, Stopwatch.GetTimestamp()); if (Interlocked.Exchange(ref asked, 0) == 1) Interlocked.Decrement(ref ep.InFlight); }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        async Task Pump(Stream from, Stream to, Socket? half, Action moved)
        {
            var buf = System.Buffers.ArrayPool<byte>.Shared.Rent(32 * 1024);
            try
            {
                int n;
                while ((n = await from.ReadAsync(buf, stop.Token)) > 0) { rt?.Touch(); moved(); await to.WriteAsync(buf.AsMemory(0, n), stop.Token); await to.FlushAsync(stop.Token); }
                half?.Shutdown(SocketShutdown.Send);
            }
            finally { System.Buffers.ArrayPool<byte>.Shared.Return(buf); }
        }
        try
        {
            var up = Pump(a, b, (b as NetworkStream)?.Socket, Asked);
            var down = Pump(b, a, (a as NetworkStream)?.Socket, Answered);
            // When the service closes, we are done; when the client half-closes, let the answer finish.
            await Task.WhenAny(down, Task.WhenAll(up, down));
            if (a is SslStream s) await s.ShutdownAsync();
        }
        finally { stop.Cancel(); Answered(); }
    }

    // ── Local gates for containers ──────────────────────────────────────────

    private void Reopen(IReadOnlyList<TcpGate> wanted, IPAddress address)
    {
        var next = wanted.ToDictionary(g => g.ListenPort);
        foreach (var (port, cur) in _open.ToList()) if (!next.TryGetValue(port, out var g) || g != cur.Gate) { cur.Listener.Stop(); _open.Remove(port); }
        foreach (var (port, g) in next)
        {
            if (_open.ContainsKey(port)) continue;
            // Bound to the bridge address, so only containers on this host can reach it.
            var l = new TcpListener(address, port);
            try { l.Start(128); } catch (SocketException e) { Log.Warn("gate", $"port {port} for {g.ServiceId}: {e.Message}"); continue; }
            _open[port] = (g, l);
            _ = AcceptLocal(g, l);
        }
    }

    private async Task AcceptLocal(TcpGate g, TcpListener l)
    {
        while (true)
        {
            TcpClient c;
            try { c = await l.AcceptTcpClientAsync(); } catch (Exception e) when (e is SocketException or ObjectDisposedException or InvalidOperationException) { return; }
            _ = Task.Run(async () =>
            {
                using (c)
                {
                    c.NoDelay = true;
                    try
                    {
                        if (g.NodeId == _self)
                        {
                            if (await Target(g.ServiceId, null, g.TargetPort, CancellationToken.None) is var (rt, ep, s)) using (s) await Splice(rt, ep, c.GetStream(), new NetworkStream(s), CancellationToken.None);
                        }
                        else
                        {
                            await using var remote = await Dial(g.NodeId, g.ServiceId, null, g.TargetPort, CancellationToken.None);
                            await Splice(null, null, c.GetStream(), remote, CancellationToken.None);
                        }
                    }
                    catch (Exception e) when (e is IOException or SocketException or HttpRequestException or OperationCanceledException) { Log.Debug("gate", e.Message); }
                }
            });
        }
    }

    public void Dispose()
    {
        lock (_open) { foreach (var (_, l) in _open.Values) l.Stop(); _open.Clear(); }
        foreach (var i in _invokers.Values) i.Dispose();
    }
}
