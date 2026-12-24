using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Adjutant.Server;

namespace Adjutant;

/// <summary>
/// One WebSocket per open window carries everything that moves: state changes, samples, logs, terminals. Changes are
/// collected for 100 ms and sent once; with nobody watching, none of this runs.
/// </summary>
public sealed class Live
{
    private sealed class Client(Call call)
    {
        public readonly Call Call = call;
        public readonly Channel<string> Out = Channel.CreateBounded<string>(new BoundedChannelOptions(2000) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
        public readonly ConcurrentDictionary<string, string> Streams = new(); // client's name → hub stream
        public volatile string? Release; // deployment whose build log is on screen
        public bool Sees(string? project) => Call.Token?.Project is not { } p || p == project;
        /// <summary>A window that cannot keep up is dropped; it reconnects and gets a fresh snapshot.</summary>
        public bool Send(string s) { if (Out.Writer.TryWrite(s)) return true; Out.Writer.TryComplete(); return false; }
    }

    private readonly Control _c;
    private readonly ConcurrentDictionary<string, Client> _clients = new();
    private readonly ConcurrentDictionary<(string Kind, string Id), byte> _dirty = new();
    private readonly ConcurrentDictionary<string, float[]> _samples = new();
    private readonly Timer _flush;
    private int _armed;

    public int Watchers => _clients.Count;
    public event Action? WatchersChanged;

    public Live(Control c)
    {
        _c = c;
        _flush = new Timer(_ => Flush());
        c.Store.Projects.Changed += (id, _) => Mark("project", id);
        c.Store.Services.Changed += (id, _) => Mark("service", id);
        c.Store.Nodes.Changed += (id, _) => Mark("node", id);
        c.Store.Deployments.Changed += (id, _) => Mark("release", id);
        c.Store.Incidents.Changed += (id, _) => Mark("incident", id);
        c.Store.Approvals.Changed += (id, _) => Mark("approval", id);
        c.Store.Backups.Changed += (id, _) => Mark("backup", id);
        c.Hub.OnObserved += (_, o) => { foreach (var w in o.Workloads) Mark("service", w.ServiceId); };
        c.Metrics.Sampled += (key, v) =>
        {
            if (_clients.IsEmpty) return;
            _samples[key] = v;
            // What is reserved on a node changes with its services, not with the node itself.
            if (_committed.TryGetValue(key, out var shown) && c.Scheduler.Committed(key) is var now && Math.Abs(now - shown) > Math.Max(1, shown * 0.03)) _dirty[("node", key)] = 1;
            Arm();
        };
        c.Deployer.LogAppended += (id, text) => { foreach (var cl in _clients.Values) if (cl.Release == id) cl.Send(Message("log", o => { o["id"] = id; o["text"] = text; })); };
    }

    private readonly ConcurrentDictionary<string, double> _committed = new();
    private JsonNode Node(FleetNode n) { _committed[n.Id] = _c.Scheduler.Committed(n.Id); return _c.NodeView(n); }

    private static string Message(string type, Action<JsonObject> fill) { var o = new JsonObject { ["t"] = type }; fill(o); return o.ToJsonString(J.Wire.Options); }

    private void Mark(string kind, string id) { if (_clients.IsEmpty) return; _dirty[(kind, id)] = 1; Arm(); }
    private void Arm() { if (Interlocked.Exchange(ref _armed, 1) == 0) _flush.Change(100, Timeout.Infinite); }

    public void Activity(Activity a)
    {
        if (_clients.IsEmpty) return;
        var m = Message("activity", o => o["item"] = J.Node(a, J.Wire.Activity));
        foreach (var c in _clients.Values) if (c.Call.Token?.Project is null) c.Send(m);
    }

    private JsonNode? View(string kind, string id) => kind switch
    {
        "project" => J.Node(_c.Store.Projects.Find(id), J.Wire.Project!),
        "service" => _c.Store.Services.Find(id) is { } s ? _c.ServiceView(s) : null,
        "node" => _c.Store.Nodes.Find(id) is { } n ? Node(n) : null,
        "release" => J.Node(_c.Store.Deployments.Find(id), J.Wire.Deployment!),
        "incident" => J.Node(_c.Store.Incidents.Find(id), J.Wire.Incident!),
        "approval" => J.Node(_c.Store.Approvals.Find(id), J.Wire.Approval!),
        "backup" => J.Node(_c.Store.Backups.Find(id), J.Wire.BackupRun!),
        _ => null,
    };

