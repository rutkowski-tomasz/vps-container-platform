using System.Diagnostics;

namespace Adjutant.Server;

/// <summary>
/// Takes a service to another server together with what it has stored. The new server gets everything ready while the old
/// one works; then the service stands still for as long as its files travel. The old server keeps its copy untouched, so
/// whatever goes wrong before anybody can have used the service in its new place, it goes on where it was.
/// </summary>
public sealed class Mover(Control c)
{
    private static readonly TimeSpan Ready = TimeSpan.FromMinutes(25), Halt = TimeSpan.FromMinutes(2), Settle = TimeSpan.FromSeconds(3), Patience = TimeSpan.FromSeconds(20);
    private readonly SemaphoreSlim _turn = new(1, 1); // disks and the way through the control plane are shared

    /// <summary>Reasons that are known before anything starts.</summary>
    public void Check(Service s, FleetNode to, bool old = false)
    {
        var from = From(s);
        if (from.Id == to.Id) throw new Refusal($"{s.Name} is on {to.Name} already.", 409);
        if (s.Moving is { } m) throw new Refusal($"{s.Name} is moving to {c.Store.Nodes.Find(m.To)?.Name} right now.", 409);
        if (old && s.OldCopy?.Node != to.Id) throw new Refusal(s.OldCopy is { } o ? $"The old copy of {s.Name} is on {c.Store.Nodes.Find(o.Node)?.Name}, not on {to.Name}." : $"No server has an old copy of {s.Name} to go back to.", 409);
        if (old && Keeps(s).Except(s.OldCopy!.Keeps).FirstOrDefault() is { } more) throw new Refusal($"{s.Name} keeps more now than when it left {to.Name}: {more} is not in the old copy.", 409);
        if (old && !c.Hub.IsConnected(to.Id)) throw new Refusal($"{to.Name} is offline.", 409);
        foreach (var n in new[] { from, to }) if (!old && !c.Hub.IsConnected(n.Id)) throw new Refusal($"{n.Name} is offline. The data of {s.Name} can only travel while both servers are there.", 409);
        if (Releasing(s.Id)) throw new Refusal($"A release of {s.Name} is under way. Move it when that is done.", 409);
        if (c.IsRestoring(s.Id)) throw new Refusal($"{s.Name} is being restored. Move it when that is done.", 409);
        if (!Fits(s, from, to)) throw new Refusal($"{from.Name} has an {from.Facts.Arch} processor and {to.Name} {to.Facts.Arch}, and what {s.Name} stores or runs is made for one kind. Create it on {to.Name} and import its data there.", 409);
    }

    /// <summary>Database files and images that were built here belong to one kind of processor.</summary>
    private bool Fits(Service s, FleetNode from, FleetNode to) =>
        from.Facts.Arch == to.Facts.Arch || s.Kind == ServiceKind.App && c.Store.Deployments.Find(s.ActiveDeployment ?? "")?.Image?.StartsWith("adj/", StringComparison.Ordinal) != true;

    private static IReadOnlyList<string> Keeps(Service s) => [.. s.Volumes.Select(v => v.Name), .. s.Source.Keeps ?? []];

    private FleetNode From(Service s) => s.ActiveDeployment is not null && c.Store.Nodes.Find(s.Placement.FirstOrDefault() ?? "") is { } n ? n : throw new Refusal($"{s.Name} is not running anywhere yet. Set its server with service.update node=….", 409);

    /// <summary>Where a service would go if it had to leave a server.</summary>
    public FleetNode Elsewhere(Service s, string leaving)
    {
        var from = c.Store.Nodes.Get(leaving);
        var no = c.Store.Nodes.All.Where(n => n.Id == leaving || !c.Hub.IsConnected(n.Id) || !Fits(s, from, n)).Select(n => n.Id).ToHashSet();
        return c.Store.Nodes.Get(c.Scheduler.Place(s with { Node = null, Placement = [] }, no).Nodes[0]);
    }

