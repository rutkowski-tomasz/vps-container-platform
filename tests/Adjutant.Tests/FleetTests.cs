using System.Text.Json.Nodes;

namespace Adjutant.Tests;

public class SchedulerTests
{
    [Fact]
    public async Task Fills_the_fuller_server_first()
    {
        await using var f = new TestFleet("a", "b");
        f.Running("big", s => s with { MemoryMb = 2048 }, "b");
        Assert.Equal(["node_b"], f.C.Scheduler.Place(f.Service("x", "other")).Nodes);
    }

    [Fact]
    public async Task Spreads_replicas_and_shares_only_when_it_must()
    {
        await using var f = new TestFleet("a", "b", "c");
        Assert.Equal(3, f.C.Scheduler.Place(f.Service("x", with: s => s with { Replicas = 3 })).Nodes.Distinct().Count());
        var five = f.C.Scheduler.Place(f.Service("y", with: s => s with { Replicas = 5 })).Nodes;
        Assert.Equal([1, 2, 2], five.GroupBy(n => n).Select(g => g.Count()).Order());
    }

    [Fact]
    public async Task Says_so_when_nothing_fits_and_takes_the_least_bad()
    {
        await using var f = new TestFleet();
        f.Node("small", 1024); f.Node("large", 2048);
        f.Running("hog", s => s with { MemoryMb = 2800 }, "large");
        var d = f.C.Scheduler.Place(f.Service("x", with: s => s with { MemoryMb = 4000 }));
        Assert.True(d.Overcommitted);
        Assert.Single(d.Nodes);
        Assert.False(f.C.Scheduler.Place(f.Service("y", with: s => s with { MemoryMb = 256 })).Overcommitted);
    }

    [Fact]
    public async Task Avoids_cordoned_offline_and_excluded_servers()
    {
        await using var f = new TestFleet("a", "b", "c");
        f.C.Store.Nodes.Edit("node_a", n => n with { Cordoned = true });
        f.C.Store.Nodes.Edit("node_b", n => n with { Status = NodeStatus.Offline });
        var s = f.Service("x");
        Assert.Equal(["node_c"], f.C.Scheduler.Place(s).Nodes);
        Assert.Throws<Refusal>(() => f.C.Scheduler.Place(s, new HashSet<string> { "node_c" }));
    }

    [Fact]
    public async Task Data_stays_where_it_is()
    {
        await using var f = new TestFleet("a", "b");
        var db = f.Running("db", s => s with { Kind = ServiceKind.Database }, "b");
        f.Running("noise", s => s with { MemoryMb = 3000 }, "b");
        Assert.Equal(["node_b"], f.C.Scheduler.Place(db).Nodes);
    }

    [Fact]
    public async Task Files_go_everywhere()
    {
        await using var f = new TestFleet("a", "b", "c");
        Assert.Equal(3, f.C.Scheduler.Place(f.Service("site", with: s => s with { Kind = ServiceKind.Static })).Nodes.Count);
    }
}

public class PlannerTests
{
    private static string? Env(NodeSpec spec, string service, string key) => spec.Workloads.Single(w => w.Name == service).Env.FirstOrDefault(e => e.StartsWith(key + "=", StringComparison.Ordinal))?[(key.Length + 1)..];

    [Fact]
    public async Task References_resolve_to_neighbours_directly_and_to_others_through_a_gate()
    {
        await using var f = new TestFleet("a", "b");
        var api = f.Running("api", "a");
        f.Running("near", s => s with { Env = [new EnvVar { Key = "API", Value = "${{api.URL}}/v1" }, new EnvVar { Key = "H", Value = "${{ api.HOST }}:${{main/api.PORT}}" }] }, "a");
        f.Running("far", s => s with { Env = [new EnvVar { Key = "API", Value = "${{api.URL}}/v1" }] }, "b");
        var a = f.C.Planner.SpecFor("node_a"); var b = f.C.Planner.SpecFor("node_b");
        Assert.Equal("http://api:8080/v1", Env(a, "near", "API"));
        Assert.Equal("api:8080", Env(a, "near", "H"));
        Assert.Empty(a.Gates);
        Assert.Equal($"http://host.adj.internal:{api.LinkPort}/v1", Env(b, "far", "API"));
        Assert.Equal(new TcpGate(api.Id, "node_a", api.LinkPort, 8080), Assert.Single(b.Gates));
    }

