using System.Text.Json.Nodes;

namespace Adjutant.Tests;

/// <summary>A service and its data arrive together or stay together.</summary>
public sealed class MoverTests : IAsyncLifetime
{
    private readonly TestFleet _f = new("atlas", "borealis");
    private readonly List<string> _log = [];
    private string? _fails;
    private bool _starts = true;
    private volatile bool _slow, _half;
    private string _roots = "data";
    private readonly CancellationTokenSource _stop = new();

    public ValueTask InitializeAsync()
    {
        _f.Running("db", s => s with { Kind = ServiceKind.Database, Engine = "postgres", Volumes = [new Volume("data", "/data")] }, "atlas");
        foreach (var n in new[] { "atlas", "borealis" })
        {
            _f.Nodes[n].Answer = t => { lock (_log) _log.Add($"{n} {t.Kind}"); return new TaskDone(t.TaskId, t.Kind != _fails, t.Kind == _fails ? "no room" : t.Kind == "movable" ? _roots : "done", t.Kind == _fails ? 3 : 0, 2048); };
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
            if (now == last || now == "running" && node == "borealis" && _slow) continue;
            last = now;
            lock (_log) _log.Add($"{node} {now}");
            var s = _f.C.Store.Services.Get("svc_maindb");
            if (now == "running" && node == "borealis" && !_starts) _f.Report(node, s, null, RunState.Failed, "dep_db", "it crashed");
            else if (now == "running" && node == "borealis" && _half) _f.Report(node, s, "dep_db", RunState.Degraded, "dep_db", "a part is missing");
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
        Assert.Contains("atlas still has the copy of its data from", r.Text);
        Assert.Equal(["atlas movable", "borealis ready", "atlas stopped", "atlas backup", "borealis restore"], Log().SkipWhile(l => l != "atlas movable").Where(l => l is not ("borealis gone" or "atlas running")).Take(5));
        Assert.Equal("node_borealis works", Place);
        await TestFleet.Until(() => Log().Contains("atlas gone"), "the old place to be left");
        Assert.True(Array.IndexOf(Log(), "borealis running") > Array.IndexOf(Log(), "borealis restore"));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(_f.C.Blobs.PathOf("x"))!, "backup-*"));
    }

    [Theory]
    [InlineData("movable", true, "no room")]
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
    public async Task Once_handed_over_a_restart_leaves_it_in_the_new_place()
    {
        _f.C.Store.Services.Edit("svc_maindb", s => s with { Placement = ["node_borealis"], Moving = new Move("node_borealis", false, "node_atlas", true) });
        _f.C.Mover.Resume();
        Assert.Equal("node_borealis works", Place);
        Assert.DoesNotContain(_f.C.Store.Incidents.All, i => i.Kind == "move");
    }

    /// <summary>What is written in the new place must never be lost by going back to the old copy.</summary>
    [Fact]
    public async Task Whoever_may_have_new_data_stays()
    {
        _half = true;
        var move = Move();
        await TestFleet.Until(() => Log().Contains("borealis running"), "the start in the new place");
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.Equal("node_borealis works moving", Place);
        await _stop.CancelAsync(); // and now it breaks down altogether
        _f.Report("borealis", Db, null, RunState.Failed, "dep_db", "it crashed");
        var said = (await move).Text;
        Assert.StartsWith("main/db is on borealis now, but it does not start on borealis: it crashed. It stays there", said);
        Assert.Contains("atlas still has the copy of its data from", said);
        Assert.Equal("node_borealis works", Place);
        Assert.Contains(_f.C.Store.Incidents.All, i => i is { Kind: "move", ResolvedAt: null } && i.Title.Contains("is not well"));
    }

    [Fact]
    public async Task It_goes_back_to_the_old_copy_when_a_person_says_so()
    {
        Assert.Contains("No server has an old copy", (await Assert.ThrowsAsync<Refusal>(() => Back(to: "borealis"))).Message);
        await Move();
        Assert.Equal("node_atlas", Db.OldCopy!.Node);
        var token = new ApiToken { Id = "tok_1", Name = "bot", Hash = "h", Scope = Risk.Write, CreatedAt = DateTimeOffset.UtcNow };
        Assert.Contains("written since on borealis", (await Back(token)).Text); // it only asked
        Assert.Equal("node_borealis works", Place);
        var before = Log().Length;
        var said = (await Back()).Text;
        Assert.StartsWith("Moved main/db from borealis to atlas. It uses the data that was there since", said);
        Assert.Equal("node_atlas works", Place);
        Assert.DoesNotContain(Log().Skip(before), l => l.EndsWith("backup") || l.EndsWith("restore"));
        Assert.Equal("node_borealis", Db.OldCopy!.Node); // and the other way round it works as well

        Task<Reply> Back(ApiToken? by = null, string to = "atlas") => _f.Do("service.move", new() { ["service"] = "main/db", ["node"] = to, ["oldCopy"] = true }, by);
    }

    [Fact]
    public async Task The_old_copy_helps_when_the_new_server_dies()
    {
        await Move();
        _f.C.Hub.Detach("node_borealis", _f.Nodes["borealis"]);
        Assert.Contains("borealis is offline", (await Assert.ThrowsAsync<Refusal>(() => Move("atlas"))).Message);
        Assert.Contains("If borealis is only cut off, it goes on with its own copy", (await GoBack()).Text);
        Assert.Equal("node_atlas works", Place);
    }

    private Task<Reply> GoBack() => _f.Do("service.move", new() { ["service"] = "main/db", ["node"] = "atlas", ["oldCopy"] = true });

    [Fact]
    public async Task An_old_copy_that_was_overwritten_is_not_offered()
    {
        await Move();
        _fails = "restore"; // the way back empties the folders on atlas and then fails
        await Assert.ThrowsAsync<Refusal>(() => Move("atlas"));
        Assert.Equal("node_borealis works", Place);
        Assert.Null(Db.OldCopy);
        Assert.Contains("No server has an old copy", (await Assert.ThrowsAsync<Refusal>(GoBack)).Message);
    }

    [Fact]
    public async Task An_old_copy_must_be_complete()
    {
        await Move();
        _f.C.Store.Services.Edit("svc_maindb", s => s with { Volumes = [.. s.Volumes, new Volume("wal", "/wal")] });
        Assert.Contains("wal is not in the old copy", (await Assert.ThrowsAsync<Refusal>(GoBack)).Message);
        _f.C.Store.Services.Edit("svc_maindb", s => s with { Volumes = [s.Volumes[0]] });
        _fails = "held";
        Assert.Contains("The old copy on atlas cannot be used: no room is gone. It goes on where it was, on borealis", (await Assert.ThrowsAsync<Refusal>(GoBack)).Message);
        Assert.Null(Db.OldCopy);
        Assert.DoesNotContain("atlas ready", Log());
    }

    [Fact]
    public async Task Volumes_without_a_name_cannot_be_gone_back_to()
    {
        _roots = "data\n@box-1~nameless";
        await Move();
        Assert.Null(Db.OldCopy);
    }

    /// <summary>Whoever was out of sight may have served people, whatever it says when it returns.</summary>
    [Fact]
    public async Task A_server_that_was_cut_off_while_it_arrived_keeps_it()
    {
        _slow = true;
        var move = Move();
        await TestFleet.Until(() => Db.Placement is ["node_borealis"], "the hand-over");
        Assert.Equal("node_atlas", Db.OldCopy!.Node); // known from here on, whatever happens next
        await _stop.CancelAsync();
        await Task.Delay(50, TestContext.Current.CancellationToken);
        _f.C.Hub.Detach("node_borealis", _f.Nodes["borealis"]);
        _f.C.Hub.Attach("node_borealis", _f.Nodes["borealis"], new NodeFacts { MemoryMb = 4096, PublicIp = "10.0.0.2", Cpus = 2, LinkPort = 7443, LinkFingerprint = "fp-borealis" });
        _f.Report("borealis", Db, null, RunState.Failed, "dep_db", "it crashed");
        Assert.Contains("It stays there, because it may have new data already", (await move).Text);
        Assert.Equal("node_borealis works", Place);
    }

    [Fact]
    public async Task A_dead_server_is_not_forgotten_while_another_has_an_old_copy()
    {
        await Move();
        _f.C.Hub.Detach("node_borealis", _f.Nodes["borealis"]);
        var why = (await Assert.ThrowsAsync<Refusal>(() => _f.Do("node.remove", new() { ["node"] = "borealis", ["force"] = true }))).Message;
        Assert.Contains("Go back to that one first: service.move service=main/db node=atlas oldCopy=true", why);
        await GoBack();
        await _f.Do("node.remove", new() { ["node"] = "borealis", ["force"] = true });
        Assert.Null(Db.OldCopy);
        Assert.Equal("node_atlas works", Place);
    }

    [Fact]
    public async Task Nothing_gets_in_between_while_it_arrives()
    {
        _slow = true;
        var move = Move();
        await TestFleet.Until(() => Db.Placement is ["node_borealis"], "the hand-over");
        Assert.Equal("node_borealis works moving", Place);
        Assert.True(_f.Nodes["atlas"].Spec.Workloads.Single().Stopped); // kept, but asleep
        foreach (var action in new[] { "service.stop", "service.restart" })
            Assert.Contains("is moving to borealis", (await Assert.ThrowsAsync<Refusal>(() => _f.Do(action, new() { ["service"] = "main/db" }))).Message);
        Assert.Contains("is moving to borealis", (await Assert.ThrowsAsync<Refusal>(() => _f.Do("node.remove", new() { ["node"] = "borealis", ["force"] = true }))).Message.Replace("with its data right now", ""));
        await _f.Do("service.update", new() { ["service"] = "main/db", ["memoryMb"] = 777, ["wait"] = false }); // waits its turn
        Assert.Equal("dep_db", Db.ActiveDeployment);
        _slow = false;
        Assert.StartsWith("Moved", (await move).Text);
        await TestFleet.Until(() => Db.ActiveDeployment != "dep_db" || _f.C.Store.Deployments.All.Any(d => d.Id != "dep_db" && d.Status == DeployStatus.Rolling), "the release that waited");
        Assert.Equal(["node_borealis"], Db.Placement);
        Assert.Equal(777, Db.MemoryMb);
    }

    [Fact]
    public async Task A_server_in_a_move_cannot_be_removed_even_by_force()
    {
        string? said = null;
        _f.Nodes["atlas"].Answer = t => { if (t.Kind == "backup") said = Assert.Throws<Refusal>(() => _f.Do("node.remove", new() { ["node"] = "borealis", ["force"] = true }).GetAwaiter().GetResult()).Message; return new TaskDone(t.TaskId, true, "done", 0); };
        await Move();
        Assert.Contains("is moving to borealis with its data right now", said);
    }

    [Fact]
    public async Task What_left_by_itself_is_not_moved_again()
    {
        var first = Move();
        await _f.C.Mover.MoveAll(["svc_maindb"], "node_atlas", TestFleet.Ada, default);
        await first;
        Assert.Equal("node_borealis works", Place);
        Assert.Equal(1, Log().Count(l => l.EndsWith("backup")));
        Assert.DoesNotContain(_f.C.Store.Incidents.All, i => i.Kind == "move");
    }

    [Fact]
    public async Task A_service_whose_server_is_gone_can_be_placed_again()
    {
        _f.C.Store.Services.Edit("svc_maindb", s => s with { Placement = ["node_lost"] });
        await _f.Do("service.update", new() { ["service"] = "main/db", ["node"] = "borealis", ["wait"] = false });
        Assert.Equal("node_borealis", Db.Node);
    }

    [Fact]
    public void A_preview_opened_meanwhile_is_not_on_the_way_itself()
    {
        _f.C.Store.Services.Edit("svc_maindb", x => x with { Kind = ServiceKind.App, Engine = null, WebhookSecret = "s3cret", Previews = new PreviewPolicy { Enabled = true }, Source = new Source { Type = SourceType.Git, Repo = "https://github.com/a/b" }, Moving = new Move("node_borealis", false), Stopped = true });
        var body = System.Text.Encoding.UTF8.GetBytes("""{"action":"opened","number":7,"pull_request":{"title":"t","head":{"ref":"x","sha":"abc","repo":{"full_name":"a/b"}},"base":{"repo":{"full_name":"a/b"}}}}""");
        var signed = "sha256=" + Convert.ToHexStringLower(System.Security.Cryptography.HMACSHA256.HashData("s3cret"u8, body));
        new Adjutant.Hooks(_f.C).Receive("svc_maindb", new Microsoft.AspNetCore.Http.HeaderDictionary { ["X-GitHub-Event"] = "pull_request", ["X-Hub-Signature-256"] = signed }, body);
        var preview = _f.C.Store.Services.All.Single(x => x.PreviewOf == "svc_maindb");
        Assert.Null(preview.Moving);
        Assert.False(preview.Stopped);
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
