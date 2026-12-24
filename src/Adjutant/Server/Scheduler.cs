namespace Adjutant.Server;

/// <summary>
/// Decides where replicas go. Best fit rather than spread: filling servers before opening new ones is what
/// keeps the bill low. Replicas of one service still avoid sharing a node.
/// </summary>
public sealed class Scheduler(Store store, Metrics metrics)
{
    private const double Headroom = 0.85;

    /// <summary>Memory a replica is expected to use: what it was seen using, or half its limit until we know.</summary>
    public double Demand(Service s)
    {
        if (s.Kind == ServiceKind.Static) return 0;
        var seen = metrics.PeakMemory(s.Id);
        var perReplica = seen > 0 ? Math.Min(s.MemoryMb, seen / Math.Max(1, s.Replicas) * 1.25) : s.MemoryMb * 0.5;
        return s.Stopped ? 0 : s.SleepAfterSeconds > 0 ? perReplica * 0.35 : perReplica;
    }

    public double Committed(string node, string? except = null) => store.Services.All.Where(s => s.Id != except).Sum(s => s.Placement.Count(p => p == node) * Demand(s));

    public static double Capacity(FleetNode n) => Math.Max(256, n.Facts.MemoryMb - 350) * Headroom; // OS, Docker and Adjutant itself

    public static bool Usable(FleetNode n) => n.Status == NodeStatus.Online && !n.Cordoned;

    public sealed record Decision(IReadOnlyList<string> Nodes, bool Overcommitted);

    public Decision Place(Service s, IReadOnlySet<string>? exclude = null)
    {
        var nodes = store.Nodes.All.Where(n => Usable(n) && exclude?.Contains(n.Id) != true).ToList();
        if (s.Node is { } pin)
        {
            var target = store.Nodes.All.FirstOrDefault(n => n.Id == pin || n.Name == pin) ?? throw new Refusal($"Node '{pin}' does not exist.", 404);
            return new([.. Enumerable.Repeat(target.Id, s.Replicas)], false);
        }
        // Data does not follow a container, so a placed stateful service stays put.
        var stateful = s.Volumes.Count > 0 || s.Kind is ServiceKind.Database or ServiceKind.Compose;
        if (stateful && s.Placement.Count > 0 && exclude is null) return new([.. Enumerable.Repeat(s.Placement[0], s.Replicas)], false);
        if (nodes.Count == 0) throw new Refusal("No node is available. Add one, or uncordon an existing node.", 409);
        if (s.Kind == ServiceKind.Static) return new([.. nodes.Select(n => n.Id)], false); // files are cheap: put them everywhere

        var demand = Demand(s);
        var load = nodes.ToDictionary(n => n.Id, n => Committed(n.Id, s.Id));
        var picked = new List<string>();
        var over = false;
        for (var i = 0; i < s.Replicas; i++)
        {
            var best = nodes.Select(n =>
            {
                var free = Capacity(n) - load[n.Id] - demand;
                var fits = free >= 0 && (n.Facts.DiskGb == 0 || metrics.DiskFraction(n) < 0.9);
                var score = (fits ? 1000 : 0)
                    - (stateful && s.Replicas == 1 ? 0 : 400 * picked.Count(p => p == n.Id))                                  // spread replicas
                    + (s.Placement.Contains(n.Id) ? 120 : 0)                                                                   // do not move without a reason
                    + (store.Services.All.Any(o => o.Id != s.Id && o.Project == s.Project && o.Placement.Contains(n.Id)) ? 60 : 0) // near its neighbours
                    + (fits ? 100 * (load[n.Id] / Capacity(n)) : 100 * free / Capacity(n));                                    // best fit; if nothing fits, least bad
                return (Node: n, fits, score);
            }).OrderByDescending(x => x.score).ThenBy(x => x.Node.Id, StringComparer.Ordinal).First();
            picked.Add(best.Node.Id);
            load[best.Node.Id] += demand;
            over |= !best.fits;
        }
        return new(picked, over);
    }
}