    [Fact]
    public async Task A_service_that_cannot_be_described_does_not_hold_up_the_others()
    {
        await using var f = new TestFleet("a");
        f.Running("good", "a");
        var bad = f.Running("bad", s => s with { Kind = ServiceKind.Compose, Source = new Source { Type = SourceType.Compose, Compose = "services:\n  web:\n    image: x\n" } }, "a");
        f.C.Planner.PushNow();
        Assert.Empty(f.Nodes["a"].Spec.Keep);
        f.C.Store.Services.Edit(bad.Id, s => s with { Source = s.Source with { Compose = "services: [" } });
        f.C.Store.Services.Edit("svc_maingood", s => s with { MemoryMb = 321 });
        f.C.Planner.PushNow();
        var spec = f.Nodes["a"].Spec;
        Assert.Equal(321, Assert.Single(spec.Workloads).MemoryMb);
        Assert.Equal([bad.Id], spec.Keep);
        Assert.Contains(f.C.Store.Incidents.All, i => i.Subject == bad.Id && i.ResolvedAt is null);
        // The node goes on with what it had of it.
        var dir = Directory.CreateTempSubdirectory("adj-node-").FullName;
        var node = new Adjutant.Node.Reconciler(null!, new Adjutant.Node.Runtimes(), dir, (_, _, _) => Task.CompletedTask);
        var had = new Workload { ServiceId = bad.Id, Name = "bad", Project = "main", DeploymentId = "dep_old" };
        Assert.True(node.Accept(new NodeSpec { NodeId = "node_a", Revision = 1, Workloads = [had, had with { ServiceId = "svc_gone" }], Gates = [new TcpGate(bad.Id, "node_b", 20009, 80)] }));
        Assert.True(node.Accept(spec));
        Assert.Equal(["svc_maingood", bad.Id], node.Spec.Workloads.Select(w => w.ServiceId));
        Assert.Equal("dep_old", node.Spec.Workloads[1].DeploymentId);
        Assert.Equal(20009, Assert.Single(node.Spec.Gates).ListenPort);
        Assert.False(node.Accept(new NodeSpec { NodeId = "node_a", Revision = 0 }));

        f.C.Store.Services.Edit(bad.Id, s => s with { Source = s.Source with { Compose = "services:\n  web:\n    image: y\n" } });
        f.C.Planner.PushNow();
        Assert.Empty(f.Nodes["a"].Spec.Keep);
        Assert.DoesNotContain(f.C.Store.Incidents.All, i => i.Subject == bad.Id && i.ResolvedAt is null);
    }

    [Fact]
    public async Task A_service_that_may_sleep_is_reached_through_the_gate_that_wakes_it()
    {
        await using var f = new TestFleet("a");
        f.Running("api", s => s with { SleepAfterSeconds = 60 }, "a");
        f.Running("web", s => s with { Env = [new EnvVar { Key = "API", Value = "${{api.HOST}}" }] }, "a");
        var spec = f.C.Planner.SpecFor("node_a");
        Assert.Equal("host.adj.internal", Env(spec, "web", "API"));
        Assert.Single(spec.Gates);
    }

    [Fact]
    public async Task Sealed_values_and_connection_strings_come_out_whole()
    {
        await using var f = new TestFleet("a");
        await f.Do("database.create", new JsonObject { ["engine"] = "postgres", ["name"] = "db", ["wait"] = false });
        var db = f.C.Store.Services.All.Single();
        Assert.All(db.Env.Where(e => e.Key.Contains("PASSWORD")), e => Assert.True(Vault.IsSealed(e.Value)));
        f.Running("web", s => s with { Env = [new EnvVar { Key = "DATABASE_URL", Value = "${{db.URL}}" }, new EnvVar { Key = "PW", Value = "${{db.POSTGRES_PASSWORD}}" }] }, "a");
        var spec = f.C.Planner.SpecFor("node_a");
        var pw = Env(spec, "web", "PW")!;
        Assert.InRange(pw.Length, 16, 64);
        Assert.Matches($"^postgres(ql)?://[^:]+:{pw}@[^:/]+:\\d+/.+$", Env(spec, "web", "DATABASE_URL"));
    }

    [Fact]
    public async Task A_circle_of_references_ends()
    {
        await using var f = new TestFleet("a");
        f.Running("x", s => s with { Env = [new EnvVar { Key = "V", Value = "${{y.V}}" }] }, "a");
        f.Running("y", s => s with { Env = [new EnvVar { Key = "V", Value = "${{x.V}}" }] }, "a");
        f.C.Planner.SpecFor("node_a");
        Assert.Equal("", f.C.Planner.Resolve(f.C.Store.Services.Get("svc_mainx"), "${{nobody.URL}}", "node_a", []));
    }

