using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Adjutant.Node;
using Adjutant.Server;

namespace Adjutant;

/// <summary>The control plane's end of a node link. Nodes dial in, so they need no open management port.</summary>
public sealed class NodeLink(Control c)
{
    private const int MaxMessage = 32 << 20;

    private sealed class Connection(WebSocket ws, CancellationTokenSource stop) : INodeConnection
    {
        private readonly Channel<LinkMessage> _out = Channel.CreateBounded<LinkMessage>(new BoundedChannelOptions(4096) { SingleReader = true });
        public void Send(LinkMessage m) { if (!_out.Writer.TryWrite(m)) Close(); }
        public void Close() => stop.Cancel();
        public async Task Pump(CancellationToken ct)
        {
            await foreach (var m in _out.Reader.ReadAllAsync(ct)) await ws.SendAsync(JsonSerializer.SerializeToUtf8Bytes(m, J.Wire.LinkMessage), WebSocketMessageType.Text, true, ct);
        }
    }

    /// <summary>Header: "Node {id}.{secret}".</summary>
    public FleetNode? Identify(HttpContext ctx)
    {
        var h = ctx.Request.Headers.Authorization.ToString();
        if (!h.StartsWith("Node ", StringComparison.Ordinal) || h.IndexOf('.') is var dot && dot < 0) return null;
        return c.Store.Nodes.Find(h[5..dot]) is { Local: false, SecretHash.Length: > 0 } n && Secrets.Same(n.SecretHash, Secrets.Sha256(h[(dot + 1)..])) ? n : null;
    }

    public async Task Serve(WebSocket ws, FleetNode node, IPAddress? remote, CancellationToken aborted)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(aborted);
        var link = new Connection(ws, stop);
        var attached = false;
        var pump = Task.CompletedTask;
        try
        {
            await foreach (var text in Live.Messages(ws, MaxMessage, stop.Token))
            {
                var m = JsonSerializer.Deserialize(text, J.Wire.LinkMessage);
                if (m is Hello hello)
                {
                    c.Hub.Attach(node.Id, link, hello.Facts.IpGiven ? hello.Facts : hello.Facts with { PublicIp = Address(hello.Facts.PublicIp, remote) });
                    attached = true;
                    pump = link.Pump(stop.Token);
                    c.DomainsChanged();
                    Log.Info("fleet", $"{node.Name} connected, version {hello.Facts.Version}");
                }
                else if (attached && m is not null) c.Hub.Receive(node.Id, m);
            }
        }
        catch (Exception e) when (e is OperationCanceledException or WebSocketException or JsonException) { Log.Debug("fleet", $"link to {node.Name}: {e.Message}"); }
        finally
        {
            await stop.CancelAsync();
            if (attached) { c.Hub.Detach(node.Id, link); Log.Warn("fleet", $"{node.Name} disconnected"); }
            try { await pump; } catch (Exception e) when (e is OperationCanceledException or WebSocketException) { }
        }
    }

    /// <summary>Behind provider NAT a node only knows its private address; the one it dialled from is better.</summary>
    internal static string Address(string claimed, IPAddress? remote)
    {
        if (remote is null) return claimed;
        if (remote.IsIPv4MappedToIPv6) remote = remote.MapToIPv4();
        if (claimed.Length == 0) return remote.ToString();
        return IPAddress.TryParse(claimed, out var own) && Private(own) && !Private(remote) && remote.AddressFamily == AddressFamily.InterNetwork ? remote.ToString() : claimed;
    }

    private static bool Private(IPAddress a)
    {
        var b = a.GetAddressBytes();
        return a.AddressFamily != AddressFamily.InterNetwork ? a.IsIPv6LinkLocal || a.IsIPv6UniqueLocal || IPAddress.IsLoopback(a)
            : b[0] is 10 or 127 || b[0] == 172 && b[1] is >= 16 and < 32 || b[0] == 192 && b[1] == 168 || b[0] == 100 && b[1] is >= 64 and < 128;
    }

    /// <summary>A node may read what it was told to run and write what it was asked to produce.</summary>
    public bool MayRead(FleetNode n, string blob)
    {
        if (blob.StartsWith("backup-", StringComparison.Ordinal)) return c.Store.Services.All.Any(s => (s.Placement.Contains(n.Id) || s.Moving?.To == n.Id) && blob.StartsWith($"backup-{s.Id}-", StringComparison.Ordinal));
        return blob.StartsWith("image-", StringComparison.Ordinal) || blob.StartsWith("site-", StringComparison.Ordinal) || blob.StartsWith("upload-", StringComparison.Ordinal);
    }

    public bool MayWrite(FleetNode n, string blob) => blob.StartsWith("image-", StringComparison.Ordinal) || blob.StartsWith("site-", StringComparison.Ordinal) || blob.StartsWith("backup-", StringComparison.Ordinal) && MayRead(n, blob);
}

// ── The node's end ──────────────────────────────────────────────────────────

/// <summary>What joining left on disk: where the control plane is, who we are, and which certificate to trust.</summary>
public sealed record Membership(string Url, string NodeId, string Secret, string? Pin)
{
    public static string FileIn(string dataDir) => Path.Combine(dataDir, "membership.json");

