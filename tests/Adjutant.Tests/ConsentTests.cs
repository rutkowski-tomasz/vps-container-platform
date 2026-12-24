using System.Text.Json;
using System.Text.Json.Nodes;
using Adjutant.Assist;

namespace Adjutant.Tests;

/// <summary>What a person agreed to is what happens, and nothing they did not mean counts as agreeing.</summary>
public sealed class ConsentTests : IAsyncLifetime
{
    private readonly TestFleet _f = new("atlas");
    private readonly ApiToken _agent = new() { Id = "tok_ci", Name = "ci", Hash = "x", Scope = Risk.Read, AskAbove = true };

    public ValueTask InitializeAsync()
    {
        foreach (var n in new[] { "whoami", "prod" }) _f.Running(n, "atlas");
        _f.C.Store.Tokens.Put(_agent);
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync() => _f.DisposeAsync();

    private Task<Answer> Ask(string text) => _f.C.Assistant.Ask(new Call(_f.C, TestFleet.Ada, null, CancellationToken.None), text, "talk");
    private async Task<Approval> Wants(string service)
    {
        var r = await _f.Do("service.delete", new() { ["service"] = service }, _agent);
        return _f.C.Store.Approvals.Get(r.Data!["approval"]!.GetValue<string>());
    }
    private ApprovalStatus Now(Approval a) => _f.C.Store.Approvals.Get(a.Id).Status;

    [Theory]
    [InlineData("leave it")] [InlineData("forget it")] [InlineData("stop that")] [InlineData("never mind")] [InlineData("no")] [InlineData("cancel")] [InlineData("don't")]
    public async Task Turning_away_never_allows_a_request(string said)
    {
        var a = await Wants("main/prod");
        await Ask(said);
        await Ask("restart whoami");
        await Ask(said);
        Assert.Equal(ApprovalStatus.Pending, Now(a));
    }

    [Fact]
    public async Task A_yes_first_says_what_it_would_allow()
    {
        var a = await Wants("main/prod");
        var told = await Ask("yes");
        Assert.Equal(ApprovalStatus.Pending, Now(a));
        Assert.Contains("ci asks for permission: Delete main/prod and keep its volumes", told.Speech);
        Assert.Contains("\"service\":\"main/prod\"", told.Detail);
        var b = await Wants("main/whoami"); // arrives while the person is answering
        await Ask("yes");
        Assert.Equal((ApprovalStatus.Approved, ApprovalStatus.Pending), (Now(a), Now(b)));
    }

    [Fact]
    public async Task Refusing_takes_one_word_when_one_request_waits()
    {
        var a = await Wants("main/prod");
        Assert.StartsWith("Denied.", (await Ask("refuse it")).Speech);
        Assert.Equal(ApprovalStatus.Denied, Now(a));
        var (b, c) = (await Wants("main/prod"), await Wants("main/whoami"));
        Assert.Equal("bridge", (await Ask("deny it")).Go);
        Assert.Equal("bridge", (await Ask("allow it")).Go);
        Assert.Equal((ApprovalStatus.Pending, ApprovalStatus.Pending), (Now(b), Now(c)));
    }

    [Fact]
    public async Task A_yes_answers_the_last_message_only()
    {
        Assert.NotNull((await Ask("delete whoami")).Proposal);
        await Ask("status");
        Assert.Equal("There is nothing waiting for a yes.", (await Ask("yes")).Speech);
        Assert.NotNull(_f.C.Store.Services.Find("svc_mainwhoami"));
    }

    [Theory]
    [InlineData("""{"service":"main/prod","DeleteData":true}""", "there is no argument 'DeleteData'")]
    [InlineData("""{"service":"main/whoami","Service":"main/prod"}""", "there is no argument 'Service'")]
    [InlineData("""{"service":"main/whoami","service":"main/prod"}""", "given twice")]
    public async Task Arguments_that_a_card_would_not_show_are_refused(string args, string why)
    {
        using var doc = JsonDocument.Parse(args);
        var e = await Assert.ThrowsAsync<Refusal>(() => _f.C.Actions.Invoke("service.delete", doc.RootElement.Clone(), new Actor(ActorKind.Agent, "ci", _agent.Id), _agent, CancellationToken.None));
        Assert.Contains(why, e.Message);
        Assert.Empty(_f.C.Store.Approvals.All);
    }
}

/// <summary>Backups survive the things that are done in a hurry when data was lost.</summary>
public sealed class BackupTests : IAsyncLifetime
{
    private readonly TestFleet _f = new("atlas");
    private Service _db = null!;
    private bool _copies = true, _restores = true;

