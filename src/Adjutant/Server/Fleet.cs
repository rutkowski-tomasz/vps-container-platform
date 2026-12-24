namespace Adjutant.Server;

/// <summary>The size and shape of the fleet: joining, provisioning, draining, healing, autoscaling.</summary>
public sealed class Fleet(Store store, Vault vault, Hub hub, Planner planner, Scheduler scheduler, Metrics metrics, Watch watch, Func<string> panelUrl, string? pin)
{
    private readonly Dictionary<string, (string Name, DateTimeOffset Expires, string? NodeId)> _joins = [];
    private readonly Lock _gate = new(), _heal = new();
    private DateTimeOffset _underloadedSince = DateTimeOffset.MaxValue, _lastScale = DateTimeOffset.MinValue;

    public event Action<string, string>? Said; // verb, sentence

    private static readonly TimeSpan OfflineAfter = TimeSpan.FromSeconds(60), MoveAfter = TimeSpan.FromSeconds(90);

    /// <summary>A lost link is looked at when it matters rather than at the next full minute. The clock tick covers restarts.</summary>
    public void Lost(string node, CancellationToken ct) => _ = Task.Run(async () =>
    {
        foreach (var wait in new[] { OfflineAfter, MoveAfter })
        {
            if (store.Nodes.Find(node) is not { } n) return;
            var due = Heard(n) + wait - DateTimeOffset.UtcNow;
            if (due > TimeSpan.Zero) await Task.Delay(due + TimeSpan.FromMilliseconds(100), ct);
            if (hub.IsConnected(node)) return;
            Heal(DateTimeOffset.UtcNow);
        }
    }, ct);

    public ICloud Cloud(string name)
    {
        var token = store.Settings.Secrets.TryGetValue(name, out var t) ? vault.Unseal(t) : throw new Refusal($"No {name} token is stored. Add it under Settings, or run: adj call secret.set name={name} value=…", 409);
        return name switch
        {
            "hetzner" => new Hetzner(token, Environment.GetEnvironmentVariable("ADJ_HETZNER_URL") ?? "https://api.hetzner.cloud/v1"),
            _ => throw new Refusal($"Provider '{name}' is not supported. Any other server can join with the one-line command from node.join."),
        };
    }

    // ── Joining ─────────────────────────────────────────────────────────────

    public (string Token, string Command) Invite(string name, string? nodeId = null, TimeSpan? valid = null)
    {
        var token = Secrets.Token(20);
        lock (_gate)
        {
            foreach (var old in _joins.Where(j => j.Value.Expires < DateTimeOffset.UtcNow).Select(j => j.Key).ToList()) _joins.Remove(old);
            _joins[Secrets.Sha256(token)] = (name, DateTimeOffset.UtcNow + (valid ?? TimeSpan.FromHours(1)), nodeId);
        }
        // The panel's certificate is self-signed. -k skips the CA check, --pinnedpubkey still demands exactly this key.
        return (token, $"curl -fsS{(pin is null ? "" : $"k --pinnedpubkey {pin}")} {panelUrl()}/join/{token} | sudo sh");
    }

    public bool ValidInvite(string token) { lock (_gate) return _joins.TryGetValue(Secrets.Sha256(token), out var j) && j.Expires > DateTimeOffset.UtcNow; }

    public string? Pin => pin;

    /// <summary>Swaps a one-time invite for a permanent node secret.</summary>
    public (FleetNode Node, string Secret) Enroll(string token, string hostname)
    {
        (string Name, DateTimeOffset Expires, string? NodeId) join;
        lock (_gate) if (!_joins.Remove(Secrets.Sha256(token), out join) || join.Expires < DateTimeOffset.UtcNow) throw new Refusal("This invite was already used or has expired. Create a new one.", 401);
        var secret = Secrets.Token();
        var name = join.Name.Length > 0 ? join.Name : Unique(Ids.Slug(hostname));
        var node = join.NodeId is { } id && store.Nodes.Find(id) is not null
            ? store.Nodes.Edit(id, n => n with { SecretHash = Secrets.Sha256(secret) })!
            : store.Nodes.Put(new FleetNode { Id = Ids.New("node"), Name = name, Status = NodeStatus.Offline, SecretHash = Secrets.Sha256(secret), CreatedAt = DateTimeOffset.UtcNow });
        return (node, secret);
    }

    public string Unique(string name)
    {
        if (name.Length == 0) name = "node";
        var taken = store.Nodes.All.Select(n => n.Name).ToHashSet();
        if (!taken.Contains(name)) return name;
        for (var i = 2; ; i++) if (!taken.Contains($"{name}-{i}")) return $"{name}-{i}";
    }

