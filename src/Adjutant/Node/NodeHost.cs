using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using Adjutant.Edge;

namespace Adjutant.Node;

/// <summary>Where source uploads, images, site bundles and dumps move between the control plane and nodes.</summary>
public interface IBlobs
{
    Task Fetch(string id, string toFile, CancellationToken ct);
    Task Put(string id, string file, CancellationToken ct);
}

/// <summary>Everything a node does: reconcile, build, sample, answer one-shot tasks. Runs inside the control plane for a one-server setup.</summary>
public sealed class NodeHost : IAsyncDisposable
{
    private readonly string _dataDir;
    private readonly IBlobs _blobs;
    private readonly Builder _builder;
    private readonly Sampler _sampler;
    private readonly ConcurrentDictionary<string, (CancellationTokenSource Cts, Docker.Duplex? Shell)> _streams = new();
    private readonly CancellationTokenSource _stop = new();
    private TaskCompletionSource _cadenceChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile int _cadence = 15;
    private readonly EdgePorts _ports;

    public string DataDir => _dataDir;
    public Docker Docker { get; }
    public Runtimes Runtimes { get; } = new();
    public Reconciler Reconciler { get; }
    public Gate Gate { get; }
    public EdgeProxy? Edge { get; private set; }

    /// <summary>Set by whichever link is in use; null while disconnected.</summary>
    public Action<LinkMessage>? Out { get; set; }

    public NodeHost(string dataDir, IBlobs blobs, EdgePorts ports)
    {
        (_dataDir, _blobs, _ports) = (dataDir, blobs, ports);
        Directory.CreateDirectory(dataDir);
        Docker = new Docker();
        Reconciler = new Reconciler(Docker, Runtimes, dataDir, blobs.Fetch);
        Gate = new Gate(Runtimes, Reconciler.Wake, Certs.LoadOrCreate(Path.Combine(dataDir, "link.pfx"), "adjutant-node"));
        _builder = new Builder(Docker, dataDir, blobs.Fetch, blobs.Put);
        _sampler = new Sampler(Docker, Runtimes, dataDir);
        Reconciler.StatusChanged += () => Out?.Invoke(new Observed(Reconciler.Spec.Revision, Reconciler.Statuses));
        Reconciler.Event += e => Out?.Invoke(e);
    }

    /// <summary>Before the first request can arrive: what ran here last is what should be answered for, whoever is reachable.</summary>
    public void AttachEdge(EdgeProxy edge) { Edge = edge; Reconciler.LoadCached(); Gate.Meet(Reconciler.Spec); edge.Load(Reconciler.Spec); }

    /// <summary>The socket systemd keeps open for traffic between nodes, if it does.</summary>
    public System.Net.Sockets.SafeSocketHandle? LinkSocket { get; set; }

    /// <summary>Ends the process politely, which systemd answers by starting the new binary.</summary>
    public Action Quit { get; set; } = () => Environment.Exit(0);

    public void Start()
    {
        var ct = _stop.Token;
        Files.DeleteTree(Path.Combine(_dataDir, "tmp")); // halves of what an earlier process was working on
        Apply(Reconciler.Spec);
        _ = Supervise("reconciler", () => Reconciler.Run(ct), ct);
        _ = Supervise("sampler", () => SampleLoop(ct), ct);
        if (_ports.Link > 0) _ = Supervise("gate", () => Gate.Listen(_ports.Link, LinkSocket, ct), ct);
        _ = Supervise("housekeeping", () => HousekeepLoop(ct), ct);
    }

