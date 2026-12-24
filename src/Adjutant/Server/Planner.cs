using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace Adjutant.Server;

/// <summary>Turns fleet state into one complete NodeSpec per node, and sends it only when it differs from the last one.</summary>
public sealed partial class Planner(Store store, Vault vault, Hub hub)
{
    private readonly Dictionary<string, string> _sent = [];
    private readonly Lock _gate = new();
    private long _revision = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    private readonly Dictionary<string, string> _acme = [];
    private Timer? _debounce;

    public const string LocalNode = "node_local";

    public void SetChallenge(string token, string? answer) { lock (_gate) if (answer is null) _acme.Remove(token); else _acme[token] = answer; PushNow(); }

    /// <summary>Several edits in a row become one push.</summary>
    public void Push() { lock (_gate) { _debounce ??= new Timer(_ => PushNow()); _debounce.Change(40, Timeout.Infinite); } }

    public void Forget(string node) { lock (_gate) _sent.Remove(node); }

    /// <summary>A service that cannot be described has the reason here, and null once it can be again.</summary>
    public event Action<Service, string?>? Unclear;
    private readonly ConcurrentDictionary<string, string> _unclear = new();

    public void PushNow()
    {
        List<(Service, string?)> news = [];
        lock (_gate)
        {
            var before = _unclear.ToDictionary();
            _unclear.Clear();
            foreach (var node in hub.ConnectedNodes)
            {
                try
                {
                    var spec = SpecFor(node);
                    var body = J.Write(spec, J.Wire.NodeSpec);
                    if (_sent.GetValueOrDefault(node) == body) continue;
                    foreach (var r in spec.Routes) if (r.ServiceId is { } id) _answering[id] = string.Join(' ', r.Nodes);
                    if (hub.Send(node, new Desired(spec with { Revision = Interlocked.Increment(ref _revision) }))) _sent[node] = body;
                }
                catch (Exception e) { Log.Error("planner", $"no spec for {node}", e); }
            }
            foreach (var id in before.Keys.Union(_unclear.Keys))
                if (before.GetValueOrDefault(id) != _unclear.GetValueOrDefault(id) && store.Services.Find(id) is { } s) news.Add((s, _unclear.GetValueOrDefault(id)));
        }
        foreach (var (s, why) in news) Unclear?.Invoke(s, why);
    }

    /// <summary>Finds out before a release starts whether nodes could be told about it at all.</summary>
    public void Check(Service s, Deployment dep, IReadOnlyList<string> nodes) { foreach (var n in nodes.Distinct()) Render(s, dep, n, 1, []); }

    public NodeSpec SpecFor(string nodeId)
    {
        var settings = store.Settings;
        var gates = new Dictionary<int, TcpGate>();
        var workloads = new List<Workload>();
        var keep = new List<string>();
        foreach (var s in store.Services.All.OrderBy(s => s.Id, StringComparer.Ordinal))
        {
            var stay = s.Leaving.FirstOrDefault(l => l.Node == nodeId);
            var replicas = stay?.Replicas ?? s.Placement.Count(n => n == nodeId);
            var coming = replicas == 0 && s.Moving?.To == nodeId;
            var gone = replicas == 0 && s.Moving is { HandedOver: true } m && m.From == nodeId; // it may have to come back
            if (coming || gone) replicas = 1;
            if (replicas == 0 || (stay?.Deployment ?? s.ActiveDeployment) is not { } release || store.Deployments.Find(release) is not { } dep) continue;
            try { var w = Render(s, dep, nodeId, replicas, gates); workloads.Add(coming ? w with { Stopped = true, Prepare = true } : gone ? w with { Stopped = true } : w); }
            catch (Exception e)
            {
                // One bad service must not hold up the news about all others, and leaving it out would remove it.
                keep.Add(s.Id);
                if (_unclear.TryAdd(s.Id, e.Message)) Log.Error("planner", $"{s.Project}/{s.Name} cannot be described, so nodes keep what they have", e);
            }
        }
        // Databases stay reachable for people on this node's tooling even when nobody references them yet.
        return new NodeSpec
        {
            NodeId = nodeId,
            Workloads = workloads, Keep = keep,
            Routes = Routes(settings),
            Peers = [.. store.Nodes.All.Where(n => n.Id != nodeId && n.Facts.LinkFingerprint.Length > 0 && n.Facts.LinkPort > 0).OrderBy(n => n.Id, StringComparer.Ordinal).Select(n => new Peer(n.Id, n.Ip, n.Facts.LinkPort, n.Facts.LinkFingerprint))],
            Gates = [.. gates.Values.OrderBy(g => g.ListenPort)],
            Certs = [.. store.Certificates.All.Where(c => c.PfxSealed.Length > 0).OrderBy(c => c.Id, StringComparer.Ordinal).Select(c => new CertBundle(c.Id, vault.Unseal(c.PfxSealed), c.NotAfter))],
            AcmeTokens = new SortedDictionary<string, string>(_acme),
            Registries = [.. settings.Registries.Select(r => r with { Password = vault.Unseal(r.Password) })],
        };
    }