    [Fact]
    public async Task Nothing_is_sent_twice()
    {
        await using var f = new TestFleet("a");
        f.Running("x", "a");
        f.C.Planner.PushNow();
        var n = f.Nodes["a"].Of<Desired>().Count;
        f.C.Planner.PushNow(); f.C.Planner.PushNow();
        Assert.Equal(n, f.Nodes["a"].Of<Desired>().Count);
    }

    [Fact]
    public async Task Moving_keeps_the_old_copy_and_its_traffic_until_the_new_one_serves()
    {
        await using var f = new TestFleet("a", "b", "edge");
        var s = f.Running("web", x => x with { Domains = [new Domain { Host = "web.example" }] }, "a");
        IEnumerable<string> Routed() => f.Nodes["edge"].Spec.Routes.Single(r => r.ServiceId == s.Id).Nodes;
        bool Has(string node) => f.Nodes[node].Spec.Workloads.Any(w => w.ServiceId == s.Id);
        f.C.Planner.PushNow();

        await f.Do("service.move", new JsonObject { ["service"] = "web", ["node"] = "b" });
        f.C.Planner.PushNow();
        Assert.True(Has("a")); Assert.True(Has("b"));
        Assert.Equal(["node_a"], Routed());

        f.Report("b", s, null, RunState.Starting, "dep_web");
        f.C.Planner.PushNow();
        Assert.Equal(["node_a"], Routed());

        f.Report("b", s, "dep_web");
        await TestFleet.Until(() => Routed().SequenceEqual(["node_b"]), "traffic to move");
        Assert.True(Has("a")); // still there for requests that were on their way
        await TestFleet.Until(() => !Has("a"), "the old copy to go");
        Assert.Empty(f.C.Store.Services.Get(s.Id).Leaving);
    }

    [Fact]
    public async Task A_move_that_fails_leaves_the_old_copy_serving()
    {
        await using var f = new TestFleet("a", "b");
        var s = f.Running("web", x => x with { Domains = [new Domain { Host = "web.example" }] }, "a");
        await f.Do("service.move", new JsonObject { ["service"] = "web", ["node"] = "b" });
        f.Report("b", s, null, RunState.Failed, "dep_web", "exploded");
        await Task.Delay(100);
        f.C.Planner.PushNow();
        Assert.Contains(f.Nodes["a"].Spec.Workloads, w => w.ServiceId == s.Id);
        Assert.Equal(["node_a"], f.Nodes["b"].Spec.Routes.Single(r => r.ServiceId == s.Id).Nodes);
    }

    [Fact]
    public async Task Traffic_avoids_a_server_that_went_offline()
    {
        await using var f = new TestFleet("a", "b");
        var s = f.Running("web", x => x with { Domains = [new Domain { Host = "web.example" }] }, "a", "b");
        Assert.Equal(["node_a", "node_b"], f.C.Planner.Answering(s));
        f.C.Store.Nodes.Edit("node_b", n => n with { Status = NodeStatus.Offline });
        Assert.Equal(["node_a"], f.C.Planner.Answering(s));
    }
}

public class DeployerTests
{
    private static Service Git(TestFleet f) => f.Service("app", with: s => s with { Source = new Source { Type = SourceType.Git, Repo = "https://git.example/x.git", Branch = "main" }, Port = null });

    [Fact]
    public async Task Pushes_in_a_row_build_once()
    {
        await using var f = new TestFleet("a");
        var s = Git(f);
        var all = new List<Deployment>();
        for (var i = 0; i < 5; i++) { all.Add(f.C.Deployer.Start(s, TestFleet.Ada, "push " + i)); if (i == 0) await TestFleet.Until(() => f.Nodes["a"].Of<BuildRequest>().Count == 1, "the first build"); }
        await TestFleet.Until(() => f.Nodes["a"].Of<BuildRequest>().Any(b => b.DeploymentId == all[^1].Id), "the last build");
        await Task.Delay(50);
        DeployStatus Of(int i) => f.C.Store.Deployments.Get(all[i].Id).Status;
        Assert.Equal([DeployStatus.Superseded, DeployStatus.Superseded, DeployStatus.Superseded, DeployStatus.Superseded, DeployStatus.Building], Enumerable.Range(0, 5).Select(Of));
        Assert.Contains(f.Nodes["a"].Of<CancelBuild>(), c => c.DeploymentId == all[0].Id);
        Assert.Equal([1, 2, 3, 4, 5], all.Select(d => d.Number));
    }