    public static Membership? Load(string dataDir)
    {
        var f = FileIn(dataDir);
        if (!File.Exists(f)) return null;
        var d = JsonSerializer.Deserialize(File.ReadAllText(f), J.Wire.DictionaryStringString)!;
        return new Membership(d["url"], d["node"], d["secret"], d.GetValueOrDefault("pin"));
    }

    public void Save(string dataDir)
    {
        var d = new Dictionary<string, string> { ["url"] = Url, ["node"] = NodeId, ["secret"] = Secret };
        if (Pin is not null) d["pin"] = Pin;
        Files.WritePrivate(FileIn(dataDir), JsonSerializer.Serialize(d, J.Wire.DictionaryStringString));
    }

    public string Header => $"Node {NodeId}.{Secret}";
}

public sealed class RemoteBlobs(Membership m) : IBlobs
{
    private readonly HttpClient _http = new(new SocketsHttpHandler { SslOptions = { RemoteCertificateValidationCallback = (_, cert, _, e) => Certs.Trusted(cert, e, m.Pin) }, UseProxy = false }) { Timeout = TimeSpan.FromMinutes(30) };

    private HttpRequestMessage Request(HttpMethod method, string id)
    {
        var r = new HttpRequestMessage(method, $"{m.Url}/agent/blob/{Uri.EscapeDataString(id)}");
        r.Headers.TryAddWithoutValidation("Authorization", m.Header);
        return r;
    }

    public async Task Fetch(string id, string toFile, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                using var res = await _http.SendAsync(Request(HttpMethod.Get, id), HttpCompletionOption.ResponseHeadersRead, ct);
                if (res.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden) throw new Refusal($"'{id}' is not available from the control plane.", 404);
                res.EnsureSuccessStatusCode();
                await using var f = File.Create(toFile);
                await res.Content.CopyToAsync(f, ct);
                return;
            }
            catch (Exception e) when (e is HttpRequestException or IOException && attempt < 4) { await Task.Delay(TimeSpan.FromSeconds(1 << attempt), ct); }
        }
    }

    public async Task Put(string id, string file, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                using var req = Request(HttpMethod.Put, id);
                req.Content = new StreamContent(File.OpenRead(file));
                using var res = await _http.SendAsync(req, ct);
                if (res.StatusCode == HttpStatusCode.Forbidden) throw new Refusal($"The control plane does not accept '{id}' from this node.", 403);
                if (res.StatusCode == HttpStatusCode.InsufficientStorage) throw new Refusal(JsonNode.Parse(await res.Content.ReadAsStringAsync(ct))?["error"]?.ToString() ?? "The control plane's disk is full.", 507);
                res.EnsureSuccessStatusCode();
                return;
            }
            catch (Exception e) when (e is HttpRequestException or IOException && attempt < 4) { await Task.Delay(TimeSpan.FromSeconds(1 << attempt), ct); }
        }
    }
}

public sealed class AgentLink(NodeHost node, Membership m)
{
    public async Task Run(CancellationToken ct)
    {
        var wait = 1.0;
        while (!ct.IsCancellationRequested)
        {
            var started = DateTimeOffset.UtcNow;
            try { await Once(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception e) { Log.Warn("link", $"{m.Url}: {(e.InnerException ?? e).Message}"); }
            node.Out = null;
            // Containers keep running and serving meanwhile; only news waits.
            if (DateTimeOffset.UtcNow - started > TimeSpan.FromMinutes(1)) wait = 1;
            try { await Task.Delay(TimeSpan.FromSeconds(wait * (0.7 + Random.Shared.NextDouble() * 0.6)), ct); } catch (OperationCanceledException) { return; }
            wait = Math.Min(20, wait * 1.7);
        }
    }

    private async Task Once(CancellationToken ct)
    {
        using var ws = new ClientWebSocket();
        ws.Options.Proxy = null;
        ws.Options.SetRequestHeader("Authorization", m.Header);
        ws.Options.RemoteCertificateValidationCallback = (_, cert, _, e) => Certs.Trusted(cert, e, m.Pin);
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        ws.Options.KeepAliveTimeout = TimeSpan.FromSeconds(20);
        await ws.ConnectAsync(new Uri(m.Url.Replace("http", "ws", StringComparison.Ordinal) + "/agent/link"), ct);
        var queue = Channel.CreateBounded<LinkMessage>(new BoundedChannelOptions(8192) { SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest });
        queue.Writer.TryWrite(new Hello(await node.Facts(ct)));
        node.Out = x => queue.Writer.TryWrite(x);
        queue.Writer.TryWrite(new Observed(node.Reconciler.Spec.Revision, node.Reconciler.Statuses));
        Log.Info("link", "connected to " + m.Url);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var pump = Task.Run(async () => { await foreach (var x in queue.Reader.ReadAllAsync(stop.Token)) await ws.SendAsync(JsonSerializer.SerializeToUtf8Bytes(x, J.Wire.LinkMessage), WebSocketMessageType.Text, true, stop.Token); }, stop.Token);
        var read = Task.Run(async () => { await foreach (var text in Live.Messages(ws, 32 << 20, stop.Token)) if (JsonSerializer.Deserialize(text, J.Wire.LinkMessage) is { } x) node.Receive(x); }, stop.Token);
        var first = await Task.WhenAny(pump, read);
        await stop.CancelAsync();
        await first;
    }
}