    private List<Route> Routes(Settings settings)
    {
        var routes = new List<Route>();
        foreach (var s in store.Services.All.OrderBy(s => s.Id, StringComparer.Ordinal))
            foreach (var d in s.Domains)
                routes.Add(new Route { Host = d.Host, PathPrefix = d.PathPrefix, ServiceId = s.Id, Port = d.Port, ComposeService = d.ComposeService, RedirectTo = d.RedirectTo, BasicAuth = d.BasicAuth, RateLimit = d.RateLimit, Nodes = Answering(s) });
        foreach (var host in PanelHosts(settings)) routes.Add(new Route { Host = host, Panel = true, Nodes = [LocalNode] });
        return routes;
    }

    // ── Moving between nodes ────────────────────────────────────────────────

    private readonly ConcurrentDictionary<string, string> _answering = new();

    /// <summary>
    /// The nodes that can answer for a service right now. A copy that is still starting gets no traffic while another
    /// one serves; when nobody reports anything yet, everybody who should have it is as good a guess as any.
    /// </summary>
    public IReadOnlyList<string> Answering(Service s)
    {
        var serving = hub.StatusOf(s.Id).Where(x => x.Status.Serving is not null).Select(x => x.Node).ToHashSet();
        bool Reachable(string node) => store.Nodes.Find(node) is { Status: not NodeStatus.Offline };
        List<string> now = [.. s.Placement.Distinct().Where(n => serving.Contains(n) && Reachable(n)), .. s.Leaving.Where(l => !l.Retiring && serving.Contains(l.Node) && Reachable(l.Node)).Select(l => l.Node)];
        return now.Count > 0 ? now : [.. s.Placement.Distinct()];
    }

    /// <summary>The service with new places for its replicas. Copies that serve elsewhere stay until <see cref="Observed"/> lets them go.</summary>
    public Service Moved(Service s, IReadOnlyList<string> to)
    {
        if (!Fleet.Movable(s)) return s with { Placement = to, Leaving = [] };
        var serving = hub.StatusOf(s.Id).Where(x => x.Status.Serving is not null && hub.IsConnected(x.Node) && !to.Contains(x.Node)).ToDictionary(x => x.Node, x => x.Status.Serving!);
        return s with
        {
            Placement = to,
            Leaving = [.. s.Leaving.Where(l => !to.Contains(l.Node)), .. s.Placement.Distinct().Where(n => serving.ContainsKey(n) && s.Leaving.All(l => l.Node != n)).Select(n => new Stay(n, serving[n], s.Placement.Count(p => p == n)))],
        };
    }