    private static async Task Supervise(string name, Func<Task> run, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await run(); if (!ct.IsCancellationRequested) return; }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception e) { Log.Error("node", $"{name} stopped, restarting in 5s", e); }
            try { await Task.Delay(5000, ct); } catch (OperationCanceledException) { return; }
        }
    }

    private void Apply(NodeSpec spec)
    {
        Gate.Meet(spec);
        Edge?.Load(spec);
        _ = Task.Run(async () =>
        {
            var gateway = Reconciler.Gateway;
            try { if (gateway.Length == 0) gateway = await Docker.EnsureNetwork("bridge"); } catch (Exception e) when (e is HttpRequestException or DockerException) { Log.Warn("node", $"docker is not reachable: {e.Message}"); }
            Gate.Load(spec, gateway);
        });
    }

    public async Task<NodeFacts> Facts(CancellationToken ct = default)
    {
        DkInfo info;
        try { info = await Docker.Info(ct); } catch (Exception e) when (e is HttpRequestException or SocketException) { info = new DkInfo(); Log.Error("node", "Docker is not reachable", e); }
        var disk = new DriveInfo(_dataDir);
        return new NodeFacts
        {
            Hostname = Environment.MachineName, Os = info.OperatingSystem, Arch = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "arm64" : "x64", Kernel = info.KernelVersion,
            Docker = info.ServerVersion, Version = App.Version, Cpus = Environment.ProcessorCount, MemoryMb = info.MemTotal / 1048576, DiskGb = disk.TotalSize >> 30,
            PublicIp = _ports.PublicIp ?? await OutboundIp(ct), IpGiven = _ports.PublicIp is not null, LinkFingerprint = Gate.Fingerprint, LinkPort = _ports.Link, HttpPort = _ports.Http, HttpsPort = _ports.Https,
        };
    }

    /// <summary>The address this host uses towards the internet. Connecting a UDP socket sends nothing.</summary>
    private static async Task<string> OutboundIp(CancellationToken ct)
    {
        try
        {
            using var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            await s.ConnectAsync(IPAddress.Parse("1.1.1.1"), 53, ct);
            return ((IPEndPoint)s.LocalEndPoint!).Address.ToString();
        }
        catch (SocketException) { return "127.0.0.1"; }
    }

    // ── Metrics ─────────────────────────────────────────────────────────────

    private async Task SampleLoop(CancellationToken ct)
    {
        _sampler.Sample();
        while (true)
        {
            var changed = _cadenceChanged;
            await Task.WhenAny(Task.Delay(TimeSpan.FromSeconds(_cadence), ct), changed.Task);
            ct.ThrowIfCancellationRequested();
            await _sampler.Discover(ct);
            var frame = _sampler.Sample();
            Out?.Invoke(frame);
            await Reconciler.SleepIdle(ct);
            Trim();
        }
    }

    private long _allocated, _trimmedAt;

    /// <summary>
    /// The collector only runs when something is allocated, so after a busy spell its memory would stay taken for hours.
    /// Once it is quiet, one full collection gives it back to the services on this server.
    /// </summary>
    private void Trim()
    {
        var total = GC.GetTotalAllocatedBytes();
        var quiet = total - _allocated < 4 << 20;
        _allocated = total;
        if (!quiet || total - _trimmedAt < 24 << 20) return;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        _trimmedAt = GC.GetTotalAllocatedBytes();
    }

    private async Task HousekeepLoop(CancellationToken ct)
    {
        while (true)
        {
            await Task.Delay(TimeSpan.FromHours(6), ct);
            await Prune(false, ct);
        }
    }

    private Task Prune(bool hard, CancellationToken ct) => _builder.Prune([.. Reconciler.Spec.Workloads.Select(w => w.Image)], hard, ct);

    // ── Messages from the control plane ─────────────────────────────────────

    public void Receive(LinkMessage m)
    {
        switch (m)
        {
            case Desired d: Reconciler.Accept(d.Spec); Apply(Reconciler.Spec); break;
            case Cadence c:
                if (c.Seconds == _cadence) break;
                _cadence = Math.Clamp(c.Seconds, 1, 300);
                Interlocked.Exchange(ref _cadenceChanged, new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
                break;
            case BuildRequest b: _ = Task.Run(() => Build(b)); break;
            case CancelBuild c: _builder.Cancel(c.DeploymentId); break;
            case OpenLogs l: _ = Task.Run(() => StreamLogs(l)); break;
            case OpenShell s: _ = Task.Run(() => StreamShell(s)); break;
            case ShellResize r: if (_streams.TryGetValue(r.Stream, out var sh) && sh.Shell is { } shell) _ = Docker.Resize(shell.ExecId, r.Cols, r.Rows); break;
            case StreamData d: if (_streams.TryGetValue(d.Stream, out var st) && st.Shell is { } duplex) _ = duplex.Stream.WriteAsync(d.Binary ? Convert.FromBase64String(d.Data) : Encoding.UTF8.GetBytes(d.Data)).AsTask(); break;
            case StreamEnd e: if (_streams.TryRemove(e.Stream, out var gone)) gone.Cts.Cancel(); break;
            case RunTask t: _ = Task.Run(() => Execute(t)); break;
        }
    }

    private async Task Build(BuildRequest b)
    {
        var buffer = new StringBuilder();
        var gate = new Lock();
        void Flush() { string text; lock (gate) { if (buffer.Length == 0) return; text = buffer.ToString(); buffer.Clear(); } Out?.Invoke(new BuildLog(b.DeploymentId, text)); }
        using var timer = new Timer(_ => Flush(), null, 250, 250);
        var done = await _builder.Build(b, line => { lock (gate) buffer.Append(line).Append('\n'); }, _stop.Token);
        Flush();
        // The result must survive a control-plane restart, so keep trying until a link is there to take it.
        while (Out is null && !_stop.IsCancellationRequested) await Task.Delay(1000);
        Out?.Invoke(done);
    }

    private async Task StreamLogs(OpenLogs l)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        _streams[l.Stream] = (cts, null);
        string? error = null;
        try
        {
            var containers = await Docker.List($"adj.svc={l.ServiceId}", cts.Token);
            if (containers.Length == 0) error = "No containers on this node yet.";
            var many = containers.Length > 1;
            var channel = Channel.CreateBounded<string>(new BoundedChannelOptions(4000) { FullMode = BoundedChannelFullMode.DropOldest });
            var readers = containers.Select(async c =>
            {
                var tag = !many ? "" : (c.Labels.GetValueOrDefault("com.docker.compose.service") ?? c.Names.FirstOrDefault()?.Split('-')[^1] ?? c.Id[..6]) + " | ";
                var partial = new StringBuilder();
                try
                {
                    await foreach (var chunk in Docker.Logs(c.Id, l.Tail, l.Follow, true, l.Since, cts.Token))
                    {
                        partial.Append(chunk);
                        var text = partial.ToString();
                        var cut = text.LastIndexOf('\n');
                        if (cut < 0) continue;
                        partial.Clear().Append(text, cut + 1, text.Length - cut - 1);
                        foreach (var line in text[..cut].Split('\n'))
                            if (l.Grep is null || line.Contains(l.Grep, StringComparison.OrdinalIgnoreCase)) await channel.Writer.WriteAsync(tag + line, cts.Token);
                    }
                }
                catch (DockerException) { /* container removed while reading */ }
            }).ToArray();
            _ = Task.WhenAll(readers).ContinueWith(_ => channel.Writer.TryComplete(), TaskScheduler.Default);
            // History from several containers is merged by timestamp; live lines are sent as they come.
            var batch = new List<string>();
            while (await channel.Reader.WaitToReadAsync(cts.Token))
            {
                await Task.Delay(l.Follow ? 80 : 20, cts.Token);
                batch.Clear();
                while (batch.Count < 1000 && channel.Reader.TryRead(out var line)) batch.Add(line);
                if (many) batch = [.. batch.OrderBy(x => x[(x.IndexOf(" | ", StringComparison.Ordinal) + 3)..], StringComparer.Ordinal)];
                Out?.Invoke(new StreamData(l.Stream, string.Join('\n', batch) + "\n"));
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { error = e.Message; }
        _streams.TryRemove(l.Stream, out _);
        Out?.Invoke(new StreamEnd(l.Stream, error));
    }

    private async Task StreamShell(OpenShell s)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        string? error = null;
        try
        {
            var id = await ContainerFor(s.ServiceId, s.ComposeService, cts.Token);
            await using var shell = await Docker.Shell(id, s.Cols, s.Rows, cts.Token);
            _streams[s.Stream] = (cts, shell);
            var buf = new byte[16 * 1024];
            int n;
            while ((n = await shell.Stream.ReadAsync(buf, cts.Token)) > 0) Out?.Invoke(new StreamData(s.Stream, Convert.ToBase64String(buf, 0, n), true));
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { error = e.Message; }
        _streams.TryRemove(s.Stream, out _);
        Out?.Invoke(new StreamEnd(s.Stream, error));
    }

    private async Task<string> ContainerFor(string serviceId, string? group, CancellationToken ct)
    {
        var rt = Runtimes.For(serviceId);
        if (rt.Endpoints.Length == 0 && rt.State == RunState.Asleep) await rt.Wake(Reconciler.Wake);
        var all = await Docker.List($"adj.svc={serviceId}", ct);
        var c = all.Where(c => c.State == "running" && (group is null || c.Labels.GetValueOrDefault("com.docker.compose.service") == group)).OrderBy(c => c.Names.FirstOrDefault()).FirstOrDefault();
        return c?.Id ?? throw new Refusal(group is null ? "No container of this service is running." : $"No running container for '{group}'. This stack has: {string.Join(", ", all.Select(x => x.Labels.GetValueOrDefault("com.docker.compose.service")))}.");
    }

    // ── One-shot tasks ──────────────────────────────────────────────────────

    private async Task Execute(RunTask t)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        cts.CancelAfter(TimeSpan.FromSeconds(t.TimeoutSeconds));
        var clock = Stopwatch.StartNew();
        TaskDone done;
        try
        {
            done = t.Kind switch
            {
                "exec" => await Exec(t, cts.Token),
                "backup" => await WithData(Backup(t, cts.Token)),
                "movable" => await Reconciler.Rooted(t.ServiceId!, cts.Token) is { Count: > 0 } r
                    ? new TaskDone(t.TaskId, false, $"It keeps files in {string.Join(" and ", r)} of the server itself, and those would stay behind. Use a volume or a folder next to the compose file (./…) instead", 1)
                    : new TaskDone(t.TaskId, true, string.Join('\n', (await Reconciler.DataOf(t.ServiceId!, t.Volumes, true, cts.Token)).Select(d => d.Name)), 0),
                "held" => await Reconciler.Missing(t.ServiceId!, t.Volumes, cts.Token) is { Count: > 0 } m ? new TaskDone(t.TaskId, false, string.Join(" and ", m), 3) : new TaskDone(t.TaskId, true, "", 0),
                "restore" => await WithData(Restore(t, cts.Token)),
                "traffic" => new TaskDone(t.TaskId, true, Traffic(t), 0),
                "restart" => await Restart(t, cts.Token),
                "prune" => await PruneNow(t, cts.Token),
                "purge" => await Purge(t, cts.Token),
                "export" => await _builder.ExportImage(t.Command!, t.Blob!, cts.Token) is { } err ? new TaskDone(t.TaskId, false, err, 1) : new TaskDone(t.TaskId, true, "", 0),
                "upgrade" => await Upgrade(t, cts.Token),
                "wake" => new TaskDone(t.TaskId, await Runtimes.For(t.ServiceId!).Wake(Reconciler.Wake), "", 0),
                _ => new TaskDone(t.TaskId, false, $"This node does not know the task '{t.Kind}'. It may need an upgrade.", 1),
            };
        }
        catch (OperationCanceledException) { done = new TaskDone(t.TaskId, false, $"Timed out after {t.TimeoutSeconds}s.", 124); }
        catch (Exception e) { done = new TaskDone(t.TaskId, false, e.Message, 1); }
        Out?.Invoke(done with { Seconds = clock.Elapsed.TotalSeconds });
    }

    private int _dataTasks;

    /// <summary>Counts what an upgrade should not interrupt.</summary>
    private async Task<TaskDone> WithData(Task<TaskDone> work)
    {
        Interlocked.Increment(ref _dataTasks);
        try { return await work; } finally { Interlocked.Decrement(ref _dataTasks); }
    }

    private async Task<TaskDone> Exec(RunTask t, CancellationToken ct)
    {
        var id = await ContainerFor(t.ServiceId!, t.Engine, ct);
        var (code, output) = await Docker.Exec(id, ["/bin/sh", "-c", t.Command!], ct: ct);
        return new TaskDone(t.TaskId, code == 0, Text.Tail(output, 60_000), code);
    }

    private async Task<TaskDone> Restart(RunTask t, CancellationToken ct)
    {
        if (await Reconciler.Cycle(t.ServiceId!, ct)) return new TaskDone(t.TaskId, true, "Restarted without interruption.", 0);
        foreach (var c in await Docker.List($"adj.svc={t.ServiceId}", ct))
        {
            if (c.State == "exited" && c.Labels.GetValueOrDefault("adj.oneshot") == "1") continue; // it has done its work
            // One replica at a time, so a restart of a replicated service is not an outage. And never while its files are being replaced.
            var rt = Runtimes.For(t.ServiceId!);
            await Reconciler.Alone(t.ServiceId!, async () =>
            {
                rt.Endpoints = [.. rt.Endpoints.Where(e => e.ContainerId != c.Id)];
                await Docker.Stop(c.Id, 30, ct);
                await Docker.Start(c.Id, ct);
                return true;
            }, ct);
            Reconciler.Kick(t.ServiceId!);
            for (var i = 0; i < 100 && rt.Endpoints.All(e => e.ContainerId != c.Id); i++) await Task.Delay(100, ct);
        }
        return new TaskDone(t.TaskId, true, "Restarted.", 0);
    }

    private async Task<TaskDone> PruneNow(RunTask t, CancellationToken ct)
    {
        long Used() { var d = new DriveInfo(_dataDir); return d.TotalSize - d.AvailableFreeSpace; }
        var before = Used();
        await Prune(hard: true, ct);
        return new TaskDone(t.TaskId, true, $"Freed {Text.Bytes(Math.Max(0, before - Used()))}.", 0);
    }

    /// <summary>Deletes a removed service's volumes. Only ever called with names derived from its own id.</summary>
    private async Task<TaskDone> Purge(RunTask t, CancellationToken ct)
    {
        foreach (var c in await Docker.List($"adj.svc={t.ServiceId}", ct)) { await Docker.Stop(c.Id, 10, ct); await Docker.Remove(c.Id, ct); }
        foreach (var v in t.Volumes) await Docker.RemoveVolume(Reconciler.VolumeName(t.ServiceId!, v), ct);
        var stack = Path.Combine(_dataDir, "stacks", t.ServiceId!);
        if (Directory.Exists(stack))
        {
            await Proc.Run("docker", ["compose", "-p", "adj-" + t.ServiceId!.Replace('_', '-'), "-f", "compose.json", "down", "--volumes", "--remove-orphans"], TimeSpan.FromMinutes(3), stack, Reconciler.Bare, ct: ct);
            Files.DeleteTree(stack);
        }
        return new TaskDone(t.TaskId, true, "Removed.", 0);
    }

    private string Traffic(RunTask t)
    {
        var rows = Edge?.Access.Recent(t.ServiceId!, 100, t.Command == "errors") ?? [];
        return Text.Table(["time", "status", "ms", "request"], rows.Select(r => new[] { DateTimeOffset.FromUnixTimeMilliseconds(r.At).ToString("HH:mm:ss"), r.Status.ToString(), r.Ms.ToString("0.#"), $"{r.Method} {r.Path}{(r.Woke ? "  (woke the service)" : "")}" }));
    }

    private async Task<TaskDone> Backup(RunTask t, CancellationToken ct)
    {
        var file = Path.Combine(_dataDir, "tmp", t.Blob!);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        double still = 0;
        try
        {
            if (t.Engine is not null && Engine.All.TryGetValue(t.Engine, out var engine))
            {
                var id = await ContainerFor(t.ServiceId!, null, ct);
                await using var f = new Archive.Careful(File.Create(file), Spare); // nobody knows beforehand how much a dump writes
                int code; string err;
                await using (var gz = new GZipStream(f, CompressionLevel.Fastest)) (code, err) = await Docker.Exec(id, ["/bin/sh", "-c", engine.Dump], sink: gz, ct: ct);
                if (code != 0) return new TaskDone(t.TaskId, false, $"Dump failed with code {code}: {Text.Clip(err.Trim(), 500)}", code);
            }
            else
            {
                var data = await Reconciler.DataOf(t.ServiceId!, t.Volumes, t.Whole, ct);
                if (data.Count == 0) return new TaskDone(t.TaskId, false, NothingYet, 1);
                if (!await Docker.HasImage(Tools, ct)) await Docker.Pull(Tools, null, null, ct); // now, not while the service stands still
                var need = await SizeOf(t.ServiceId!, data, ct);
                var spare = Spare();
                if (need * 2 > spare) return new TaskDone(t.TaskId, false, $"Not enough room on this server: the copy needs up to {Text.Bytes(need * 2)} and {Text.Bytes(Math.Max(0, spare))} can be used. Keep fewer backups, or send them to object storage.", 1);
                // Compressing is the slow part, so do it afterwards, when the service is running again.
                var raw = need * 3 < spare ? file + ".tar" : null;
                try
                {
                    var r = await Reconciler.Still(t.ServiceId!, false, async () =>
                    {
                        var clock = Stopwatch.StartNew();
                        var done = await Toolbox(t.ServiceId!, data, "ro", [$"{Path.GetDirectoryName(file)}:/out"], ["tar", raw is null ? "-czf" : "-cf", $"/out/{Path.GetFileName(raw ?? file)}", "-C", "/data", "."], ct);
                        still = clock.Elapsed.TotalSeconds;
                        return done;
                    }, ct);
                    if (!r.Ok) return new TaskDone(t.TaskId, false, Text.Clip(r.Err, 500), r.Code);
                    if (raw is not null)
                    {
                        await using var from = File.OpenRead(raw);
                        await using var to = new Archive.Careful(File.Create(file), Spare);
                        await using var gz = new GZipStream(to, CompressionLevel.Fastest);
                        await from.CopyToAsync(gz, 1 << 17, ct);
                    }
                }
                finally { if (raw is not null) File.Delete(raw); }
            }
            var size = new FileInfo(file).Length;
            await _blobs.Put(t.Blob!, file, ct);
            return new TaskDone(t.TaskId, true, "", 0, size, Still: still);
        }
        finally { File.Delete(file); }
    }

    private const string Tools = "alpine:3.22";
    public const string NothingYet = "It has not stored anything on this server yet.";

    private static async Task<long> Unpacked(string gz, CancellationToken ct)
    {
        await using var from = new GZipStream(File.OpenRead(gz), CompressionMode.Decompress);
        var buffer = new byte[1 << 16]; long all = 0;
        while (await from.ReadAsync(buffer, ct) is > 0 and var n) all += n;
        return all;
    }

    /// <summary>What may still be written before the disk is so full that it would hurt everything on this server.</summary>
    private long Spare() { var disk = new DriveInfo(_dataDir); return disk.AvailableFreeSpace - disk.TotalSize / 20; }

    /// <summary>
    /// Runs a command in a throwaway container that sees the data below /data, so root-owned files and any volume driver work.
    /// Whatever happens, the container is gone when this returns: the service must not start while it still writes.
    /// </summary>
    private async Task<Proc.Result> Toolbox(string serviceId, List<(string Name, string Source)> data, string mode, string[] mounts, string[] command, CancellationToken ct)
    {
        var name = Ids.New("adj-tool").Replace('_', '-');
        try
        {
            await Docker.Create(name, new DkCreate
            {
                Image = Tools, Cmd = command, Labels = new() { [Reconciler.ToolLabel] = mode, [Reconciler.ToolForLabel] = serviceId },
                HostConfig = new DkHostConfig { Binds = [.. data.Select(d => $"{d.Source}:/data/{d.Name}:{mode}"), .. mounts], NetworkMode = "none" },
            }, ct);
            await Docker.Start(name, ct);
            for (var wait = 20; ; wait = Math.Min(100, wait * 2))
            {
                var state = (await Docker.Inspect(name, ct)).State;
                if (!state.Running && state.Status != "created") { var said = await Docker.TailLogs(name, 200, ct); return new Proc.Result(state.ExitCode, said, said); }
                await Task.Delay(wait, ct);
            }
        }
        finally
        {
            using var late = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await Docker.Remove(name, late.Token);
        }
    }

    private async Task<long> SizeOf(string serviceId, List<(string Name, string Source)> data, CancellationToken ct)
    {
        var r = await Toolbox(serviceId, data, "ro", [], ["sh", "-c", "find /data -type f -exec stat -c %s {} + 2>/dev/null | awk '{ n += $1 + 1024 } END { printf \"%.0f\", n }'"], ct);
        return long.TryParse(r.Out.Trim(), out var n) ? n : 0;
    }

    private async Task<TaskDone> Restore(RunTask t, CancellationToken ct)
    {
        var file = Path.Combine(_dataDir, "tmp", "restore-" + t.TaskId);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        try
        {
            await _blobs.Fetch(t.Blob!, file, ct);
            if (t.Engine is not null && Engine.All.TryGetValue(t.Engine, out var engine) && engine.Restore.Length > 0)
            {
                var id = await ContainerFor(t.ServiceId!, null, ct);
                await using var f = File.OpenRead(file);
                await using var gz = new GZipStream(f, CompressionMode.Decompress);
                var (code, output) = await Docker.Exec(id, ["/bin/sh", "-c", engine.Restore], stdin: gz, ct: ct);
                return new TaskDone(t.TaskId, code == 0, code == 0 ? "Restored." : Text.Clip(output.Trim(), 1000), code);
            }
            var data = await Reconciler.DataOf(t.ServiceId!, t.Volumes, t.Whole, ct);
            if (data.Count == 0) return new TaskDone(t.TaskId, false, "There is nowhere to put the data yet. Deploy the service first.", 1);
            // Look at everything before touching anything: half a restore is worse than none.
            IReadOnlyList<string> roots; long bytes;
            try { (roots, bytes) = t.Engine == "redis" ? (["data"], await Unpacked(file, ct)) : await Archive.Survey(file, ct); }
            catch (Exception e) when (e is InvalidDataException or EndOfStreamException) { return new TaskDone(t.TaskId, false, $"The backup cannot be read, so nothing was changed: {e.Message}", 1); }
            if (roots.Count == 0) return new TaskDone(t.TaskId, false, "The backup is empty, so nothing was changed.", 1);
            var homeless = roots.Where(r => data.All(d => d.Name != r)).Select(r => r.StartsWith('~') ? $"the folder ./{r[1..]}" : $"the volume '{r}'").ToList();
            var known = roots.Where(r => data.Any(d => d.Name == r)).ToList();
            // A move brings everything that lies around, also volumes which an earlier version of the stack used. Those stay behind.
            if (homeless.Count > 0 && !t.Whole) return new TaskDone(t.TaskId, false, $"The backup holds {string.Join(" and ", homeless)}, which this service does not have any more, so nothing was changed. Add it again and deploy, then restore.", 1);
            var behind = homeless.Count > 0 ? $"Left behind, because it is not used any more: {string.Join(" and ", homeless)}." : "";
            if (known.Count == 0) return new TaskDone(t.TaskId, true, behind, 0);
            if (!await Docker.HasImage(Tools, ct)) await Docker.Pull(Tools, null, null, ct);
            var filled = data.Where(d => roots.Contains(d.Name)).ToList(); // what the backup does not know stays as it is
            var room = Spare() + await SizeOf(t.ServiceId!, filled, ct);
            if (bytes > room) return new TaskDone(t.TaskId, false, $"Not enough room on this server, so nothing was changed: the backup unpacks to {Text.Bytes(bytes)} and {Text.Bytes(Math.Max(0, room))} can be used.", 1);
            var script = t.Engine == "redis" ? "rm -rf /data/data/* && gunzip -c /in.gz > /data/data/dump.rdb" : "for d in /data/*; do find \"$d\" -mindepth 1 -delete || exit 1; done; tar -xzf /in.gz -C /data \"$@\"";
            // From here on only its own limit ends it. If the agent stops, the container goes on and the next agent waits for it.
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(t.TimeoutSeconds));
            var r = await Reconciler.Still(t.ServiceId!, true, () => Toolbox(t.ServiceId!, filled, "rw", [$"{file}:/in.gz:ro"], ["sh", "-c", script, "sh", .. homeless.Count > 0 ? known.Select(k => "./" + k) : []], limit.Token), ct);
            return new TaskDone(t.TaskId, r.Ok, r.Ok ? t.Whole ? behind : "Restored." : Text.Clip(r.Err, 1000), r.Code);
        }
        finally { File.Delete(file); }
    }

    // ── Self-upgrade ────────────────────────────────────────────────────────

    private async Task<TaskDone> Upgrade(RunTask t, CancellationToken ct)
    {
        await Replace(t.Blob!, t.Command!, ct);
        for (var i = 0; Volatile.Read(ref _dataTasks) > 0 && i < 480; i++) await Task.Delay(1000, ct); // let a backup or restore finish
        // The answer has to be on its way before this process ends.
        _ = Task.Delay(500, CancellationToken.None).ContinueWith(_ => Quit(), TaskScheduler.Default);
        return new TaskDone(t.TaskId, true, "The new version is in place.", 0);
    }

    private async Task Replace(string blob, string sha256, CancellationToken ct)
    {
        var target = Environment.ProcessPath!;
        var tmp = target + ".new";
        try
        {
            await _blobs.Fetch(blob, tmp, ct);
            await using (var f = File.OpenRead(tmp))
                if (!Secrets.Same(Convert.ToHexStringLower(await SHA256.HashDataAsync(f, ct)), sha256)) throw new InvalidDataException("checksum does not match");
            File.SetUnixFileMode(tmp, (UnixFileMode)Convert.ToInt32("755", 8));
            var check = await Proc.Run(tmp, ["version"], TimeSpan.FromSeconds(10));
            if (!check.Ok) throw new InvalidDataException("the new binary does not run on this machine");
            File.Copy(target, target + ".old", true);
            File.Move(tmp, target, true);
            Log.Info("node", "upgraded, restarting. systemd holds the ports meanwhile, so connections queue instead of failing");
        }
        finally { File.Delete(tmp); }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        for (var i = 0; Volatile.Read(ref _dataTasks) > 0 && i < 100; i++) await Task.Delay(100); // a copy lets go of what it froze; a restore goes on without us if it must
        foreach (var s in _streams.Values) s.Cts.Cancel();
        Gate.Dispose();
        _sampler.Dispose();
        Docker.Dispose();
    }
}

public sealed record EdgePorts(int Http, int Https, int Link, string? PublicIp = null);
