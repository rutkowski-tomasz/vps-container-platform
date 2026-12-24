using System.Collections.Concurrent;

namespace Adjutant.Server;

public interface INodeConnection
{
    void Send(LinkMessage message);
    void Close();
}

/// <summary>Live links to nodes, plus request/response and streaming on top of them.</summary>
public sealed class Hub(Store store)
{
    private readonly ConcurrentDictionary<string, INodeConnection> _links = new();
    private readonly ConcurrentDictionary<string, (string Node, TaskCompletionSource<TaskDone> Done)> _tasks = new();
    private readonly ConcurrentDictionary<string, (string Node, Action<StreamData> Data, Action<string?> End)> _streams = new();
    private readonly ConcurrentDictionary<string, WorkloadStatus> _status = new(); // node|service

    public event Action<string>? Connected;
    public event Action<string>? Disconnected;
    public event Action<string, Observed>? OnObserved;
    public event Action<string, MetricsFrame>? OnMetrics;
    public event Action<string, NodeEvent>? OnEvent;
    public event Action<BuildLog>? OnBuildLog;
    public event Action<string, BuildDone>? OnBuildDone;

    public bool IsConnected(string node) => _links.ContainsKey(node);
    public IEnumerable<string> ConnectedNodes => _links.Keys;

    public void Attach(string node, INodeConnection link, NodeFacts facts)
    {
        if (_links.TryGetValue(node, out var old)) old.Close();
        _links[node] = link;
        store.Nodes.Edit(node, n => n with { Facts = facts, Ip = facts.PublicIp.Length > 0 ? facts.PublicIp : n.Ip, LastSeen = DateTimeOffset.UtcNow, Status = n.Status is NodeStatus.Draining or NodeStatus.Deleting ? n.Status : NodeStatus.Online });
        Connected?.Invoke(node);
    }

    public void Detach(string node, INodeConnection link)
    {
        if (!_links.TryRemove(new KeyValuePair<string, INodeConnection>(node, link))) return; // already replaced by a newer link
        foreach (var (id, t) in _tasks.Where(t => t.Value.Node == node).ToList()) if (_tasks.TryRemove(id, out _)) t.Done.TrySetResult(new TaskDone(id, false, "The node went offline while working on this.", 1));
        foreach (var (id, s) in _streams.Where(s => s.Value.Node == node).ToList()) if (_streams.TryRemove(id, out _)) s.End("The node went offline.");
        Disconnected?.Invoke(node);
    }

    public bool Send(string node, LinkMessage m) { if (!_links.TryGetValue(node, out var l)) return false; l.Send(m); return true; }
    public void Broadcast(LinkMessage m) { foreach (var l in _links.Values) l.Send(m); }

    public void Receive(string node, LinkMessage m)
    {
        store.Nodes.Touch(node, n => n with { LastSeen = DateTimeOffset.UtcNow });
        switch (m)
        {
            case Observed o:
                foreach (var w in o.Workloads) _status[$"{node}|{w.ServiceId}"] = w;
                var present = o.Workloads.Select(w => $"{node}|{w.ServiceId}").ToHashSet();
                foreach (var k in _status.Keys.Where(k => k.StartsWith(node + "|", StringComparison.Ordinal) && !present.Contains(k))) _status.TryRemove(k, out _);
                OnObserved?.Invoke(node, o);
                break;
            case MetricsFrame f: OnMetrics?.Invoke(node, f); break;
            case NodeEvent e: OnEvent?.Invoke(node, e); break;
            case BuildLog b: OnBuildLog?.Invoke(b); break;
            case BuildDone b: OnBuildDone?.Invoke(node, b); break;
            case TaskDone t: if (_tasks.TryRemove(t.TaskId, out var waiting)) waiting.Done.TrySetResult(t); break;
            case StreamData d: if (_streams.TryGetValue(d.Stream, out var s)) s.Data(d); break;
            case StreamEnd e: if (_streams.TryRemove(e.Stream, out var ended)) ended.End(e.Error); break;
        }
    }

    public IEnumerable<(string Node, WorkloadStatus Status)> StatusOf(string service) =>
        _status.Where(kv => kv.Key.EndsWith("|" + service, StringComparison.Ordinal)).Select(kv => (kv.Key[..kv.Key.IndexOf('|')], kv.Value));