    [Fact]
    public async Task A_release_goes_live_when_every_server_serves_it()
    {
        await using var f = new TestFleet("a", "b");
        var s = Git(f);
        s = f.C.Store.Services.Edit(s.Id, x => x with { Replicas = 2 })!;
        var d = f.C.Deployer.Start(s, TestFleet.Ada, "test");
        await TestFleet.Until(() => f.C.Store.Deployments.Get(d.Id).Status == DeployStatus.Building, "the build");
        var builder = f.C.Store.Deployments.Get(d.Id).BuiltOn!;
        f.C.Hub.Receive(builder, new BuildDone(d.Id, true, "adj/app:1", null, null, null, null, "Node", 3000, null));
        Assert.Equal(DeployStatus.Rolling, f.C.Store.Deployments.Get(d.Id).Status);
        f.C.Planner.PushNow();
        var other = f.Nodes.Single(n => "node_" + n.Key != builder);
        Assert.Equal($"image-{d.Id}", other.Value.Spec.Workloads.Single().ImageBlob); // it has to fetch what the other one built
        f.Report("a", s, d.Id);
        Assert.Equal(DeployStatus.Rolling, f.C.Store.Deployments.Get(d.Id).Status);
        f.Report("b", s, d.Id);
        Assert.Equal(DeployStatus.Live, (await f.C.Deployer.Wait(d.Id, new CancellationTokenSource(2000).Token)).Status);
    }

    [Fact]
    public async Task A_failed_release_goes_back_to_the_last_good_one()
    {
        await using var f = new TestFleet("a");
        var s = f.Running("web", "a");
        var good = s.ActiveDeployment;
        var d = f.C.Deployer.Start(s, TestFleet.Ada, "bad", reuse: new Deployment { Id = "x", ServiceId = s.Id, Number = 0, By = TestFleet.Ada, Image = "web:2", CreatedAt = DateTimeOffset.UtcNow });
        await TestFleet.Until(() => f.C.Store.Deployments.Get(d.Id).Status == DeployStatus.Rolling, "the rollout");
        f.Report("a", s, good, RunState.Failed, d.Id, "exited with code 1");
        var done = f.C.Store.Deployments.Get(d.Id);
        Assert.Equal(DeployStatus.Failed, done.Status);
        Assert.Contains("code 1", done.Error);
        Assert.Equal(good, f.C.Store.Services.Get(s.Id).ActiveDeployment);
    }

    [Theory]
    [InlineData("github", "https://github.com/a/b", true)]
    [InlineData("github", "https://github.com.evil.example/a/b", false)]
    [InlineData("github", "https://evil.example/github.com", false)]
    [InlineData("github", "https://github.com@evil.example/x", false)]
    [InlineData("mine", "https://git.example/x", true)]
    [InlineData("mine", "https://other.example/x", false)]
    [InlineData("hetzner", "https://api.hetzner.cloud/x", false)]
    [InlineData("nohost", "https://git.example/x", false)]
    public async Task Credentials_only_go_to_their_own_host(string credential, string repo, bool sent)
    {
        await using var f = new TestFleet("a");
        f.C.Store.Save(f.C.Store.Settings with
        {
            Secrets = new Dictionary<string, string> { ["github"] = f.C.Vault.Seal("t"), ["mine"] = f.C.Vault.Seal("t"), ["hetzner"] = f.C.Vault.Seal("t"), ["nohost"] = f.C.Vault.Seal("t") },
            SecretHosts = new Dictionary<string, string> { ["mine"] = "git.example" },
        });
        var source = new Source { Type = SourceType.Git, Repo = repo, Credential = credential };
        if (sent) Assert.Equal("t", f.C.Deployer.GitCredential(source)); else Assert.Throws<Refusal>(() => f.C.Deployer.GitCredential(source));
    }
}

public class AddressTests
{
    [Theory]
    [InlineData("10.0.0.5", "203.0.113.9", "203.0.113.9")]       // behind provider NAT
    [InlineData("172.31.4.5", "::ffff:203.0.113.9", "203.0.113.9")]
    [InlineData("100.64.1.1", "203.0.113.9", "203.0.113.9")]
    [InlineData("10.0.0.5", "10.0.0.1", "10.0.0.5")]             // one private network
    [InlineData("203.0.113.5", "203.0.113.9", "203.0.113.5")]    // it knows better
    [InlineData("", "203.0.113.9", "203.0.113.9")]
    [InlineData("10.0.0.5", "2001:db8::1", "10.0.0.5")]
    [InlineData("10.0.0.5", null, "10.0.0.5")]
    public void A_node_is_known_by_the_address_others_can_reach(string claimed, string? seen, string used) =>
        Assert.Equal(used, NodeLink.Address(claimed, seen is null ? null : System.Net.IPAddress.Parse(seen)));
}