    /// <summary>People see every request, a token only its own.</summary>
    private static bool MaySee(Call call, Approval? a) => call.Actor.Kind == ActorKind.Human || a is not null && a.By.TokenId == call.Token?.Id;

    private string? ProjectOf(string kind, string id) => kind switch
    {
        "service" => _c.Store.Services.Find(id)?.Project,
        "release" => _c.Store.Deployments.Find(id) is { } d ? _c.Store.Services.Find(d.ServiceId)?.Project : null,
        "backup" => _c.Store.Backups.Find(id) is { } b ? _c.Store.Services.Find(b.ServiceId)?.Project : null,
        _ => null,
    };

    private void Flush()
    {
        Interlocked.Exchange(ref _armed, 0);
        try
        {
            foreach (var key in _dirty.Keys)
            {
                if (!_dirty.TryRemove(key, out _)) continue;
                var (kind, id) = key;
                var view = View(kind, id);
                var m = Message("put", o => { o["kind"] = kind; o["id"] = id; o["item"] = view; });
                var project = ProjectOf(kind, id);
                foreach (var c in _clients.Values) if (c.Sees(project) && (kind != "approval" || MaySee(c.Call, _c.Store.Approvals.Find(id)))) c.Send(m);
            }
            if (_samples.IsEmpty) return;
            var values = new JsonObject();
            foreach (var key in _samples.Keys) if (_samples.TryRemove(key, out var v)) values[key] = Control.Numbers(v);
            var sample = Message("sample", o => { o["at"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(); o["values"] = values; });
            foreach (var c in _clients.Values) if (c.Call.Token?.Project is null) c.Send(sample);
        }
        catch (Exception e) { Log.Error("live", "flush", e); }
    }

    private string Snapshot(Call call)
    {
        var s = _c.Store;
        var all = call.Token?.Project is null;
        var visible = call.Visible.ToList();
        var ids = visible.Select(x => x.Id).ToHashSet();
        return Message("hello", o =>
        {
            o["version"] = App.Version;
            o["you"] = call.Actor.Name;
            o["services"] = new JsonArray([.. visible.Select(x => (JsonNode?)_c.ServiceView(x))]);
            o["projects"] = J.Array(s.Projects.All.Where(p => all || p.Name == call.Token!.Project), J.Wire.Project);
            o["nodes"] = new JsonArray([.. (all ? s.Nodes.All : []).Select(n => (JsonNode?)Node(n))]);
            // Only what the bridge shows; the service page asks for its own history.
            o["releases"] = J.Array(s.Deployments.All.Where(d => ids.Contains(d.ServiceId)).OrderByDescending(d => d.CreatedAt).Take(60), J.Wire.Deployment);
            o["incidents"] = J.Array(all ? s.Incidents.All.Where(i => i.ResolvedAt is null) : [], J.Wire.Incident);
            o["approvals"] = J.Array(s.Approvals.All.Where(a => a.Status == ApprovalStatus.Pending && MaySee(call, a)), J.Wire.Approval);
            o["activity"] = J.Array(all ? s.RecentActivity(40) : [], J.Wire.Activity);
        });
    }

    public async Task Serve(WebSocket ws, Call call)
    {
        var id = Ids.New("win");
        var client = new Client(call);
        client.Send(Snapshot(call));
        _clients[id] = client;
        if (_clients.Count == 1) WatchersChanged?.Invoke();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(call.Ct);
        try
        {
            var writer = Write(ws, client, stop.Token);
            var reader = Read(ws, client, stop.Token);
            await Task.WhenAny(writer, reader);
        }
        finally
        {
            await stop.CancelAsync();
            _clients.TryRemove(id, out _);
            foreach (var s in client.Streams.Values) _c.Hub.CloseStream(s);
            if (_clients.IsEmpty) WatchersChanged?.Invoke();
        }
    }

    private static async Task Write(WebSocket ws, Client client, CancellationToken ct)
    {
        try
        {
            while (await client.Out.Reader.WaitToReadAsync(ct))
                while (client.Out.Reader.TryRead(out var m)) await ws.SendAsync(Encoding.UTF8.GetBytes(m), WebSocketMessageType.Text, true, ct);
            await ws.CloseOutputAsync(WebSocketCloseStatus.PolicyViolation, "too slow", ct);
        }
        catch (Exception e) when (e is OperationCanceledException or WebSocketException) { }
    }

    private async Task Read(WebSocket ws, Client client, CancellationToken ct)
    {
        try
        {
            await foreach (var text in Messages(ws, 256 * 1024, ct))
            {
                using var doc = JsonDocument.Parse(text);
                Command(client, doc.RootElement);
            }
        }
        catch (Exception e) when (e is OperationCanceledException or WebSocketException or JsonException) { }
    }

    public static async IAsyncEnumerable<string> Messages(WebSocket ws, int max, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        var ms = new MemoryStream();
        while (ws.State == WebSocketState.Open)
        {
            ms.SetLength(0);
            ValueWebSocketReceiveResult r;
            do
            {
                r = await ws.ReceiveAsync(buffer.AsMemory(), ct);
                if (r.MessageType == WebSocketMessageType.Close) yield break;
                ms.Write(buffer, 0, r.Count);
                if (ms.Length > max) yield break;
            } while (!r.EndOfMessage);
            yield return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
        }
    }

    private void Command(Client client, JsonElement m)
    {
        string S(string k) => m.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
        int N(string k, int d) => m.TryGetProperty(k, out var v) && v.TryGetInt32(out var n) ? n : d;
        var name = S("stream");
        try
        {
            switch (S("op"))
            {
                case "release":
                    var dep = S("id");
                    client.Release = null;
                    if (dep.Length == 0) break;
                    client.Call.Service(_c.Store.Deployments.Get(dep).ServiceId);
                    client.Send(Message("log", o => { o["id"] = dep; o["text"] = _c.Deployer.ReadLog(dep); o["reset"] = true; }));
                    client.Release = dep;
                    break;
                case "logs":
                    var s = client.Call.Service(S("service"));
                    Open(client, name, s.Placement.Distinct(), stream => new OpenLogs(stream, s.Id, Math.Clamp(N("tail", 300), 0, 2000), true));
                    break;
                case "shell":
                    // Same rule as service.exec: people, or tokens trusted with everything.
                    if (client.Call.Token is { Scope: < Risk.Destructive }) throw new Refusal("This token may not open a terminal.", 403);
                    var t = client.Call.Service(S("service"));
                    _c.Say(client.Call.Actor, "terminal", $"{t.Project}/{t.Name}", $"Opened a terminal in {t.Project}/{t.Name}.");
                    Open(client, name, t.Placement.Take(1), stream => new OpenShell(stream, t.Id, S("container") is { Length: > 0 } g ? g : null, Math.Clamp(N("cols", 100), 20, 400), Math.Clamp(N("rows", 30), 5, 200)));
                    break;
                case "input": if (client.Streams.TryGetValue(name, out var i)) _c.Hub.ToStream(i, new StreamData(i, S("data"))); break;
                case "resize": if (client.Streams.TryGetValue(name, out var z)) _c.Hub.ToStream(z, new ShellResize(z, Math.Clamp(N("cols", 100), 20, 400), Math.Clamp(N("rows", 30), 5, 200))); break;
                case "close": foreach (var k in client.Streams.Keys.Where(k => k == name || k.StartsWith(name + "#", StringComparison.Ordinal)).ToList()) if (client.Streams.TryRemove(k, out var h)) _c.Hub.CloseStream(h); break;
                case "ping": client.Send("{\"t\":\"pong\"}"); break;
            }
        }
        catch (Refusal e) { client.Send(Message("end", o => { o["stream"] = name; o["error"] = e.Message; })); }
    }

    private void Open(Client client, string name, IEnumerable<string> nodes, Func<string, LinkMessage> request)
    {
        if (name.Length is 0 or > 60 || client.Streams.Count > 12) throw new Refusal("Too many open streams.");
        var list = nodes.ToList();
        if (list.Count == 0) throw new Refusal("Nothing is running yet.");
        foreach (var (node, i) in list.Select((n, i) => (n, i)))
        {
            var stream = Ids.New("str");
            var key = i == 0 ? name : $"{name}#{i}";
            if (client.Streams.TryRemove(key, out var old)) _c.Hub.CloseStream(old);
            client.Streams[key] = stream;
            _c.Hub.Open(node, stream, request(stream),
                d => client.Send(Message("data", o => { o["stream"] = name; o["data"] = d.Data; if (d.Binary) o["binary"] = true; })),
                e => { client.Streams.TryRemove(new(key, stream)); client.Send(Message("end", o => { o["stream"] = name; if (e is not null) o["error"] = e; })); });
        }
    }
}
