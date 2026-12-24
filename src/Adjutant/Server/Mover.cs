using System.Diagnostics;

namespace Adjutant.Server;

/// <summary>
/// Takes a service to another server together with what it has stored. The new server gets everything ready while the old
/// one works; then the service stands still for as long as its files travel. The old server keeps its copy untouched, so
/// whatever goes wrong before the service answers in its new place, it goes on where it was.
/// </summary>
public sealed class Mover(Control c)
{
    private static readonly TimeSpan Ready = TimeSpan.FromMinutes(25), Halt = TimeSpan.FromMinutes(2), Settle = TimeSpan.FromSeconds(3);
    private readonly SemaphoreSlim _turn = new(1, 1); // disks and the way through the control plane are shared

    /// <summary>Reasons that are known before anything starts.</summary>
    public void Check(Service s, FleetNode to)
    {
        var from = From(s);
        if (from.Id == to.Id) throw new Refusal($"{s.Name} is on {to.Name} already.", 409);
        if (s.Moving is { } m) throw new Refusal($"{s.Name} is moving to {c.Store.Nodes.Find(m.To)?.Name} right now.", 409);
        foreach (var n in new[] { from, to }) if (!c.Hub.IsConnected(n.Id)) throw new Refusal($"{n.Name} is offline. The data of {s.Name} can only travel while both servers are there.", 409);
        if (c.Store.Deployments.All.Any(d => d.ServiceId == s.Id && !Deployer.Terminal(d.Status))) throw new Refusal($"A release of {s.Name} is under way. Move it when that is done.", 409);
        if (c.IsRestoring(s.Id)) throw new Refusal($"{s.Name} is being restored. Move it when that is done.", 409);
        if (!Fits(s, from, to)) throw new Refusal($"{from.Name} has an {from.Facts.Arch} processor and {to.Name} {to.Facts.Arch}, and what {s.Name} stores or runs is made for one kind. Create it on {to.Name} and import its data there.", 409);
    }

    /// <summary>Database files and images that were built here belong to one kind of processor.</summary>
    private bool Fits(Service s, FleetNode from, FleetNode to) =>
        from.Facts.Arch == to.Facts.Arch || s.Kind == ServiceKind.App && c.Store.Deployments.Find(s.ActiveDeployment ?? "")?.Image?.StartsWith("adj/", StringComparison.Ordinal) != true;

    private FleetNode From(Service s) => s.ActiveDeployment is not null && c.Store.Nodes.Find(s.Placement.FirstOrDefault() ?? "") is { } n ? n : throw new Refusal($"{s.Name} is not running anywhere yet. Set its server with service.update node=….", 409);

    /// <summary>Where a service would go if it had to leave a server.</summary>
    public FleetNode Elsewhere(Service s, string leaving)
    {
        var from = c.Store.Nodes.Get(leaving);
        var no = c.Store.Nodes.All.Where(n => n.Id == leaving || !c.Hub.IsConnected(n.Id) || !Fits(s, from, n)).Select(n => n.Id).ToHashSet();
        return c.Store.Nodes.Get(c.Scheduler.Place(s with { Node = null, Placement = [] }, no).Nodes[0]);
    }