    /// <summary>Does the whole move and says how it went. Failures leave the service where it was.</summary>
    /// <param name="where">Decides when it is this service's turn, because an earlier move may have changed the answer. Null means that there is nothing to do.</param>
    /// <param name="old">Go back to the copy that an earlier move left there, instead of bringing the data along.</param>
    public async Task<string> Move(string id, Func<Service, FleetNode?> where, Actor by, CancellationToken ct, bool old = false)
    {
        await _turn.WaitAsync(ct);
        IDisposable? turn = null;
        var blob = $"backup-{id}-move-{Ids.New("m")}";
        try
        {
            var s = c.Store.Services.Get(id);
            var name = $"{s.Project}/{s.Name}";
            if (where(s) is not { } to) return $"{name} has moved already.";
            try { Check(s, to, old); }
            catch (Refusal e) { c.Watch.Open("move", id, Severity.Warning, $"{name} could not move to {to.Name}", e.Message, null); throw; } // it waited, so nobody may be listening any more
            var from = From(s);
            var oldAt = s.OldCopy?.At;
            var there = c.Hub.IsConnected(from.Id); // going back to an old copy is most needed when it is not
            var before = old ? null : On(id, from.Id, s)?.State;
            var (back, handed, wayBack) = (true, false, ""); // back: whether the old place is still the right one
            c.Say(by, "move", name, $"Moving {name} from {from.Name} to {to.Name}. It works on while {to.Name} gets ready.");
            try
            {
                var volumes = s.Volumes.Select(v => v.Name).ToList();
                RunTask Task(string kind, int seconds, IReadOnlyList<string>? of = null) => new() { TaskId = Ids.New("task"), Kind = kind, ServiceId = id, Blob = blob, Volumes = of ?? volumes, Whole = true, TimeoutSeconds = seconds };
                var roots = s.OldCopy?.Roots ?? [];
                if (old && await c.Hub.Run(to.Id, Task("held", 60, roots), ct) is { Ok: false } lacks) // asked before anything is prepared there, because that would create what is missing
                {
                    if (lacks.ExitCode == 3) Edit(id, x => x with { OldCopy = null });
                    throw new Refusal($"The old copy on {to.Name} cannot be used: {(lacks.ExitCode == 3 ? $"{lacks.Output} is gone" : lacks.Output)}", 409);
                }
                if (there)
                {
                    var can = await c.Hub.Run(from.Id, Task("movable", 60), ct);
                    if (!can.Ok && !old) throw new Refusal(can.Output, 409);
                    if (can.Ok) roots = can.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
                }
                s = Edit(id, x => x with { Moving = new Move(to.Id, x.Stopped, from.Id) });
                if (Releasing(id)) throw new Refusal("A release began at the same moment. Move it when that is done", 409);
                await c.EnsureImageBlob(s, [to.Id]);
                c.Planner.PushNow();
                var asked = Stopwatch.StartNew(); // news from an earlier attempt may still be on its way
                await Until(() => On(id, to.Id, s) switch { { State: RunState.Stopped } => true, { State: RunState.Failed } bad when asked.Elapsed > Settle => throw new Refusal($"{to.Name} could not get it ready: {bad.Error}", 409), _ => false }, Ready, $"{to.Name} did not get it ready in time.", ct);

                turn = await c.CopyTurn(from.Id, ct); // a backup that is running is finished first, and one that waits finds the new place
                var still = Stopwatch.StartNew();
                Edit(id, x => x with { Stopped = true });
                c.Planner.PushNow();
                if (there) await Until(() => On(id, from.Id, s) is { State: RunState.Stopped }, Halt, $"It did not stop on {from.Name}.", ct);
                var at = there ? DateTimeOffset.UtcNow : from.LastSeen ?? DateTimeOffset.UtcNow;
                var copy = old ? new TaskDone("", false, "", 0) : await c.Hub.Run(from.Id, Task("backup", 3600), ct);
                if (!old && !copy.Ok && copy.Output != Node.NodeHost.NothingYet) throw new Refusal($"Its data could not be copied: {copy.Output}", 500);
                var behind = "";
                if (copy.Ok)
                {
                    if (s.OldCopy?.Node == to.Id) s = Edit(id, x => x with { OldCopy = null }); // about to be overwritten
                    var put = await c.Hub.Run(to.Id, Task("restore", 3600), ct);
                    if (!put.Ok) throw new Refusal($"Its data could not be put on {to.Name}: {put.Output}", 500);
                    if (put.Output.StartsWith("Left behind", StringComparison.Ordinal)) behind = " " + put.Output;
                }

                if (!c.Hub.IsConnected(to.Id)) throw new Refusal($"{to.Name} went offline", 503);

                // From here on the new place is the right one, unless it is certain that nobody has used it.
                var earlier = s.OldCopy;
                var reusable = (copy.Ok || old) && !roots.Any(r => r[0] == '@'); // Docker does not give volumes without a name back to a service that returns
                (back, handed) = (false, true);
                s = Edit(id, x => x with { Placement = [to.Id], Leaving = [], Node = x.Node is null ? null : to.Id, Stopped = x.Moving!.WasStopped, Moving = x.Moving with { HandedOver = true }, OldCopy = reusable ? new OldCopy(from.Id, at, roots, Keeps(x)) : null });
                c.Remember(); // a control plane that is rebuilt has to know the new place, or it would start the old copy
                wayBack = $"{(copy.Ok || old ? $" {from.Name} still has the copy of its data from {at:HH:mm} UTC." : "")}{(reusable ? " service.move with oldCopy=true goes back to that one." : "")}";
                if (s.Stopped) c.Planner.PushNow();
                var (up, used, trouble) = s.Stopped ? (true, false, "") : await Arrival(s, to, before, ct);
                if (!up && !used)
                {
                    Edit(id, x => x with { Stopped = true });
                    c.Planner.PushNow();
                    await Until(() => On(id, to.Id, s) is { State: RunState.Stopped }, Halt, $"{trouble}. It could not be stopped there either", ct);
                    back = true;
                    Edit(id, x => x with { OldCopy = earlier });
                    throw new Refusal(trouble, 500);
                }
                Edit(id, x => x with { Moving = null });
                c.Planner.PushNow();
                var kept = copy.Ok || old ? $" {from.Name} still has the copy of its data from {at:HH:mm} UTC." : "";
                if (!up)
                {
                    var how = $"{name} is on {to.Name} now, but {trouble}. It stays there, because it may have new data already.{wayBack}";
                    c.Watch.Open("move", id, Severity.Warning, $"{name} moved to {to.Name} and is not well", how, null);
                    c.Say(by, "moved", name, how);
                    return how;
                }
                c.Watch.Close("move", id);
                var said = $"Moved {name} from {from.Name} to {to.Name}.{(copy.Ok ? $" It stood still for {Text.Span(still.Elapsed)} while {Text.Bytes(copy.Bytes)} travelled." : "")}{(old ? $" It uses the data that was there since {oldAt:HH:mm} UTC.{(there ? "" : $" If {from.Name} is only cut off, it goes on with its own copy until it is back.")}" : "")}{behind}{kept}";
                c.Say(by, "moved", name, said);
                return said;
            }
            catch (Exception e) when (!ct.IsCancellationRequested && c.Store.Services.Find(id) is not null)
            {
                Edit(id, x => (back ? x with { Placement = [from.Id], Leaving = [], Node = x.Node is null ? null : from.Id } : x) with { Stopped = x.Moving?.WasStopped ?? x.Stopped, Moving = null });
                c.Planner.PushNow();
                if (handed && back) c.Remember();
                if (e is not Refusal) Log.Error("move", name, e);
                var why = e is Refusal ? e.Message.TrimEnd().TrimEnd('.') : "Something broke on the way; the log says more";
                why = !back ? $"{why}. It stays on {to.Name}, because it may have new data already.{wayBack}"
                    : handed && (s.Ports.Count > 0 || s.Kind == ServiceKind.Compose) ? $"{why}. It goes on where it was, on {from.Name}, with all its data. Should a part of it have stored anything on {to.Name} before it failed, that is still there, unused."
                    : $"{why}. It goes on where it was, on {from.Name}, with all its data.";
                c.Watch.Open("move", id, Severity.Warning, back ? $"{name} could not move to {to.Name}" : $"{name} moved to {to.Name} and is not well", why, null);
                throw new Refusal(why, (e as Refusal)?.Status ?? 500);
            }
        }
        finally { turn?.Dispose(); c.Blobs.Delete(blob); _turn.Release(); c.Deployer.Pump(); }
    }