    public async Task<FleetNode> Provision(string provider, string type, string region, string? name, CancellationToken ct)
    {
        var cloud = Cloud(provider);
        var offer = (await cloud.Offers(ct)).FirstOrDefault(o => o.Type == type) ?? throw new Refusal($"{provider} has no server type '{type}'. See node.offers.");
        if (!offer.Regions.Contains(region)) throw new Refusal($"{type} is not sold in {region}. Available in: {string.Join(", ", offer.Regions)}.");
        var budget = store.Settings.MonthlyBudget;
        var after = store.Nodes.All.Sum(n => n.MonthlyCost) + offer.Monthly;
        if (budget > 0 && after > budget) throw new Refusal($"This would bring the fleet to {Text.Money(after, "EUR")} a month, above your budget of {Text.Money(budget, "EUR")}. Raise monthlyBudget first.", 409);
        var node = store.Nodes.Put(new FleetNode
        {
            Id = Ids.New("node"), Name = Unique(name is { Length: > 0 } ? Ids.Slug(name) : $"{type}-{region}"), Status = NodeStatus.Provisioning, Provider = provider, ServerType = type, Region = region, MonthlyCost = offer.Monthly, CreatedAt = DateTimeOffset.UtcNow,
            Facts = new NodeFacts { Cpus = offer.Cpus, MemoryMb = (long)(offer.MemoryGb * 1024), DiskGb = offer.DiskGb, Arch = offer.Arch },
        });
        try
        {
            var (_, command) = Invite(node.Name, node.Id, TimeSpan.FromMinutes(30));
            var server = await cloud.Create(node.Name, type, region, $"#cloud-config\npackage_update: true\npackages: [curl, git, ca-certificates]\nruncmd:\n  - {System.Text.Json.JsonSerializer.Serialize(command.Replace("sudo ", ""), J.Wire.String)}\n", ct);
            Said?.Invoke("provisioned", $"Ordered {node.Name}, a {type} in {region} for {Text.Money(offer.Monthly, "EUR")} a month. It joins in about two minutes.");
            return store.Nodes.Edit(node.Id, n => n with { ProviderId = server.Id, Ip = server.Ip })!;
        }
        catch { store.Nodes.Remove(node.Id); throw; }
    }

    // ── Moving work ─────────────────────────────────────────────────────────

    /// <summary>Places a service's replicas somewhere other than the given nodes. The edge follows automatically.</summary>
    public bool MoveOff(Service s, IReadOnlySet<string> avoid)
    {
        if (s.Placement.Count == 0) return true;
        var to = scheduler.Place(s with { Node = null }, avoid);
        store.Services.Edit(s.Id, x => planner.Moved(x, to.Nodes) with { Node = x.Node is not null && avoid.Contains(x.Node) ? null : x.Node });
        return !to.Overcommitted;
    }

    public static bool Movable(Service s) => s.Volumes.Count == 0 && s.Kind is ServiceKind.App or ServiceKind.Static;

    public (int Moved, List<Service> Stuck) Drain(string nodeId)
    {
        var node = store.Nodes.Get(nodeId);
        if (!store.Nodes.All.Any(n => n.Id != nodeId && Scheduler.Usable(n))) throw new Refusal("There is no other node to move services to. Add one first.", 409);
        store.Nodes.Edit(nodeId, n => n with { Cordoned = true, Status = n.Status == NodeStatus.Online ? NodeStatus.Draining : n.Status });
        var here = store.Services.All.Where(s => s.Placement.Contains(nodeId)).ToList();
        var stuck = here.Where(s => !Movable(s)).ToList();
        foreach (var s in here.Where(Movable)) MoveOff(s, new HashSet<string> { nodeId });
        planner.Push();
        Said?.Invoke("drained", $"Moved {Text.Plural(here.Count - stuck.Count, "service")} off {node.Name}{(stuck.Count > 0 ? $"; {string.Join(", ", stuck.Select(s => s.Name))} keep data there and stay" : "")}.");
        return (here.Count - stuck.Count, stuck);
    }