    /// <summary>Folds per-node states into the one state people care about.</summary>
    public (RunState State, int Running, string? Error, string? Logs, string? Serving) Summary(Service s)
    {
        if (s.Stopped) return (RunState.Stopped, 0, null, null, null);
        var all = StatusOf(s.Id).Where(x => s.Placement.Contains(x.Node) || s.Leaving.Any(l => l.Node == x.Node)).Select(x => x.Status).ToList();
        if (all.Count == 0) return (RunState.Pending, 0, null, null, null);
        var running = all.Sum(x => x.Running);
        var bad = all.FirstOrDefault(x => x.State == RunState.Failed);
        var state = bad is not null ? (running > 0 ? RunState.Degraded : RunState.Failed)
            : all.All(x => x.State == RunState.Asleep) ? RunState.Asleep
            : all.Any(x => x.State is RunState.Degraded) ? RunState.Degraded
            : all.Any(x => x.State is RunState.Starting or RunState.Pending) ? RunState.Starting : RunState.Running;
        return (state, running, (bad ?? all.FirstOrDefault(x => x.Error is not null))?.Error, bad?.Logs, all.Select(x => x.Serving).FirstOrDefault(x => x is not null));
    }

    public async Task<TaskDone> Run(string node, RunTask task, CancellationToken ct = default)
    {
        var done = new TaskCompletionSource<TaskDone>(TaskCreationOptions.RunContinuationsAsynchronously);
        _tasks[task.TaskId] = (node, done);
        if (!Send(node, task)) { _tasks.TryRemove(task.TaskId, out _); throw new Refusal($"Node {store.Nodes.Find(node)?.Name ?? node} is offline, so this cannot run right now.", 503); }
        try { return await done.Task.WaitAsync(TimeSpan.FromSeconds(task.TimeoutSeconds + 15), ct); }
        catch (TimeoutException) { _tasks.TryRemove(task.TaskId, out _); return new TaskDone(task.TaskId, false, "The node did not answer in time.", 124); }
    }

    public void Open(string node, string stream, LinkMessage request, Action<StreamData> data, Action<string?> end)
    {
        _streams[stream] = (node, data, end);
        if (!Send(node, request)) { _streams.TryRemove(stream, out _); end("The node is offline."); }
    }

    public void CloseStream(string stream) { if (_streams.TryRemove(stream, out var s)) Send(s.Node, new StreamEnd(stream)); }
    public void ToStream(string stream, LinkMessage m) { if (_streams.TryGetValue(stream, out var s)) Send(s.Node, m); }
}

/// <summary>The local node talks to the control plane by method call; same messages, no socket.</summary>
public sealed class LocalConnection(Node.NodeHost node) : INodeConnection
{
    public void Send(LinkMessage message) => node.Receive(message);
    public void Close() { }
}

/// <summary>Uploads, images, bundles and dumps, as files with a short life.</summary>
public sealed class BlobStore(string dir) : Node.IBlobs
{
    public string PathOf(string id)
    {
        if (id.Length is 0 or > 120 || id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.')) || id.StartsWith('.')) throw new Refusal("Bad blob id.");
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, id);
    }

    /// <summary>Refuses what would fill the disk: the control plane's own database is on it, and so are the services of a single server.</summary>
    public void NeedRoom(long bytes)
    {
        Directory.CreateDirectory(dir);
        var disk = new DriveInfo(dir);
        var spare = Math.Max(0, disk.AvailableFreeSpace - disk.TotalSize / 20);
        if (bytes > spare) throw new Refusal($"The control plane's disk has no room for this: it is {Text.Bytes(bytes)} and {Text.Bytes(spare)} can be used. Keep fewer backups, or send them to object storage in Settings.", 507);
    }

    public Task Fetch(string id, string toFile, CancellationToken ct)
    {
        var path = id == "self" ? Environment.ProcessPath! : PathOf(id);
        if (!File.Exists(path)) throw new Refusal($"'{id}' is no longer stored on the control plane. Deploy again to rebuild it.", 404);
        File.Copy(path, toFile, true);
        return Task.CompletedTask;
    }

    public Task Put(string id, string file, CancellationToken ct) { NeedRoom(new FileInfo(file).Length); File.Copy(file, PathOf(id), true); return Task.CompletedTask; }
    public void Delete(string id) { try { File.Delete(PathOf(id)); } catch (IOException) { /* retried by the next sweep */ } }

    public void DeleteAll(string prefix) { if (Directory.Exists(dir)) foreach (var f in Directory.EnumerateFiles(dir, prefix + "*").ToList()) Delete(Path.GetFileName(f)); }

    /// <summary>Images are needed until every node has them; site bundles as long as a node might join.</summary>
    public void Sweep(IReadOnlySet<string> keep)
    {
        if (!Directory.Exists(dir)) return;
        foreach (var f in new DirectoryInfo(dir).EnumerateFiles().Where(f => f.LastWriteTimeUtc < DateTime.UtcNow.AddHours(-24) && !keep.Contains(f.Name))) f.Delete();
    }
}