    public ValueTask InitializeAsync()
    {
        _db = _f.Running("db", s => s with { Kind = ServiceKind.Database, Engine = "postgres", Volumes = [new Volume("data", "/data")], Backup = new BackupPolicy { Keep = 3 } }, "atlas");
        _f.Nodes["atlas"].Answer = t =>
        {
            if (t.Kind == "backup" && _copies) File.WriteAllText(_f.C.Blobs.PathOf(t.Blob!), "dump");
            if (t.Kind == "restore") Assert.True(File.Exists(_f.C.Blobs.PathOf(t.Blob!)));
            var ok = t.Kind switch { "backup" => _copies, "restore" => _restores, _ => true };
            return new TaskDone(t.TaskId, ok, ok ? "done" : "no room", ok ? 0 : 1);
        };
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync() => _f.DisposeAsync();

    private Task<BackupRun> Backup(bool extra) => _f.C.Backup(_db, extra, CancellationToken.None);
    private string[] Good() => [.. _f.C.Store.Backups.All.Where(b => b.Ok).OrderBy(b => b.At).Select(b => b.Id)];
    private int Restores() => _f.Nodes["atlas"].Of<RunTask>().Count(t => t.Kind == "restore");

    [Fact]
    public async Task Asking_for_many_backups_leaves_the_nightly_ones_alone()
    {
        var nightly = new List<string>();
        for (var i = 0; i < 4; i++) nightly.Add((await Backup(false)).Id);
        for (var i = 0; i < 6; i++) await _f.Do("backup.run", new() { ["service"] = "main/db" });
        Assert.Equal(nightly[1..], Good().Intersect(nightly));
        Assert.Equal(6, Good().Length);
    }

    [Fact]
    public async Task Restoring_the_oldest_backup_does_not_rotate_it_out()
    {
        var first = (await Backup(true)).Id;
        for (var i = 0; i < 2; i++) await Backup(true);
        _restores = false;
        var e = await Assert.ThrowsAsync<Refusal>(() => _f.Do("backup.restore", new() { ["service"] = "main/db", ["backup"] = first }));
        Assert.Contains("The state just before is kept as", e.Message);
        Assert.Contains(first, Good());
        _restores = true;
        Assert.StartsWith("Restored main/db", (await _f.Do("backup.restore", new() { ["service"] = "main/db", ["backup"] = first })).Text);
        Assert.True(File.Exists(_f.C.Blobs.PathOf(_f.C.Store.Backups.Get(first).Location![6..])));
    }

    [Fact]
    public async Task Without_a_copy_of_the_present_state_nothing_is_overwritten()
    {
        await Backup(false);
        _copies = false;
        var e = await Assert.ThrowsAsync<Refusal>(() => _f.Do("backup.restore", new() { ["service"] = "main/db" }));
        Assert.Contains("Nothing was changed", e.Message);
        Assert.Contains("skipCopy", e.Message);
        Assert.Equal(0, Restores());
        Assert.Contains("No copy was made", (await _f.Do("backup.restore", new() { ["service"] = "main/db", ["skipCopy"] = true })).Text);
        Assert.Equal(1, Restores());
    }

    [Fact]
    public async Task Keeping_fewer_deletes_backups_so_it_takes_the_right_to_delete()
    {
        for (var i = 0; i < 3; i++) await Backup(false);
        var writer = new ApiToken { Id = "tok_w", Name = "w", Hash = "x", Scope = Risk.Write, AskAbove = false };
        var fewer = new JsonObject { ["service"] = "main/db", ["keep"] = 1 };
        Assert.Contains("may not delete", (await Assert.ThrowsAsync<Refusal>(() => _f.Do("backup.policy", fewer, writer))).Message);
        var r = await _f.Do("backup.policy", fewer, writer with { Id = "tok_a", AskAbove = true });
        Assert.Contains("It cannot be undone: delete the oldest backups", r.Text);
        Assert.Contains("keeping 5", (await _f.Do("backup.policy", new() { ["service"] = "main/db", ["keep"] = 5 }, writer)).Text);
        Assert.Contains("keeping 1", (await _f.Do("backup.policy", fewer)).Text);
    }
}