    /// <summary>
    /// How it goes in the new place. Used means that somebody may have reached it there, so its data can be newer than
    /// the copy it came from. That is also assumed when the server falls silent.
    /// </summary>
    private async Task<(bool Up, bool Used, string Trouble)> Arrival(Service s, FleetNode to, RunState? before, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        var grace = TimeSpan.FromSeconds(s.Health.GraceSeconds);
        var used = false;
        (bool, bool, string)? end = null;
        void Lost(string node) { if (node == to.Id) used = true; } // nobody saw what happened there meanwhile
        c.Hub.Disconnected += Lost;
        try
        {
            c.Planner.PushNow();
            await Until(() =>
            {
                var now = On(s.Id, to.Id, s);
                if (now is { Serving: not null, State: not (RunState.Failed or RunState.Stopped) }) used = true;
                if (now is { State: RunState.Running or RunState.Asleep } && now.Serving == s.ActiveDeployment || now is { State: RunState.Failed or RunState.Degraded } && now.State == before) end = (true, true, "");
                // Parts of a stack may fail once or twice until those they need have started.
                else if (now?.State == RunState.Failed && (s.Kind != ServiceKind.Compose || clock.Elapsed > Patience)) end = (false, used, $"it does not start on {to.Name}: {now.Error}");
                else if (now?.State == RunState.Degraded && clock.Elapsed > grace + Patience) end = (false, true, $"only a part of it works there: {now.Error}");
                return end is not null;
            }, grace + TimeSpan.FromMinutes(5), "", ct);
        }
        catch (Refusal) { end = (false, true, "it has not answered there so far"); }
        finally { c.Hub.Disconnected -= Lost; }
        return end!.Value;
    }