    /// <summary>Follows what nodes report: traffic goes where a service answers, and copies left behind go once all new ones serve.</summary>
    public void Observed(string node, Observed o)
    {
        foreach (var id in o.Workloads.Select(w => w.ServiceId))
        {
            if (store.Services.Find(id) is not { } s) continue;
            if (_answering.TryGetValue(id, out var told) && told != string.Join(' ', Answering(s))) Push();
            if (s.Leaving.Count > 0) Release(s);
        }
    }

    private void Release(Service s)
    {
        if (s.Leaving.Any(l => l.Retiring)) { Later(s.Id); return; }
        var there = hub.StatusOf(s.Id).Where(x => x.Status.Serving == s.ActiveDeployment && x.Status.State is RunState.Running or RunState.Asleep).Select(x => x.Node).ToHashSet();
        if (!s.Stopped && !s.Placement.All(there.Contains)) return;
        // First every edge learns to go elsewhere, a moment later the old copies stop.
        store.Services.Edit(s.Id, x => x with { Leaving = [.. x.Leaving.Select(l => l with { Retiring = true })] });
        PushNow();
        Later(s.Id);
    }

    private readonly ConcurrentDictionary<string, bool> _releasing = new();

    private void Later(string id)
    {
        if (!_releasing.TryAdd(id, true)) return;
        _ = Task.Delay(2000).ContinueWith(_ =>
        {
            _releasing.TryRemove(id, out var _);
            store.Services.Edit(id, x => x with { Leaving = [.. x.Leaving.Where(l => !l.Retiring)] });
            PushNow();
        }, TaskScheduler.Default);
    }

    public IEnumerable<string> PanelHosts(Settings settings)
    {
        if (settings.PanelHost.Length > 0) yield return settings.PanelHost;
        if (store.Nodes.Find(LocalNode)?.Ip is { Length: > 0 } ip) { yield return $"adjutant.{ip.Replace('.', '-')}.sslip.io"; }
    }

    public string BaseDomain()
    {
        var b = store.Settings.BaseDomain;
        if (b.Length > 0) return b;
        var ip = store.Nodes.Find(LocalNode)?.Ip;
        return string.IsNullOrEmpty(ip) ? "localhost" : $"{ip.Replace('.', '-')}.sslip.io";
    }

    // ── Workloads ───────────────────────────────────────────────────────────

    private Workload Render(Service s, Deployment dep, string nodeId, int replicas, Dictionary<int, TcpGate> gates)
    {
        var engine = s.Engine is not null ? Engine.All.GetValueOrDefault(s.Engine) : null;
        var env = s.Env.Select(e => $"{e.Key}={Resolve(s, vault.Unseal(e.Value), nodeId, gates)}").ToList();
        env.Add($"ADJ_SERVICE={s.Name}");
        env.Add($"ADJ_PROJECT={s.Project}");
        if (dep.Commit is { } c) env.Add($"ADJ_COMMIT={c}");
        var command = s.Command is { Length: > 0 } cmd ? Text.SplitCommand(cmd) : engine is not null ? Text.SplitCommand(engine.Command(s.MemoryMb)) : [];
        return new Workload
        {
            ServiceId = s.Id, Name = s.Name, Project = s.Project, Kind = s.Kind, DeploymentId = dep.Id,
            Image = dep.Image ?? "", ImageBlob = dep.BuiltOn is not null && dep.BuiltOn != nodeId && dep.Image?.StartsWith("adj/", StringComparison.Ordinal) == true ? $"image-{dep.Id}" : null, Site = dep.Site,
            Compose = s.Kind == ServiceKind.Compose ? Unwrap(s, dep) : null,
            Port = s.Port ?? dep.DetectedPort, Command = command, Replicas = replicas, MemoryMb = s.MemoryMb, Cpu = s.Cpu, Env = env,
            Volumes = s.Volumes, Ports = s.Ports, Health = s.Health, HealthCommand = engine?.Health,
            SleepAfterSeconds = s.SleepAfterSeconds, Stopped = s.Stopped,
        };
    }