    /// <summary>Does the whole move and says how it went. Failures leave the service where it was.</summary>
    public async Task<string> Move(string id, FleetNode to, Actor by, CancellationToken ct)
    {
        await _turn.WaitAsync(ct);
        try
        {
            var s = c.Store.Services.Get(id);
            Check(s, to);
            var name = $"{s.Project}/{s.Name}";
            var from = From(s);
            var blob = $"backup-{s.Id}-move-{Ids.New("m")}";
            var before = c.Hub.StatusOf(id).Where(x => x.Node == from.Id).Select(x => x.Status.State).FirstOrDefault();
            c.Say(by, "move", name, $"Moving {name} from {from.Name} to {to.Name}. It works on while {to.Name} gets ready.");
            try
            {
                s = Edit(id, x => x with { Moving = new Move(to.Id, x.Stopped) });
                await c.EnsureImageBlob(s, [to.Id]);
                c.Planner.PushNow();
                var asked = Stopwatch.StartNew(); // news from an earlier attempt may still be on its way
                await Until(() => On(id, to.Id, s) switch { { State: RunState.Stopped } => true, { State: RunState.Failed } bad when asked.Elapsed > Settle => throw new Refusal($"{to.Name} could not get it ready: {bad.Error}", 409), _ => false }, Ready, $"{to.Name} did not get ready in time.", ct);

                using var turn = await c.CopyTurn(from.Id, ct); // a backup that is running is finished first, and one that waits finds the new place
                var still = Stopwatch.StartNew();
                Edit(id, x => x with { Stopped = true });
                c.Planner.PushNow();
                await Until(() => On(id, from.Id, s) is { State: RunState.Stopped }, Halt, $"It did not stop on {from.Name}.", ct);
                var volumes = s.Volumes.Select(v => v.Name).ToList();
                var copy = await c.Hub.Run(from.Id, new RunTask { TaskId = Ids.New("task"), Kind = "backup", ServiceId = id, Blob = blob, Volumes = volumes, TimeoutSeconds = 3600 }, ct);
                if (!copy.Ok && copy.Output != Node.NodeHost.NothingYet) throw new Refusal($"Its data could not be copied: {copy.Output}", 500);
                if (copy.Ok)
                {
                    var put = await c.Hub.Run(to.Id, new RunTask { TaskId = Ids.New("task"), Kind = "restore", ServiceId = id, Blob = blob, Volumes = volumes, TimeoutSeconds = 3600 }, ct);
                    if (!put.Ok) throw new Refusal($"Its data could not be put on {to.Name}: {put.Output}", 500);
                }

                s = Edit(id, x => x with { Placement = [to.Id], Leaving = [], Node = x.Node is null ? null : to.Id, Stopped = x.Moving?.WasStopped ?? x.Stopped, Moving = null });
                c.Planner.PushNow();
                if (!s.Stopped)
                    await Until(() => On(id, to.Id, s) switch { { State: RunState.Running or RunState.Asleep } up => up.Serving == s.ActiveDeployment, { State: RunState.Failed } bad when before != RunState.Failed => throw new Refusal($"It does not start on {to.Name}: {bad.Error}", 500), { State: var now } => now == before && now is RunState.Degraded or RunState.Failed, _ => false },
                        TimeSpan.FromSeconds(s.Health.GraceSeconds) + TimeSpan.FromMinutes(5), $"It did not answer on {to.Name}.", ct);
                c.Watch.Close("move", id);
                var how = $"Moved {name} from {from.Name} to {to.Name}.{(copy.Ok ? $" It stood still for {Text.Span(still.Elapsed)} while {Text.Bytes(copy.Bytes)} travelled. {from.Name} still has the old copy of its data." : "")}";
                c.Say(by, "moved", name, how);
                return how;
            }
            catch (Exception e) when (!ct.IsCancellationRequested && c.Store.Services.Find(id) is not null)
            {
                Edit(id, x => x with { Placement = [from.Id], Leaving = [], Node = x.Node is null ? null : from.Id, Stopped = x.Moving?.WasStopped ?? x.Stopped, Moving = null });
                c.Planner.PushNow();
                if (e is not Refusal) Log.Error("move", name, e);
                var why = $"{(e is Refusal ? e.Message.TrimEnd().TrimEnd('.') : "Something broke on the way; the log says more")}. It goes on where it was, on {from.Name}, with all its data.";
                c.Watch.Open("move", id, Severity.Warning, $"{name} could not move to {to.Name}", why, null);
                throw new Refusal(why, (e as Refusal)?.Status ?? 500);
            }
            finally { c.Blobs.Delete(blob); }
        }
        finally { _turn.Release(); c.Deployer.Pump(); }
    }

    /// <summary>Moves several, one after another, and keeps going when one of them has to stay.</summary>
    public async Task MoveAll(IReadOnlyList<string> ids, string leaving, Actor by, CancellationToken ct)
    {
        foreach (var id in ids)
        {
            if (c.Store.Services.Find(id) is not { } s || !s.Placement.Contains(leaving)) continue;
            try { await Move(id, Elsewhere(s, leaving), by, ct); }
            catch (Refusal e) { c.Watch.Open("move", id, Severity.Warning, $"{s.Project}/{s.Name} stays on {c.Store.Nodes.Find(leaving)?.Name}", e.Message, null); }
        }
    }

    /// <summary>A move that ended with the process it ran in: nothing was handed over yet, so the old place is the right one.</summary>
    public void Resume()
    {
        foreach (var s in c.Store.Services.All.Where(s => s.Moving is not null).ToList())
        {
            Edit(s.Id, x => x with { Stopped = x.Moving!.WasStopped, Moving = null });
            c.Blobs.DeleteAll($"backup-{s.Id}-move-");
            c.Watch.Open("move", s.Id, Severity.Warning, $"{s.Project}/{s.Name} did not move", "The control plane was restarted on the way. The service goes on where it was, with all its data. Move it again if you still want to.", null);
        }
    }

    private Service Edit(string id, Func<Service, Service> change) => c.Store.Services.Edit(id, change) ?? throw new Refusal("The service was deleted on the way.", 404);

    private WorkloadStatus? On(string id, string node, Service s) => c.Hub.StatusOf(id).Where(x => x.Node == node && x.Status.DeploymentId == s.ActiveDeployment).Select(x => x.Status).FirstOrDefault();

    private async Task Until(Func<bool> done, TimeSpan limit, string otherwise, CancellationToken ct)
    {
        var news = new SemaphoreSlim(0);
        void Heard(string node, Observed o) => news.Release();
        c.Hub.OnObserved += Heard;
        try
        {
            var end = DateTimeOffset.UtcNow + limit;
            while (!done()) { if (DateTimeOffset.UtcNow > end) throw new Refusal(otherwise, 504); await news.WaitAsync(TimeSpan.FromSeconds(5), ct); }
        }
        finally { c.Hub.OnObserved -= Heard; }
    }
}