    /// <summary>Moves several, one after another, and keeps going when one of them has to stay.</summary>
    public async Task MoveAll(IReadOnlyList<string> ids, string leaving, Actor by, CancellationToken ct)
    {
        foreach (var id in ids)
        {
            if (c.Store.Services.Find(id) is not { } s) continue;
            try { await Move(id, x => x.Placement.Contains(leaving) ? Elsewhere(x, leaving) : null, by, ct); }
            catch (Refusal e) { c.Watch.Open("move", id, Severity.Warning, $"{s.Project}/{s.Name} stays on {c.Store.Nodes.Find(leaving)?.Name}", e.Message, null); }
        }
    }

    /// <summary>A move that ended with the process it ran in. Before the hand-over the old place is the right one, afterwards the new.</summary>
    public void Resume()
    {
        foreach (var s in c.Store.Services.All.Where(s => s.Moving is not null).ToList())
        {
            c.Blobs.DeleteAll($"backup-{s.Id}-move-");
            Edit(s.Id, x => x with { Stopped = x.Moving!.WasStopped, Moving = null });
            c.Remember();
            if (!s.Moving!.HandedOver) c.Watch.Open("move", s.Id, Severity.Warning, $"{s.Project}/{s.Name} did not move", "The control plane was restarted on the way. The service goes on where it was, with all its data. Move it again if you still want to.", null);
        }
    }

    private Service Edit(string id, Func<Service, Service> change) => c.Store.Services.Edit(id, change) ?? throw new Refusal("The service was deleted on the way.", 404);

    private bool Releasing(string id) => c.Store.Deployments.All.Any(d => d.ServiceId == id && !Deployer.Terminal(d.Status));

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