    private string Unwrap(Service s, Deployment dep) => ComposeRenderer.Render(s, dep.Id, vault);

    [GeneratedRegex(@"\$\{\{\s*(?:([a-z0-9-]+)/)?([a-z0-9-]+)\.([A-Za-z_][A-Za-z0-9_]*)\s*\}\}")]
    private static partial Regex Reference();

    /// <summary>The projects a value refers to; null stands for "my own".</summary>
    public static IEnumerable<string?> Mentions(string value) => Reference().Matches(value).Select(m => m.Groups[1].Success ? m.Groups[1].Value : null);


    /// <summary>
    /// ${{db.URL}}, ${{api.HOST}}, ${{shop/api.PORT}}, ${{db.POSTGRES_USER}}. Resolved per node: neighbours
    /// talk directly, anything remote or sleepy goes through a gate on this node. When a service moves, its
    /// dependants' environment changes and they roll on their own.
    /// </summary>
    public string Resolve(Service from, string value, string nodeId, Dictionary<int, TcpGate> gates, int depth = 0)
    {
        if (depth > 5 || !value.Contains("${{", StringComparison.Ordinal)) return value;
        return Reference().Replace(value, m =>
        {
            var project = m.Groups[1].Success ? m.Groups[1].Value : from.Project;
            var target = store.Services.All.FirstOrDefault(x => x.Project == project && x.Name == m.Groups[2].Value);
            if (target is null) return "";
            var key = m.Groups[3].Value;
            var port = target.Port ?? (target.ActiveDeployment is { } d ? store.Deployments.Find(d)?.DetectedPort : null) ?? 80;
            string host; var via = port;
            var near = target.Placement.Contains(nodeId) && target.Project == from.Project && target.SleepAfterSeconds == 0;
            if (near) host = target.Name;
            else
            {
                host = "host.adj.internal"; via = target.LinkPort;
                var answering = Answering(target);
                var where = answering.Contains(nodeId) ? nodeId : answering.FirstOrDefault();
                if (where is not null) gates[target.LinkPort] = new TcpGate(target.Id, where, target.LinkPort, port);
            }
            string Env(string k) => target.Env.FirstOrDefault(e => e.Key == k) is { } e ? Resolve(target, vault.Unseal(e.Value), nodeId, gates, depth + 1) : "";
            return key switch
            {
                "HOST" => host,
                "PORT" => via.ToString(),
                "URL" when target.Engine is { } en && Engine.All.TryGetValue(en, out var engine) => ConnectionUrl(target, engine, host, via),
                "URL" => $"http://{host}:{via}",
                "PUBLIC_URL" => target.Domains.FirstOrDefault() is { } dom ? $"https://{dom.Host}" : "",
                _ => Env(key),
            };
        });
    }

    public string ConnectionUrl(Service db, Engine engine, string host, int port)
    {
        string Value(string marker)
        {
            var key = engine.Env.FirstOrDefault(e => e.EndsWith("={" + marker + "}", StringComparison.Ordinal))?.Split('=')[0];
            return key is null ? "" : db.Env.FirstOrDefault(e => e.Key == key) is { } e ? vault.Unseal(e.Value) : "";
        }
        return engine.Url.Replace("{user}", Uri.EscapeDataString(Value("user"))).Replace("{password}", Uri.EscapeDataString(Value("password"))).Replace("{name}", Value("name")).Replace("{host}", host).Replace("{port}", port.ToString());
    }

    /// <summary>Services whose environment mentions this one.</summary>
    public IEnumerable<Service> Dependants(Service target) =>
        store.Services.All.Where(s => s.Id != target.Id && s.Env.Any(e => Reference().Matches(vault.Unseal(e.Value)).Any(m => m.Groups[2].Value == target.Name && (m.Groups[1].Success ? m.Groups[1].Value : s.Project) == target.Project)));
}
