global using Adjutant.Server;
global using Xunit;
using System.Text.Json.Nodes;

[assembly: System.Runtime.Versioning.SupportedOSPlatform("linux")]

namespace Adjutant.Tests;

/// <summary>A control plane that was never started: state, decisions and messages, but no clocks, sockets or Docker.</summary>
public sealed class TestFleet : IAsyncDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("adj-test-").FullName;
    public Control C { get; }
    public Dictionary<string, Wire> Nodes { get; } = [];
    public static readonly Actor Ada = new(ActorKind.Human, "ada");

    /// <summary>A server that says yes to every one-shot task.</summary>
    public sealed class Wire(Hub hub, string node) : INodeConnection
    {
        public List<LinkMessage> Sent { get; } = [];
        public Func<RunTask, TaskDone> Answer { get; set; } = t => new TaskDone(t.TaskId, true, "done", 0);
        public void Send(LinkMessage message)
        {
            lock (Sent) Sent.Add(message);
            if (message is RunTask t) _ = Task.Run(() => hub.Receive(node, Answer(t)));
        }
        public void Close() { }
        public NodeSpec Spec { get { lock (Sent) return Sent.OfType<Desired>().Last().Spec; } }
        public List<T> Of<T>() { lock (Sent) return [.. Sent.OfType<T>()]; }
    }

    public TestFleet(params string[] nodes)
    {
        C = new Control(new ControlOptions { DataDir = _dir }, null);
        foreach (var n in nodes) Node(n);
    }

    public FleetNode Node(string name, long memoryMb = 4096)
    {
        var node = C.Store.Nodes.Put(new FleetNode { Id = "node_" + name, Name = name, Local = Nodes.Count == 0, Status = NodeStatus.Online, CreatedAt = DateTimeOffset.UtcNow, Ip = $"10.0.0.{Nodes.Count + 1}" });
        Nodes[name] = new Wire(C.Hub, node.Id);
        C.Hub.Attach(node.Id, Nodes[name], new NodeFacts { MemoryMb = memoryMb, PublicIp = node.Ip, Cpus = 2, LinkPort = 7443, LinkFingerprint = "fp-" + name });
        return C.Store.Nodes.Get(node.Id);
    }

    public Service Service(string name, string project = "main", Func<Service, Service>? with = null)
    {
        var s = new Service { Id = "svc_" + project + name, Name = name, Project = project, Source = new Source { Type = SourceType.Image, Image = name + ":1" }, Port = 8080, LinkPort = 20000 + C.Store.Services.Count, CreatedAt = DateTimeOffset.UtcNow };
        return C.Store.Services.Put(with is null ? s : with(s));
    }

    /// <summary>A service with a live release that every node it is placed on reports as serving.</summary>
    public Service Running(string name, params string[] on) => Running(name, null, on);
    public Service Running(string name, Func<Service, Service>? with, params string[] on)
    {
        var dep = C.Store.Deployments.Put(new Deployment { Id = "dep_" + name, ServiceId = "svc_main" + name, Number = 1, Status = DeployStatus.Live, By = Ada, Image = name + ":1", CreatedAt = DateTimeOffset.UtcNow });
        var s = Service(name, with: x => (with?.Invoke(x) ?? x) with { ActiveDeployment = dep.Id, Placement = [.. on.Select(n => "node_" + n)], Replicas = Math.Max(1, on.Length) });
        foreach (var n in on.Distinct()) Report(n, s, dep.Id);
        return s;
    }

    private readonly Dictionary<string, Dictionary<string, WorkloadStatus>> _reported = [];

    public void Report(string node, Service s, string? serving, RunState state = RunState.Running, string? deployment = null, string? error = null)
    {
        if (!_reported.TryGetValue(node, out var all)) _reported[node] = all = [];
        all[s.Id] = new WorkloadStatus { ServiceId = s.Id, DeploymentId = deployment ?? serving ?? "", State = state, Running = state == RunState.Running ? 1 : 0, Serving = serving, Error = error };
        C.Hub.Receive("node_" + node, new Observed(1, [.. all.Values]));
    }

    public static async Task Until(Func<bool> done, string what)
    {
        for (var i = 0; i < 200; i++) { if (done()) return; await Task.Delay(20); }
        Assert.Fail("Timed out waiting for " + what);
    }

    public Task<Reply> Do(string action, JsonObject args, ApiToken? token = null)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(args.ToJsonString());
        return C.Actions.Invoke(action, doc.RootElement.Clone(), token is null ? Ada : new Actor(ActorKind.Agent, token.Name, token.Id), token, CancellationToken.None);
    }

    public async ValueTask DisposeAsync() { await C.DisposeAsync(); Directory.Delete(_dir, true); }
}