    /// <returns>A warning when the server itself could not be deleted.</returns>
    public async Task<string?> Remove(string nodeId, bool force, CancellationToken ct)
    {
        string? warning = null;
        var node = store.Nodes.Get(nodeId);
        if (node.Local) throw new Refusal("This node runs the control plane, so it cannot be removed.", 409);
        // Not even by force: one of the two ends would be missing, and with it perhaps the only good copy.
        if (store.Services.All.FirstOrDefault(s => s.Moving is { } m && (m.To == nodeId || m.From == nodeId)) is { } way) throw new Refusal($"{way.Project}/{way.Name} is moving {(way.Moving!.To == nodeId ? "to" : "off")} {node.Name} with its data right now. Try again when it has arrived.", 409);
        var here = store.Services.All.Where(s => s.Placement.Contains(nodeId)).ToList();
        if (!force && store.Services.All.FirstOrDefault(s => s.Leaving.Any(l => l.Node == nodeId)) is { } going) throw new Refusal($"{going.Project}/{going.Name} is still moving off {node.Name}. Try again in a moment.", 409);
        if (here.Count > 0 && !force) throw new Refusal($"{node.Name} still runs {string.Join(", ", here.Select(s => $"{s.Project}/{s.Name}"))}. Drain it first, or pass force=true to lose what cannot move.", 409);
        // Forgetting where it was would let the next release start on the old copy, or on nothing, without anybody deciding it.
        if (here.FirstOrDefault(s => !Movable(s) && s.OldCopy is { } o && o.Node != nodeId && store.Nodes.Find(o.Node) is not null) is { } last)
            throw new Refusal($"The data of {last.Project}/{last.Name} is lost with {node.Name}, except for a copy from {last.OldCopy!.At:yyyy-MM-dd HH:mm} UTC on {store.Nodes.Find(last.OldCopy.Node)!.Name}. Go back to that one first: service.move service={last.Project}/{last.Name} node={store.Nodes.Find(last.OldCopy.Node)!.Name} oldCopy=true", 409);
        foreach (var s in here) if (Movable(s) && store.Nodes.All.Any(n => n.Id != nodeId && Scheduler.Usable(n))) MoveOff(s, new HashSet<string> { nodeId }); else store.Services.Edit(s.Id, x => x with { Placement = [], Leaving = [], ActiveDeployment = null });
        planner.PushNow();
        if (node.ProviderId is { } pid)
        {
            store.Nodes.Edit(nodeId, n => n with { Status = NodeStatus.Deleting });
            try { await Cloud(node.Provider).Delete(pid, ct); }
            catch (Refusal e) when (force || e.Message.Contains("answered 404", StringComparison.Ordinal))
            {
                if (!e.Message.Contains("answered 404", StringComparison.Ordinal)) warning = $"The server itself could not be deleted and is still billed: {e.Message} Delete {pid} in the {node.Provider} console.";
            }
            catch { store.Nodes.Edit(nodeId, n => n with { Status = node.Status }); throw; }
        }
        store.Nodes.Remove(nodeId);
        foreach (var s in store.Services.All.Where(s => s.Leaving.Any(l => l.Node == nodeId)).ToList()) store.Services.Edit(s.Id, x => x with { Leaving = [.. x.Leaving.Where(l => l.Node != nodeId)] });
        foreach (var s in store.Services.All.Where(s => s.OldCopy?.Node == nodeId).ToList()) store.Services.Edit(s.Id, x => x with { OldCopy = null });
        foreach (var kind in new[] { "offline", "disk", "memory", "cpu" }) watch.Close(kind, nodeId);
        metrics.Forget(nodeId);
        planner.PushNow();
        Said?.Invoke("removed", $"{node.Name} left the fleet{(node.MonthlyCost > 0 && warning is null ? $", saving {Text.Money(node.MonthlyCost, "EUR")} a month" : "")}.");
        return warning;
    }

    // ── Minute tick: failover and autoscaling ───────────────────────────────

    public async Task Tick(CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        Heal(now);
        foreach (var n in store.Nodes.All.Where(n => n.Status == NodeStatus.Provisioning && now - n.CreatedAt > TimeSpan.FromMinutes(15)).ToList())
            watch.Open("offline", n.Id, Severity.Warning, $"{n.Name} never joined", "The server was ordered 15 minutes ago but has not connected. Check the provider console, or remove the node.", null);
        await Autoscale(now, ct);
    }

    private readonly DateTimeOffset _started = DateTimeOffset.UtcNow;

    /// <summary>Silence while the control plane itself was down does not count.</summary>
    private DateTimeOffset Heard(FleetNode n) => (n.LastSeen ?? n.CreatedAt) is var seen && seen > _started ? seen : _started;

    private void Heal(DateTimeOffset now)
    {
        lock (_heal)
        foreach (var n in store.Nodes.All.Where(n => n.Status is NodeStatus.Online or NodeStatus.Draining && !hub.IsConnected(n.Id) && now - Heard(n) > OfflineAfter).ToList())
        {
            store.Nodes.Edit(n.Id, x => x with { Status = NodeStatus.Offline });
            planner.Push(); // nobody should be sent there
            watch.Open("offline", n.Id, Severity.Critical, $"{n.Name} is offline", $"Last heard from {Text.Ago(n.LastSeen ?? n.CreatedAt)}. Its containers may still be running; the control plane cannot see them.", null);
        }
        // Bring stateless services up elsewhere. Data-bound ones wait for their node. When every other server falls silent
        // at once, the fault is more likely on this side of the network, and moving everything here would make it worse.
        var others = store.Nodes.All.Where(n => !n.Local && n.Status is not (NodeStatus.Provisioning or NodeStatus.Deleting)).ToList();
        var patience = others.Count > 1 && others.All(n => !hub.IsConnected(n.Id)) ? TimeSpan.FromMinutes(10) : MoveAfter;
        lock (_heal)
        foreach (var n in store.Nodes.All.Where(n => n.Status == NodeStatus.Offline && !hub.IsConnected(n.Id) && now - Heard(n) > patience).ToList())
        {
            var movable = store.Services.All.Where(s => s.Placement.Contains(n.Id) && Movable(s) && s.Node is null).ToList();
            if (movable.Count == 0 || !store.Nodes.All.Any(o => o.Id != n.Id && Scheduler.Usable(o))) continue;
            foreach (var s in movable) MoveOff(s, new HashSet<string> { n.Id });
            planner.Push();
            Said?.Invoke("healed", $"{n.Name} has been silent for {Text.Span(now - (n.LastSeen ?? now))}, so I moved {Text.Plural(movable.Count, "service")} to other nodes.");
        }
    }

