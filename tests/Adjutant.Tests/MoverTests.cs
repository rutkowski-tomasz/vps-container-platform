using System.Text.Json.Nodes;

namespace Adjutant.Tests;

/// <summary>A service and its data arrive together or stay together.</summary>
public sealed class MoverTests : IAsyncLifetime
{
    private readonly TestFleet _f = new("atlas", "borealis");
    private readonly List<string> _log = [];
    private string? _fails;
    private bool _starts = true;
    private readonly CancellationTokenSource _stop = new();

    public ValueTask InitializeAsync()
    {
        _f.Running("db", s => s with { Kind = ServiceKind.Database, Engine = "postgres", Volumes = [new Volume("data", "/data")] }, "atlas");
        foreach (var n in new[] { "atlas", "borealis" })
        {
            _f.Nodes[n].Answer = t => { lock (_log) _log.Add($"{n} {t.Kind}"); return new TaskDone(t.TaskId, t.Kind != _fails, t.Kind == _fails ? "no room" : "done", 0, 2048); };
            _ = Obey(n);
        }
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync() { await _stop.CancelAsync(); await _f.DisposeAsync(); }

    /// <summary>A node that does what it is told, and says so.</summary>
    private async Task Obey(string node)
    {
        var last = "";
        while (!_stop.IsCancellationRequested)
        {
            await Task.Delay(5);
            if (_f.Nodes[node].Of<Desired>().LastOrDefault()?.Spec is not { } spec) continue;
            var w = spec.Workloads.FirstOrDefault(w => w.ServiceId == "svc_maindb");
            var now = w is null ? "gone" : w.Prepare ? "ready" : w.Stopped ? "stopped" : "running";
            if (now == last) continue;
            last = now;
            lock (_log) _log.Add($"{node} {now}");
            var s = _f.C.Store.Services.Get("svc_maindb");
            if (now == "running" && node == "borealis" && !_starts) _f.Report(node, s, null, RunState.Failed, "dep_db", "it crashed");
            else if (now != "gone") _f.Report(node, s, now == "running" ? "dep_db" : null, now == "running" ? RunState.Running : RunState.Stopped, "dep_db");
        }
    }

    private Service Db => _f.C.Store.Services.Get("svc_maindb");
    private string Place => $"{string.Join(' ', Db.Placement)}{(Db.Stopped ? " stopped" : " works")}{(Db.Moving is null ? "" : " moving")}";
    private Task<Reply> Move(string to = "borealis") => _f.Do("service.move", new() { ["service"] = "main/db", ["node"] = to });
    private string[] Log() { lock (_log) return [.. _log]; }

    [Fact]
    public async Task It_gets_ready_first_and_stands_still_only_for_the_copy()
    {
        _f.C.Planner.PushNow();
        await TestFleet.Until(() => Log().Contains("atlas running"), "the start");
        var r = await Move();
        Assert.StartsWith("Moved main/db from atlas to borealis. It stood still for", r.Text);
        Assert.Contains("atlas still has the old copy", r.Text);
        Assert.Equal(["borealis ready", "atlas stopped", "atlas backup", "borealis restore"], Log().Where(l => l is not ("borealis gone" or "atlas running")).Take(4));
        Assert.Equal("node_borealis works", Place);
        await TestFleet.Until(() => Log().Contains("atlas gone"), "the old place to be left");
        Assert.True(Array.IndexOf(Log(), "borealis running") > Array.IndexOf(Log(), "borealis restore"));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(_f.C.Blobs.PathOf("x"))!, "backup-*"));
    }

    [Theory]
    [InlineData("backup", true, "could not be copied: no room")]
    [InlineData("restore", true, "could not be put on borealis: no room")]
    [InlineData(null, false, "does not start on borealis: it crashed")]
    public async Task Whatever_fails_it_goes_on_where_it_was(string? fails, bool starts, string why)
    {
        (_fails, _starts) = (fails, starts);
        var e = await Assert.ThrowsAsync<Refusal>(() => Move());
        Assert.Contains(why, e.Message);
        Assert.Contains("goes on where it was, on atlas", e.Message);
        Assert.Equal("node_atlas works", Place);
        await TestFleet.Until(() => Log().Last(l => l.StartsWith("atlas")) == "atlas running", "atlas to go on");
        Assert.Contains(_f.C.Store.Incidents.All, i => i is { Kind: "move", ResolvedAt: null });
        (_fails, _starts) = (null, true);
        Assert.StartsWith("Moved", (await Move()).Text);
        Assert.DoesNotContain(_f.C.Store.Incidents.All, i => i is { Kind: "move", ResolvedAt: null });
    }

    [Fact]
    public async Task A_backup_that_waited_for_the_move_copies_the_new_place()
    {
        Task<BackupRun>? nightly = null;
        var answer = _f.Nodes["atlas"].Answer;
        _f.Nodes["atlas"].Answer = t => { if (t.Kind == "backup") nightly ??= _f.C.Backup(Db, false, default); return answer!(t); };
        await Move();
        Assert.True((await nightly!).Ok);
        Assert.Equal(1, Log().Count(l => l == "atlas backup"));
        Assert.Contains("borealis backup", Log());
    }

    [Fact]
    public async Task What_was_stopped_arrives_stopped()
    {
        await _f.Do("service.stop", new() { ["service"] = "main/db" });
        await Move();
        Assert.Equal("node_borealis stopped", Place);
        Assert.DoesNotContain("borealis running", Log());
    }

    [Fact]
    public async Task A_restart_on_the_way_puts_it_back()
    {
        _f.C.Store.Services.Edit("svc_maindb", s => s with { Moving = new Move("node_borealis", false), Stopped = true });
        Assert.Contains("is moving to borealis", (await Assert.ThrowsAsync<Refusal>(() => _f.Do("service.start", new() { ["service"] = "main/db" }))).Message);
        var left = _f.C.Blobs.PathOf("backup-svc_maindb-move-m_1");
        File.WriteAllText(left, "half a copy");
        _f.C.Mover.Resume();
        Assert.False(File.Exists(left));
        Assert.Equal("node_atlas works", Place);
    }

    [Fact]
    public async Task A_new_server_in_the_settings_never_starts_it_empty()
    {
        var e = await Assert.ThrowsAsync<Refusal>(() => _f.Do("service.update", new() { ["service"] = "main/db", ["node"] = "borealis" }));
        Assert.Contains("service.move takes the data along", e.Message);
        Assert.Equal(["node_atlas"], Db.Placement);
    }

    [Fact]
    public async Task Another_kind_of_processor_is_refused_before_anything_stops()
    {
        _f.C.Store.Nodes.Edit("node_borealis", n => n with { Facts = n.Facts with { Arch = "arm64" } });
        Assert.Contains("processor", (await Assert.ThrowsAsync<Refusal>(() => Move())).Message);
        Assert.Null(Db.Moving);
        Assert.Contains("on atlas already", (await Assert.ThrowsAsync<Refusal>(() => Move("atlas"))).Message);
    }

    [Fact]
    public async Task Draining_with_data_empties_a_server()
    {
        _f.Running("web", "atlas");
        var r = await _f.Do("node.drain", new() { ["node"] = "atlas" });
        Assert.Contains("Staying, because their data is there: main/db", r.Text);
        await _f.Do("node.drain", new() { ["node"] = "atlas", ["withData"] = true });
        await TestFleet.Until(() => Db.Placement is ["node_borealis"] && Db.Moving is null, "the database to follow");
    }

    [Fact]
    public void Advice_to_save_a_server_says_what_would_stand_still()
    {
        _f.C.Store.Services.Edit("svc_maindb", s => s with { Placement = ["node_borealis"], MemoryMb = 256 });
        _f.C.Store.Nodes.Edit("node_borealis", n => n with { MonthlyCost = 5 });
        Assert.Null(_f.C.Fleet.Spare()); // what happens by itself never stops a database
        var a = Assert.Single(_f.C.Advisor.All(), a => a.Title == "You could do without borealis");
        Assert.Contains("except db: it stands still while its files travel", a.Detail);
        Assert.Contains("withData", a.Args!.ToJsonString());
    }
}