    public async Task GrowFor(Service s)
    {
        var a = store.Settings.Autoscale;
        if (!a.Enabled || store.Nodes.Count >= a.MaxNodes || store.Nodes.All.Any(n => n.Status == NodeStatus.Provisioning)) return;
        try { await Provision(a.Provider, a.ServerType, a.Region, null, CancellationToken.None); Said?.Invoke("scaled", $"{s.Project}/{s.Name} did not fit, so I ordered another server."); }
        catch (Exception e) { watch.Open("autoscale", "fleet", Severity.Warning, "Could not add a server", e.Message, null); }
    }

    private async Task Autoscale(DateTimeOffset now, CancellationToken ct)
    {
        var a = store.Settings.Autoscale;
        if (!a.Enabled || now - _lastScale < TimeSpan.FromMinutes(10) || store.Nodes.All.Any(n => n.Status is NodeStatus.Provisioning or NodeStatus.Deleting)) return;
        var nodes = store.Nodes.All.Where(Scheduler.Usable).ToList();
        if (nodes.Count == 0) return;
        var pressure = nodes.All(n => scheduler.Committed(n.Id) > Scheduler.Capacity(n) || (metrics.Latest(n.Id) is { } v && n.Facts.MemoryMb > 0 && v[1] / n.Facts.MemoryMb > 0.9));
        if (pressure && store.Nodes.Count < a.MaxNodes)
        {
            _lastScale = now;
            try { await Provision(a.Provider, a.ServerType, a.Region, null, ct); watch.Close("autoscale", "fleet"); }
            catch (Exception e) { watch.Open("autoscale", "fleet", Severity.Warning, "Could not add a server", e.Message, null); }
            return;
        }
        // Shrinking waits for an hour of proof, and only ever removes servers we ordered.
        if (Spare(nodes) is { ProviderId: not null } spare && nodes.Count > a.MinNodes)
        {
            if (_underloadedSince == DateTimeOffset.MaxValue) _underloadedSince = now;
            if (now - _underloadedSince < TimeSpan.FromHours(1)) return;
            _lastScale = now; _underloadedSince = DateTimeOffset.MaxValue;
            Drain(spare.Id);
            _ = Task.Run(async () => { await Task.Delay(TimeSpan.FromMinutes(3), ct); try { await Remove(spare.Id, false, ct); } catch (Exception e) { Log.Error("fleet", "scale down", e); } }, ct);
        }
        else _underloadedSince = DateTimeOffset.MaxValue;
    }

    /// <summary>The priciest node whose whole load would fit on the others, if there is one.</summary>
    /// <param name="withData">Also consider nodes with data on them. Moving that takes a pause, so only a person decides it.</param>
    public FleetNode? Spare(IReadOnlyCollection<FleetNode>? among = null, bool withData = false)
    {
        var nodes = among ?? store.Nodes.All.Where(Scheduler.Usable).ToList();
        if (nodes.Count < 2) return null;
        foreach (var n in nodes.Where(n => !n.Local).OrderByDescending(n => n.MonthlyCost))
        {
            var here = store.Services.All.Where(s => s.Placement.Contains(n.Id)).ToList();
            if (store.Services.All.Any(s => s.Moving is { } m && (m.To == n.Id || m.From == n.Id))) continue;
            if (store.Incidents.All.Any(i => i is { Kind: "move", ResolvedAt: null } && store.Services.Find(i.Subject)?.OldCopy?.Node == n.Id)) continue; // somebody may want to go back to it
            if (here.Any(s => !Movable(s)) && !(withData && nodes.Any(o => o.Id != n.Id && o.Facts.Arch == n.Facts.Arch))) continue;
            var free = nodes.Where(o => o.Id != n.Id).Sum(o => Math.Max(0, Scheduler.Capacity(o) - scheduler.Committed(o.Id)));
            if (free > scheduler.Committed(n.Id) * 1.3) return n;
        }
        return null;
    }
}
