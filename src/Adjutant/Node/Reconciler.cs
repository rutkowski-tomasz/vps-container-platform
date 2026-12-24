using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace Adjutant.Node;

/// <summary>
/// Drives this node's containers towards the desired spec. Triggered by a new spec, a Docker event or a
/// slow safety pass, never by polling. The spec is cached on disk, so a reboot or an unreachable control
/// plane changes nothing about what runs here.
/// </summary>
public sealed class Reconciler(Docker docker, Runtimes runtimes, string dataDir, Func<string, string, CancellationToken, Task> fetchBlob)
{
    private const string SvcLabel = "adj.svc", HashLabel = "adj.hash", DepLabel = "adj.dep", PortLabel = "adj.port", GroupLabel = "adj.group";
    private readonly string _specPath = Path.Combine(dataDir, "desired.json");
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new();
    private readonly ConcurrentDictionary<string, WorkloadStatus> _status = new();
    private readonly ConcurrentDictionary<string, string> _failed = new();   // service → spec hash that failed to start
    private readonly ConcurrentDictionary<string, (int Tries, DateTime Next)> _retry = new();
    private readonly ConcurrentDictionary<string, List<DateTime>> _crashes = new();
    private readonly Channel<string> _wake = Channel.CreateUnbounded<string>(new() { SingleReader = true });
    private readonly SemaphoreSlim _parallel = new(4);
    private static readonly HttpClient Probe = new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.Zero, ConnectTimeout = TimeSpan.FromSeconds(2) }) { Timeout = TimeSpan.FromSeconds(5) };

    public NodeSpec Spec { get; private set; } = new();
    public string Gateway { get; private set; } = "";
    public event Action? StatusChanged;
    public event Action<NodeEvent>? Event;

    public IReadOnlyList<WorkloadStatus> Statuses => [.. Spec.Workloads.Select(w => _status.GetValueOrDefault(w.ServiceId)).OfType<WorkloadStatus>()];

    public void LoadCached()
    {
        if (!File.Exists(_specPath)) return;
        try { Spec = JsonSerializer.Deserialize(File.ReadAllText(_specPath), J.Wire.NodeSpec) ?? new(); Kick(); }
        catch (JsonException e) { Log.Error("node", "cached spec is unreadable, waiting for the control plane", e); }
    }

    /// <summary>The link delivers in order, so the last plan heard is the one that counts, whatever number a restarted control plane gives it.</summary>
    public void Accept(NodeSpec spec)
    {
        if (spec.Keep.Count > 0)
            spec = spec with
            {
                Workloads = [.. spec.Workloads, .. Spec.Workloads.Where(w => spec.Keep.Contains(w.ServiceId) && spec.Workloads.All(x => x.ServiceId != w.ServiceId))],
                Gates = [.. spec.Gates, .. Spec.Gates.Where(g => spec.Gates.All(x => x.ListenPort != g.ListenPort))], // they may use these
            };
        Spec = spec;
        Files.WritePrivate(_specPath, J.Write(spec, J.Wire.NodeSpec)); // holds env and certificates
        Kick();
    }

    public void Kick(string serviceId = "") => _wake.Writer.TryWrite(serviceId);

    public async Task Run(CancellationToken ct)
    {
        _ = Task.Run(() => WatchEvents(ct), ct);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(60));
        _ = Task.Run(async () => { try { while (await timer.WaitForNextTickAsync(ct)) Kick(); } catch (OperationCanceledException) { } }, ct);
        while (await _wake.Reader.WaitToReadAsync(ct))
        {
            var ids = new HashSet<string>();
            while (_wake.Reader.TryRead(out var id)) ids.Add(id);
            try { await Pass(ids.Contains("") ? null : ids, ct); }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                Log.Error("node", "reconcile pass failed, retrying in 5s", e);
                _ = Task.Delay(5000, ct).ContinueWith(_ => Kick(), ct, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
            }
        }
    }

    private async Task Pass(HashSet<string>? only, CancellationToken ct)
    {
        if (!_ready.Task.IsCompleted) { await TakeOver(ct); _ready.TrySetResult(); }
        var spec = Spec;
        if (Gateway.Length == 0) Gateway = await docker.EnsureNetwork("bridge", ct);
        var containers = (await docker.List(SvcLabel, ct)).ToLookup(c => c.Labels[SvcLabel]);
        var wanted = spec.Workloads.ToDictionary(w => w.ServiceId);

        var jobs = new List<Task>();
        foreach (var w in spec.Workloads)
        {
            if (only is not null && !only.Contains(w.ServiceId)) continue;
            // A long rollout of one service must not hold up the others, nor block this loop.
            jobs.Add(Guarded(w, ct));
        }
        if (only is null && spec.NodeId.Length > 0)
        {
            foreach (var orphan in containers.Where(g => !wanted.ContainsKey(g.Key)))
            {
                jobs.Add(Leave(orphan.Key, [.. orphan], ct));
            }
            foreach (var rt in runtimes.All.Where(r => !wanted.ContainsKey(r.Id) && !containers.Contains(r.Id)).ToList()) { runtimes.Drop(rt.Id); _status.TryRemove(rt.Id, out _); Files.DeleteTree(Path.Combine(dataDir, "sites", rt.Id)); }
        }
        _ = Task.WhenAll(jobs).ContinueWith(_ => StatusChanged?.Invoke(), TaskScheduler.Default);
    }

    /// <summary>Lets a service go that is no longer wanted here, after its last requests.</summary>
    private async Task Leave(string id, DkContainer[] containers, CancellationToken ct)
    {
        var gate = _locks.GetOrAdd(id, _ => new(1, 1));
        if (!await gate.WaitAsync(0, ct)) { await gate.WaitAsync(ct); gate.Release(); Kick(); return; }
        try
        {
            if (Spec.Workloads.Any(w => w.ServiceId == id)) return;
            var rt = runtimes.For(id);
            var before = rt.Endpoints;
            rt.Endpoints = [];
            await Task.WhenAll(containers.Select(c => Retire(before, c, ct)));
            runtimes.Drop(id); _status.TryRemove(id, out _); _failed.TryRemove(id, out _);
            Files.DeleteTree(Path.Combine(dataDir, "sites", id));
            Log.Info("node", $"removed {containers[0].Labels.GetValueOrDefault("adj.name", id)}, no longer wanted here");
        }
        catch (Exception e) when (e is DockerException or HttpRequestException) { Log.Warn("node", $"could not remove {id} yet: {e.Message}"); }
        finally { gate.Release(); }
    }

    private async Task Guarded(Workload w, CancellationToken ct)
    {
        var gate = _locks.GetOrAdd(w.ServiceId, _ => new(1, 1));
        if (!await gate.WaitAsync(0, ct))
        {
            // Busy with an earlier spec: look again when it finishes.
            await gate.WaitAsync(ct);
            gate.Release();
            Kick(w.ServiceId);
            return;
        }
        await _parallel.WaitAsync(ct);
        try
        {
            var before = _status.GetValueOrDefault(w.ServiceId);
            var after = w.Kind switch
            {
                ServiceKind.Static => await ApplyStatic(w, ct),
                ServiceKind.Compose => await ApplyCompose(w, ct),
                _ => await ApplyContainers(w, ct),
            };
            var rt = runtimes.For(w.ServiceId);
            rt.State = after.State;
            rt.Serving = after.Serving;
            rt.SleepAfterSeconds = w.Stopped ? 0 : w.SleepAfterSeconds;
            _status[w.ServiceId] = after;
            if (after != before) StatusChanged?.Invoke();
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Log.Error("node", $"{w.Project}/{w.Name}", e);
            _status[w.ServiceId] = Status(w, RunState.Failed, 0, error: e.Message, serving: runtimes.Find(w.ServiceId)?.Serving);
            StatusChanged?.Invoke();
            _ = Task.Delay(15_000, ct).ContinueWith(_ => Kick(w.ServiceId), TaskScheduler.Default);
        }
        finally { _parallel.Release(); gate.Release(); }
    }

    private static WorkloadStatus Status(Workload w, RunState s, int running, string? error = null, string? logs = null, string? serving = null, int restarts = 0) =>
        new() { ServiceId = w.ServiceId, DeploymentId = w.DeploymentId, State = s, Running = running, Error = error, Logs = logs, Serving = serving, Restarts = restarts };

    /// <summary>Everything that requires new containers when it changes. Replica count and sleep policy do not.</summary>
    public static string HashOf(Workload w)
    {
        var sb = new StringBuilder();
        void Add(string? s) => sb.Append(s).Append('\u001f');
        Add(w.ServiceId); // names derive from this hash; a service recreated under the same name must not collide with the old one
        Add(w.Image); Add(w.Port?.ToString()); Add(w.Compose); Add(w.Project); Add(w.Name); Add(w.MemoryMb.ToString()); Add(w.Cpu.ToString("0.###"));
        foreach (var c in w.Command) Add(c);
        Add("|");
        foreach (var e in w.Env.Order(StringComparer.Ordinal)) Add(e);
        foreach (var v in w.Volumes) Add($"{v.Name}:{v.MountPath}");
        foreach (var p in w.Ports) Add($"{p.Host}:{p.Container}/{p.Protocol}");
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())))[..16];
    }

    // ── Ordinary services and databases ─────────────────────────────────────

    private async Task<WorkloadStatus> ApplyContainers(Workload w, CancellationToken ct)
    {
        var rt = runtimes.For(w.ServiceId);
        var hash = HashOf(w);
        var mine = await docker.List($"{SvcLabel}={w.ServiceId}", ct);
        var current = mine.Where(c => c.Labels.GetValueOrDefault(HashLabel) == hash).OrderBy(c => c.Names.FirstOrDefault(), StringComparer.Ordinal).ToList();
        var old = mine.Where(c => c.Labels.GetValueOrDefault(HashLabel) != hash).ToList();

        if (w.Stopped)
        {
            rt.Endpoints = [];
            foreach (var c in mine.Where(c => c.State == "running")) await docker.Stop(c.Id, 15, ct);
            if (w.Prepare) { Forgive(w.ServiceId); await EnsureImage(w, ct); }
            return Status(w, RunState.Stopped, 0);
        }

        // Asleep on purpose (or after a reboot): present, stopped, and allowed to sleep. The edge wakes it.
        if (w.SleepAfterSeconds > 0 && current.Count > 0 && old.Count == 0 && current.All(c => c.State is "exited" or "created") && (rt.State == RunState.Asleep || rt.State == RunState.Pending))
        {
            rt.Endpoints = [];
            return Status(w, RunState.Asleep, 0, serving: w.DeploymentId);
        }

        if (_failed.TryGetValue(w.ServiceId, out var bad) && bad == hash && old.Any(c => c.State == "running"))
        {
            var up = await Publish(w, old, ct);
            // The control plane has already fallen back to the release that is running: nothing is wrong any more.
            if (old.Any(c => c.State == "running" && c.Labels.GetValueOrDefault(DepLabel) == w.DeploymentId)) return Status(w, RunState.Running, up, serving: w.DeploymentId);
            return _status.GetValueOrDefault(w.ServiceId) ?? Status(w, RunState.Failed, 0);
        }

        // A first release that never came up has nothing to fall back to: retry, but ever more slowly.
        if (bad == hash && _retry.TryGetValue(w.ServiceId, out var retry) && retry.Next > DateTime.UtcNow && _status.TryGetValue(w.ServiceId, out var last)) return last;

        var running = current.Where(c => c.State == "running").ToList();
        if (running.Count >= w.Replicas && old.Count == 0)
        {
            var live0 = await Publish(w, running, ct);
            // Too many: after scaling down, or because a restart was cut short. Keep healthy ones, whichever they are.
            if (running.Count > w.Replicas && live0 >= w.Replicas)
            {
                var had = rt.Endpoints;
                var keep = had.Take(w.Replicas).ToArray();
                rt.Endpoints = keep;
                live0 = keep.Length;
                foreach (var extra in running.Where(c => keep.All(k => k.ContainerId != c.Id))) await Retire(had, extra, ct);
            }
            foreach (var dead in current.Except(running)) await docker.Remove(dead.Id, ct);
            return live0 == w.Replicas ? Status(w, RunState.Running, live0, serving: w.DeploymentId, restarts: CrashCount(w.ServiceId)) : Status(w, live0 > 0 ? RunState.Degraded : RunState.Starting, live0, serving: w.DeploymentId, restarts: CrashCount(w.ServiceId));
        }

        // ── Roll out ────────────────────────────────────────────────────────
        await EnsureImage(w, ct);
        await docker.EnsureNetwork(NetworkOf(w.Project), ct);
        if (rt.State is not RunState.Running) rt.State = RunState.Starting;

        // Two containers must not share a data directory or a host port, so those releases swap instead of overlap.
        var exclusive = w.Volumes.Count > 0 || w.Ports.Count > 0;
        var stoppedOld = new List<DkContainer>();
        if (exclusive) foreach (var c in old)
            {
                stoppedOld.Add(c); // also ones a rollout that was cut short had stopped already
                if (c.State != "running") continue;
                rt.Endpoints = [.. rt.Endpoints.Where(e => e.ContainerId != c.Id)];
                await docker.Stop(c.Id, 30, ct);
            }
        // This process just started and finds a rollout half done: the previous release goes on serving meanwhile.
        else if (rt.Endpoints.Length == 0) await Publish(w, old, ct, proven: true);

        var fresh = new List<string>();
        try
        {
            for (var i = 0; i < w.Replicas; i++)
            {
                var name = $"adj-{w.Project}-{w.Name}-{hash[..6]}-{i}";
                var existing = current.FirstOrDefault(c => c.Names.Contains("/" + name));
                if (existing?.State == "running") continue;
                if (existing is not null) { await docker.Remove(existing.Id, ct); }
                fresh.Add(await StartContainer(w, hash, name, ct));
            }
            var serving = rt.Endpoints.Select(e => e.ContainerId).ToHashSet();
            foreach (var id in fresh.Concat(current.Where(c => c.State == "running" && !serving.Contains(c.Id)).Select(c => c.Id)).ToList()) { if (!fresh.Contains(id)) fresh.Add(id); await WaitHealthy(w, id, ct); }
        }
        catch (Exception e) when (e is RolloutFailed or DockerException)
        {
            var logs = fresh.Count > 0 ? await docker.TailLogs(fresh[^1], 80, ct) : "";
            foreach (var id in fresh) { await docker.Remove(id, ct); }
            _failed[w.ServiceId] = hash;
            var tries = bad == hash ? _retry.GetValueOrDefault(w.ServiceId).Tries + 1 : 1;
            _retry[w.ServiceId] = (tries, DateTime.UtcNow.AddMinutes(Math.Min(60, 2 << Math.Min(tries, 5))));
            foreach (var c in stoppedOld) await docker.Start(c.Id, ct);
            var serving = old.Count > 0 ? old[0].Labels.GetValueOrDefault(DepLabel) : null;
            if (old.Count > 0) await Publish(w, [.. await Refresh(w.ServiceId, c => c.Labels.GetValueOrDefault(HashLabel) != hash, ct)], ct);
            Log.Warn("node", $"{w.Project}/{w.Name}: release rejected, {(serving is null ? "nothing to fall back to" : "previous release keeps serving")}: {e.Message}");
            return Status(w, RunState.Failed, rt.Endpoints.Length, e.Message, logs, serving);
        }

        _failed.TryRemove(w.ServiceId, out _);
        _retry.TryRemove(w.ServiceId, out _);
        var now = await Refresh(w.ServiceId, c => c.Labels.GetValueOrDefault(HashLabel) == hash, ct);
        var before = rt.Endpoints;
        var live = await Publish(w, now, ct); // traffic moves here, before anything old is touched
        foreach (var c in old) await Retire(before, c, ct);
        foreach (var extra in current.Where(c => now.All(n => n.Id != c.Id))) await docker.Remove(extra.Id, ct);
        Log.Info("node", $"{w.Project}/{w.Name}: {w.DeploymentId} live with {Text.Plural(live, "replica")}");
        return Status(w, live >= w.Replicas ? RunState.Running : RunState.Degraded, live, serving: w.DeploymentId);
    }

    private async Task<DkContainer[]> Refresh(string serviceId, Func<DkContainer, bool> which, CancellationToken ct) =>
        [.. (await docker.List($"{SvcLabel}={serviceId}", ct)).Where(which)];

    private static string NetworkOf(string project) => $"adj-{project}";

    private async Task EnsureImage(Workload w, CancellationToken ct)
    {
        if (await docker.HasImage(w.Image, ct)) return;
        if (w.ImageBlob is { } blob)
        {
            var tmp = Path.Combine(dataDir, "tmp", $"{w.DeploymentId}.tar.gz");
            Directory.CreateDirectory(Path.GetDirectoryName(tmp)!);
            try
            {
                await fetchBlob(blob, tmp, ct);
                await using var f = File.OpenRead(tmp);
                await docker.Load(f, ct); // Docker detects gzip itself
            }
            finally { File.Delete(tmp); }
            return;
        }
        var host = Docker.RegistryOf(w.Image);
        await docker.Pull(w.Image, Spec.Registries.FirstOrDefault(r => r.Host == host), null, ct);
    }

    private async Task<string> StartContainer(Workload w, string hash, string name, CancellationToken ct)
    {
        using var empty = JsonDocument.Parse("{}");
        var obj = empty.RootElement.Clone();
        var env = new List<string>(w.Env);
        if (w.Port is > 0 and { } port && !env.Any(e => e.StartsWith("PORT=", StringComparison.Ordinal))) env.Add($"PORT={port}");
        var id = await docker.Create(name, new DkCreate
        {
            Image = w.Image,
            Hostname = w.Name,
            Cmd = w.Command.Count > 0 ? [.. w.Command] : null,
            Env = env,
            Labels = new() { [SvcLabel] = w.ServiceId, [HashLabel] = hash, [DepLabel] = w.DeploymentId, ["adj.name"] = $"{w.Project}/{w.Name}", [PortLabel] = w.Port?.ToString() ?? "" },
            ExposedPorts = w.Ports.Count == 0 ? null : w.Ports.ToDictionary(p => $"{p.Container}/{p.Protocol}", _ => obj),
            StopTimeout = 30,
            HostConfig = new DkHostConfig
            {
                NetworkMode = NetworkOf(w.Project),
                Binds = w.Volumes.Count == 0 ? null : [.. w.Volumes.Select(v => $"{(v.Name.StartsWith('/') ? v.Name : VolumeName(w.ServiceId, v.Name))}:{v.MountPath}")],
                PortBindings = w.Ports.Count == 0 ? null : w.Ports.ToDictionary(p => $"{p.Container}/{p.Protocol}", p => new[] { new DkBinding { HostPort = p.Host.ToString() } }),
                RestartPolicy = new DkRestart(),
                Memory = w.MemoryMb * 1024L * 1024,
                MemorySwap = w.MemoryMb * 1024L * 1024 * 2,
                NanoCpus = (long)(Math.Min(w.Cpu, Environment.ProcessorCount) * 1_000_000_000),
                PidsLimit = 2048,
                SecurityOpt = ["no-new-privileges"],
                CapDrop = ["NET_RAW", "MKNOD", "AUDIT_WRITE"],
                ExtraHosts = [$"host.adj.internal:{(Gateway.Length > 0 ? Gateway : "host-gateway")}"],
                LogConfig = new DkLogConfig { Config = new() { ["max-size"] = "10m", ["max-file"] = "3" } },
                Init = true,
                ShmSize = w.Kind == ServiceKind.Database ? Math.Max(64, w.MemoryMb / 4) * 1024L * 1024 : 0,
            },
            NetworkingConfig = new DkNetworkingConfig { EndpointsConfig = new() { [NetworkOf(w.Project)] = new DkEndpointConfig { Aliases = [w.Name] } } },
        }, ct);
        await docker.Start(id, ct);
        return id;
    }

    public static string VolumeName(string serviceId, string name) => $"{serviceId}-{name}".Replace('_', '-');

    private sealed class RolloutFailed(string message) : Exception(message);

    /// <summary>Probes from the outside, so images need no curl. Polls fast at first: most services are up in under a second.</summary>
    private async Task WaitHealthy(Workload w, string id, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        var grace = TimeSpan.FromSeconds(Math.Clamp(w.Health.GraceSeconds, 5, 900));
        var delay = 40;
        string last = "no answer yet";
        while (true)
        {
            var c = await docker.Inspect(id, ct);
            if (c.State.OOMKilled) throw new RolloutFailed($"The container ran out of memory (limit {w.MemoryMb} MB). Raise memoryMb.");
            if (!c.State.Running && c.State.Status is "exited" or "dead" || c.RestartCount >= 2)
                throw new RolloutFailed($"The container exited with code {c.State.ExitCode} before it was ready.");
            if (c.State.Running)
            {
                var (ok, why) = await CheckOnce(w, c, clock.Elapsed, ct);
                if (ok) return;
                last = why;
            }
            if (clock.Elapsed > grace) throw new RolloutFailed($"Not healthy after {grace.TotalSeconds:0}s: {last}");
            await Task.Delay(delay, ct);
            delay = Math.Min(1000, delay * 3 / 2);
        }
    }

    private async Task<(bool Ok, string Why)> CheckOnce(Workload w, DkInspect c, TimeSpan up, CancellationToken ct)
    {
        if (w.HealthCommand is { Length: > 0 } cmd)
        {
            int code; string output;
            try { (code, output) = await docker.Exec(c.Id, ["/bin/sh", "-c", cmd], ct: ct); }
            catch (DockerException) { return (false, "the container is restarting"); }
            return (code == 0, $"'{cmd}' exited {code}: {Text.Clip(output.Trim(), 200)}");
        }
        var ip = c.NetworkSettings?.Networks?.Values.Select(n => n.IPAddress).FirstOrDefault(a => !string.IsNullOrEmpty(a));
        var port = PortOf(w, c);
        if (port is null) return (up > TimeSpan.FromSeconds(3), "waiting for the process to settle");
        if (ip is null) return (false, "container has no address");
        try
        {
            if (w.Health.Path is { Length: > 0 } path)
            {
                using var res = await Probe.GetAsync($"http://{ip}:{port}{(path.StartsWith('/') ? path : "/" + path)}", HttpCompletionOption.ResponseHeadersRead, ct);
                return ((int)res.StatusCode < 400, $"GET {path} on port {port} answered {(int)res.StatusCode}");
            }
            using var s = new TcpClient();
            await s.ConnectAsync(ip, port.Value, ct).AsTask().WaitAsync(TimeSpan.FromSeconds(2), ct);
            return (true, "");
        }
        catch (Exception e) when (e is SocketException or HttpRequestException or TimeoutException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return (false, $"nothing listens on port {port}. If the app uses another port, set it on the service");
        }
    }

    private static int? PortOf(Workload w, DkInspect? c)
    {
        if (w.Port is { } p) return p > 0 ? p : null; // 0: it listens nowhere, whatever its image says
        return c?.Config?.ExposedPorts?.Keys.Where(k => k.EndsWith("/tcp", StringComparison.Ordinal)).Select(k => int.Parse(k.Split('/')[0])).Order().Cast<int?>().FirstOrDefault();
    }

    /// <summary>Points the edge at these containers. Known healthy ones keep their counters.</summary>
    /// <param name="proven">Skip the check: these served before, and the check at hand belongs to a newer release.</param>
    private async Task<int> Publish(Workload w, IReadOnlyCollection<DkContainer> containers, CancellationToken ct, bool proven = false)
    {
        var rt = runtimes.For(w.ServiceId);
        var known = rt.Endpoints;
        var next = new List<Backend>();
        foreach (var c in containers.Where(c => c.State == "running"))
        {
            var keep = known.FirstOrDefault(e => e.ContainerId == c.Id && e.Address == c.Address);
            if (keep is not null) { next.Add(keep); continue; }
            var info = await docker.Inspect(c.Id, ct);
            var ip = info.NetworkSettings?.Networks?.Values.Select(n => n.IPAddress).FirstOrDefault(a => !string.IsNullOrEmpty(a));
            if (ip is null) continue;
            var ok = proven || (await CheckOnce(w, info, TimeSpan.FromHours(1), ct)).Ok;
            if (ok) next.Add(new Backend(c.Id, null, ip, int.TryParse(c.Labels.GetValueOrDefault(PortLabel), out var own) ? own : PortOf(w, info) ?? 0));
            else _ = Task.Delay(2000, ct).ContinueWith(_ => Kick(w.ServiceId), TaskScheduler.Default); // restarting: look again shortly
        }
        rt.Endpoints = [.. next];
        return next.Count;
    }

    /// <summary>Called once traffic no longer goes here: give what is in flight up to ten seconds, then SIGTERM.</summary>
    private async Task Retire(Backend[] before, DkContainer c, CancellationToken ct)
    {
        if (before.FirstOrDefault(e => e.ContainerId == c.Id) is { } ep)
            for (var i = 0; ep.Busy && i < 100; i++) await Task.Delay(100, ct);
        if (c.State == "running") await docker.Stop(c.Id, 30, ct);
        await docker.Remove(c.Id, ct);
    }

    /// <summary>
    /// Restarts by replacement: a fresh container takes over before the old one stops. Returns false when that is not
    /// possible because the service owns a volume or a host port.
    /// </summary>
    public async Task<bool> Cycle(string serviceId, CancellationToken ct)
    {
        if (Spec.Workloads.FirstOrDefault(w => w.ServiceId == serviceId) is not { Kind: ServiceKind.App, Volumes.Count: 0, Ports.Count: 0, Stopped: false } w) return false;
        var gate = _locks.GetOrAdd(serviceId, _ => new(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var hash = HashOf(w);
            var running = await Refresh(serviceId, c => c.State == "running" && c.Labels.GetValueOrDefault(HashLabel) == hash, ct);
            if (running.Length == 0) return false;
            foreach (var old in running)
            {
                var name = old.Names[0].TrimStart('/');
                await docker.Rename(old.Id, name + "-old", ct);
                string? id = null;
                try { id = await StartContainer(w, hash, name, ct); await WaitHealthy(w, id, ct); }
                catch (Exception e) when (e is RolloutFailed or DockerException)
                {
                    if (id is not null) await docker.Remove(id, ct);
                    await docker.Rename(old.Id, name, ct);
                    throw new Refusal($"The fresh container did not become healthy, so the running one stays: {e.Message}");
                }
                var before = runtimes.For(serviceId).Endpoints;
                await Publish(w, await Refresh(serviceId, c => c.Id != old.Id && c.State == "running" && c.Labels.GetValueOrDefault(HashLabel) == hash, ct), ct);
                await Retire(before, old, ct);
            }
            return true;
        }
        finally { gate.Release(); }
    }

    // ── Static sites: files on disk, no container ───────────────────────────

    public string SiteDir(string serviceId, string bundle) => Path.Combine(dataDir, "sites", serviceId, bundle.Replace('/', '_'));

    private async Task<WorkloadStatus> ApplyStatic(Workload w, CancellationToken ct)
    {
        if (w.Site is null) return Status(w, RunState.Pending, 0);
        if (w.Stopped) return Status(w, RunState.Stopped, 0);
        var dir = SiteDir(w.ServiceId, w.Site);
        if (!Directory.Exists(dir))
        {
            var tmp = Path.Combine(dataDir, "tmp", $"{w.DeploymentId}.site.tar.gz");
            Directory.CreateDirectory(Path.GetDirectoryName(tmp)!);
            var staging = dir + ".partial";
            Files.DeleteTree(staging);
            Directory.CreateDirectory(staging);
            try
            {
                await fetchBlob(w.Site, tmp, ct);
                await Archive.Unpack(tmp, staging, ct);
                Files.CutLinks(staging);
                Edge.StaticSite.Precompress(staging);
                Directory.Move(staging, dir);
            }
            finally { File.Delete(tmp); Files.DeleteTree(staging); }
        }
        runtimes.For(w.ServiceId).Serving = w.DeploymentId;
        var keep = Directory.GetDirectories(Path.Combine(dataDir, "sites", w.ServiceId)).OrderByDescending(Directory.GetCreationTimeUtc).Skip(3).Where(d => d != dir);
        foreach (var d in keep) Files.DeleteTree(d);
        return Status(w, RunState.Running, 1, serving: w.DeploymentId);
    }

    // ── Compose stacks ──────────────────────────────────────────────────────

    private string StackDir(string serviceId) => Path.Combine(dataDir, "stacks", serviceId);
    private static string StackName(string serviceId) => "adj-" + serviceId.Replace('_', '-');

    /// <summary>Compose fills ${NAME} from its own environment first, so ours must not be there to be read.</summary>
    internal static readonly IReadOnlyDictionary<string, string> Bare = Environment.GetEnvironmentVariables().Keys.Cast<string>()
        .Where(k => k is not ("PATH" or "HOME" or "HTTP_PROXY" or "HTTPS_PROXY" or "NO_PROXY" or "http_proxy" or "https_proxy" or "no_proxy") && !k.StartsWith("DOCKER_", StringComparison.Ordinal)).ToDictionary(k => k, _ => "");

    /// <summary>A stack may have a HOME or PATH variable of its own, and means that one.</summary>
    internal static IReadOnlyDictionary<string, string> EnvironmentFor(string? stack)
    {
        if (stack is null) return Bare;
        using var doc = System.Text.Json.JsonDocument.Parse(stack);
        if (!doc.RootElement.TryGetProperty("env", out var env)) return Bare;
        var all = new Dictionary<string, string>(Bare);
        foreach (var p in env.EnumerateObject()) all[p.Name] = "";
        return all;
    }

    private async Task<Proc.Result> Compose(Workload w, IEnumerable<string> args, TimeSpan timeout, CancellationToken ct) =>
        await Proc.Run("docker", ["compose", "-p", StackName(w.ServiceId), "-f", "compose.json", "--env-file", ".env", .. args], timeout, StackDir(w.ServiceId), EnvironmentFor(w.Compose), ct: ct);

    /// <summary>Compose prints warnings about every unset variable before the one line that matters.</summary>
    private static string Complaint(string output)
    {
        var lines = output.Split('\n').Where(l => l.Trim().Length > 0 && !l.Contains("level=warning", StringComparison.Ordinal)).ToList();
        return (lines.Count > 0 ? string.Join('\n', lines) : output).Trim();
    }

    private async Task<WorkloadStatus> ApplyCompose(Workload w, CancellationToken ct)
    {
        var rt = runtimes.For(w.ServiceId);
        var hash = HashOf(w);
        var mine = await docker.List($"{SvcLabel}={w.ServiceId}", ct);
        if (w.Stopped)
        {
            rt.Endpoints = [];
            await StopStack(w.ServiceId, mine, 15, ct);
            if (w.Prepare && _status.GetValueOrDefault(w.ServiceId) is not { State: RunState.Stopped }) { Forgive(w.ServiceId); await PrepareStack(w, ct); }
            return Status(w, RunState.Stopped, 0);
        }
        var dir = StackDir(w.ServiceId);
        var applied = Path.Combine(dir, "applied");
        var known = File.Exists(applied) ? File.ReadAllText(applied) : "";
        if (known == hash && mine.Length > 0 && w.SleepAfterSeconds > 0 && mine.All(c => c.State != "running") && rt.State is RunState.Asleep or RunState.Pending)
        {
            rt.Endpoints = [];
            return Status(w, RunState.Asleep, 0, serving: w.DeploymentId);
        }
        if (known != hash || mine.Length == 0)
        {
            if (_failed.GetValueOrDefault(w.ServiceId) == hash && _status.TryGetValue(w.ServiceId, out var was) && was.State == RunState.Failed) return was;
            Directory.CreateDirectory(dir);
            await docker.EnsureNetwork(NetworkOf(w.Project), ct);
            StackFiles.Write(w.Compose!, dir);
            // Pull first: the running stack stays up during the slow part.
            var pull = await Compose(w, ["pull", "--quiet", "--ignore-buildable"], TimeSpan.FromMinutes(20), ct);
            // A registry that is down is no reason to refuse images that are already here.
            var up = await Compose(w, ["up", "-d", "--remove-orphans", "--wait-timeout", w.Health.GraceSeconds.ToString(), .. pull.Ok ? Array.Empty<string>() : ["--pull", "never"]], TimeSpan.FromMinutes(10), ct);
            if (!up.Ok && !pull.Ok) up = pull;
            if (!up.Ok)
            {
                _failed[w.ServiceId] = hash;
                return Status(w, RunState.Failed, 0, Text.Tail(Complaint(up.Err + up.Out), 600), serving: known.Length > 0 ? rt.Serving : null);
            }
            Files.WritePrivate(applied, hash);
            File.Delete(Path.Combine(dir, "halted"));
            _failed.TryRemove(w.ServiceId, out _);
            mine = await docker.List($"{SvcLabel}={w.ServiceId}", ct);
        }
        else if (await Idle(w, mine, ct) is { Length: > 0 } idle)
        {
            // Stopped by us or by hand, not by itself. This way Compose keeps to their order and leaves finished one-shots alone.
            var up = await Compose(w, ["up", "-d", "--no-recreate", "--no-deps", "--pull", "never", "--wait-timeout", w.Health.GraceSeconds.ToString(), .. idle], TimeSpan.FromMinutes(10), ct);
            if (!up.Ok) throw new DockerException($"the stack does not start again: {Text.Tail(Complaint(up.Err + up.Out), 600)}", HttpStatusCode.InternalServerError);
            File.Delete(Path.Combine(dir, "halted"));
            mine = await docker.List($"{SvcLabel}={w.ServiceId}", ct);
        }
        var endpoints = new List<Backend>();
        foreach (var c in mine.Where(c => c.State == "running" && c.Address is not null))
        {
            var group = c.Labels.GetValueOrDefault("com.docker.compose.service");
            var keep = rt.Endpoints.FirstOrDefault(e => e.ContainerId == c.Id && e.Address == c.Address);
            endpoints.Add(keep ?? new Backend(c.Id, group, c.Address!, c.Ports.Where(p => p.Type == "tcp").Select(p => p.PrivatePort).Order().FirstOrDefault()));
        }
        rt.Endpoints = [.. endpoints];
        var counted = mine.Where(c => c.Labels.GetValueOrDefault("adj.oneshot") != "1").ToList();
        var running = counted.Count(c => c.State == "running" && !c.Status.Contains("unhealthy", StringComparison.Ordinal));
        var starting = counted.Any(c => c.Status.Contains("health: starting", StringComparison.Ordinal));
        if (starting) _ = Task.Delay(3000, ct).ContinueWith(_ => Kick(w.ServiceId), TaskScheduler.Default);
        var broken = counted.FirstOrDefault(c => c.State is "exited" or "dead" or "restarting" && !c.Status.StartsWith("Exited (0)", StringComparison.Ordinal));
        var state = running >= counted.Count(c => !c.Status.StartsWith("Exited (0)", StringComparison.Ordinal)) ? (starting ? RunState.Starting : RunState.Running) : running > 0 ? RunState.Degraded : RunState.Failed;
        return Status(w, state, running, broken is null ? null : $"{broken.Labels.GetValueOrDefault("com.docker.compose.service")}: {broken.Status}", serving: w.DeploymentId);
    }

    /// <summary>Everything short of starting: images, networks, folders and volumes, so that its data has a place to go to.</summary>
    private async Task PrepareStack(Workload w, CancellationToken ct)
    {
        Directory.CreateDirectory(StackDir(w.ServiceId));
        await docker.EnsureNetwork(NetworkOf(w.Project), ct);
        File.Delete(Path.Combine(StackDir(w.ServiceId), "applied")); // left when it lived here before; nothing has been started yet this time
        StackFiles.Write(w.Compose!, StackDir(w.ServiceId));
        var pull = await Compose(w, ["pull", "--quiet", "--ignore-buildable"], TimeSpan.FromMinutes(20), ct);
        var made = await Compose(w, ["create", .. pull.Ok ? Array.Empty<string>() : ["--pull", "never"]], TimeSpan.FromMinutes(20), ct);
        if (!made.Ok) throw new RolloutFailed(Text.Tail(Complaint(pull.Ok ? made.Err + made.Out : pull.Err + pull.Out), 600));
    }

    /// <summary>Stops a stack and remembers which containers were at work, because some of them end with code 0 when asked to stop.</summary>
    private async Task StopStack(string serviceId, DkContainer[] all, int seconds, CancellationToken ct)
    {
        var busy = all.Where(c => c.State is "running" or "restarting" or "paused").ToList();
        if (busy.Count == 0) return;
        var file = Path.Combine(StackDir(serviceId), "halted");
        Files.WritePrivate(file, string.Join('\n', busy.Select(c => c.Id).Concat(File.Exists(file) ? File.ReadAllLines(file) : []).Distinct()));
        await Task.WhenAll(busy.Select(c => docker.Stop(c.Id, seconds, ct)));
    }

    /// <summary>The parts of a stack that stand still but should not: finished one-shots and what gave up by itself are left out.</summary>
    private async Task<string[]> Idle(Workload w, DkContainer[] all, CancellationToken ct)
    {
        var still = all.Where(c => c.State is "exited" or "created").ToList();
        if (still.Count == 0) return [];
        var file = Path.Combine(StackDir(w.ServiceId), "halted");
        var halted = File.Exists(file) ? File.ReadAllLines(file).ToHashSet() : [];
        var idle = new List<string>();
        foreach (var c in still)
        {
            if (c.Labels.GetValueOrDefault("com.docker.compose.service") is not { } name) continue;
            // Docker itself restarts what crashes under these two policies, so exited means that somebody stopped it.
            if (halted.Contains(c.Id) || c.Labels.GetValueOrDefault("adj.oneshot") != "1" && (await docker.Inspect(c.Id, ct)).HostConfig?.RestartPolicy?.Name is "always" or "unless-stopped") idle.Add(name);
        }
        return [.. idle.Distinct()];
    }

    // ── Sleep and wake ──────────────────────────────────────────────────────

    /// <summary>Called on every metrics tick; costs a few comparisons when nothing is idle.</summary>
    public async Task SleepIdle(CancellationToken ct)
    {
        foreach (var rt in runtimes.All)
        {
            if (rt.SleepAfterSeconds <= 0 || rt.State != RunState.Running || rt.InFlight > 0 || rt.Idle.TotalSeconds < rt.SleepAfterSeconds) continue;
            var w = Spec.Workloads.FirstOrDefault(x => x.ServiceId == rt.Id);
            var gate = _locks.GetOrAdd(rt.Id, _ => new(1, 1));
            if (w is null || w.Kind == ServiceKind.Static || !await gate.WaitAsync(0, ct)) continue;
            try
            {
                var endpoints = rt.Endpoints;
                rt.Endpoints = []; // new requests now queue behind Wake
                rt.State = RunState.Asleep;
                if (endpoints.Any(e => Volatile.Read(ref e.InFlight) > 0)) { rt.Endpoints = endpoints; rt.State = RunState.Running; continue; }
                var all = await docker.List($"{SvcLabel}={rt.Id}", ct);
                if (w.Kind == ServiceKind.Compose) await StopStack(rt.Id, all, 10, ct);
                else foreach (var c in all) if (c.State == "running") await docker.Stop(c.Id, 10, ct);
                _status[rt.Id] = Status(w, RunState.Asleep, 0, serving: w.DeploymentId);
                Log.Info("node", $"{w.Project}/{w.Name}: idle for {Text.Span(rt.Idle)}, asleep");
            }
            finally { gate.Release(); }
            StatusChanged?.Invoke();
        }
    }

    /// <summary>How long a visitor waits when something else is busy with the service.</summary>
    internal TimeSpan WakePatience { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>Starts a sleeping service because a request is waiting for it.</summary>
    public async Task<bool> Wake(string serviceId)
    {
        var rt = runtimes.For(serviceId);
        var w = Spec.Workloads.FirstOrDefault(x => x.ServiceId == serviceId);
        if (w is null || w.Stopped) return false;
        var gate = _locks.GetOrAdd(serviceId, _ => new(1, 1));
        if (!await gate.WaitAsync(WakePatience)) { Log.Warn("node", $"{w.Project}/{w.Name} could not be woken yet: its files are being copied"); return false; }
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try
        {
            if (rt.Endpoints.Length > 0) return true;
            if (rt.State != RunState.Asleep) return false;
            var clock = Stopwatch.StartNew();
            var hash = HashOf(w);
            var all = await docker.List($"{SvcLabel}={serviceId}", limit.Token);
            if (w.Kind != ServiceKind.Compose)
            {
                var mine = all.Where(c => c.Labels.GetValueOrDefault(HashLabel) == hash).ToList();
                await Task.WhenAll(mine.Select(c => docker.Start(c.Id, limit.Token)));
                await WaitHealthy(w, mine[0].Id, limit.Token); // one is enough to serve the waiting request
            }
            rt.Touch();
            rt.State = RunState.Running;
            if (w.Kind == ServiceKind.Compose) _status[serviceId] = await ApplyCompose(w, limit.Token);
            else
            {
                var up = await Publish(w, await Refresh(serviceId, c => c.Labels.GetValueOrDefault(HashLabel) == hash, limit.Token), limit.Token);
                _status[serviceId] = Status(w, RunState.Running, up, serving: w.DeploymentId);
            }
            Log.Info("node", $"{w.Project}/{w.Name}: woke in {clock.ElapsedMilliseconds} ms");
            return rt.Endpoints.Length > 0;
        }
        catch (Exception e)
        {
            Log.Error("node", $"{w.Project}/{w.Name}: could not wake", e);
            rt.State = RunState.Pending;
            Kick(serviceId);
            return false;
        }
        finally { gate.Release(); StatusChanged?.Invoke(); }
    }

    // ── Copying data ────────────────────────────────────────────────────────

    /// <summary>What a service keeps, as the name it has in a backup and where that is on this server.</summary>
    /// <param name="whole">Also volumes without a name, which an image asks for by itself. Compose keeps them from release to release.</param>
    public async Task<List<(string Name, string Source)>> DataOf(string serviceId, IReadOnlyList<string> volumes, bool whole, CancellationToken ct)
    {
        await _ready.Task.WaitAsync(ct); // first the leftovers, or this would be taken for one
        var data = volumes.Select(v => (v, VolumeName(serviceId, v))).ToList();
        foreach (var v in await docker.Volumes($"com.docker.compose.project={StackName(serviceId)}", ct)) data.Add((v.Labels?.GetValueOrDefault("com.docker.compose.volume") ?? v.Name, v.Name));
        var folders = new DirectoryInfo(Path.Combine(StackDir(serviceId), "files"));
        if (folders.Exists) data.AddRange(folders.EnumerateDirectories().Where(d => d.LinkTarget is null).Select(d => ("~" + d.Name, d.FullName)));
        if (whole)
            foreach (var c in await docker.List($"{SvcLabel}={serviceId}", ct))
                if (c.Labels.GetValueOrDefault("com.docker.compose.service") is { } part)
                    foreach (var m in c.Mounts.Where(m => m is { Type: "volume", Name.Length: 64 } && m.Name.All(char.IsAsciiHexDigitLower) && data.All(d => d.Item2 != m.Name)))
                        data.Add(($"@{part}-{c.Labels.GetValueOrDefault("com.docker.compose.container-number", "1")}{m.Destination.Replace('/', '~')}", m.Name!));
        return data;
    }

    private static readonly string[] Everywhere = ["/proc", "/sys", "/dev", "/run", "/var/run", "/lib/modules", "/etc/localtime", "/etc/timezone", "/etc/os-release", "/etc/hostname", "/etc/machine-id"];

    /// <summary>Folders of the server itself that a service uses, which no copy brings along. What every server has, or what is only looked at for monitoring, does not count.</summary>
    public async Task<List<string>> Rooted(string serviceId, CancellationToken ct)
    {
        var own = StackDir(serviceId) + "/";
        var found = new List<string>();
        foreach (var c in await docker.List($"{SvcLabel}={serviceId}", ct))
            foreach (var m in c.Mounts.Where(m => m.Type == "bind" && !m.Source.StartsWith(own, StringComparison.Ordinal)))
                if (!Everywhere.Any(e => m.Source == e || m.Source.StartsWith(e + "/", StringComparison.Ordinal)) && !(m is { RW: false, Source: "/" or "/var/lib/docker" or "/var/log" }) && !found.Contains(m.Source)) found.Add(m.Source);
        return found;
    }

    /// <summary>What of an old copy is not here any more. A service must not start on the rest as if it were everything.</summary>
    public async Task<List<string>> Missing(string serviceId, IReadOnlyList<string> roots, CancellationToken ct)
    {
        var stack = (await docker.Volumes($"com.docker.compose.project={StackName(serviceId)}", ct)).Select(v => v.Labels?.GetValueOrDefault("com.docker.compose.volume") ?? v.Name).ToHashSet();
        var gone = new List<string>();
        foreach (var r in roots)
            if (r[0] == '~') { if (!Directory.Exists(Path.Combine(StackDir(serviceId), "files", r[1..]))) gone.Add($"the folder ./{r[1..]}"); }
            else if (!stack.Contains(r) && !await docker.HasVolume(VolumeName(serviceId, r), ct)) gone.Add($"the volume '{r}'");
        return gone;
    }

    /// <summary>What failed here some time ago gets a new chance.</summary>
    private void Forgive(string serviceId) { _failed.TryRemove(serviceId, out _); _retry.TryRemove(serviceId, out _); }

    /// <summary>Does something with a service while no rollout, copy, sleep or wake is at work on it.</summary>
    public async Task<T> Alone<T>(string serviceId, Func<Task<T>> work, CancellationToken ct)
    {
        var gate = _locks.GetOrAdd(serviceId, _ => new(1, 1));
        await gate.WaitAsync(ct);
        try { return await work(); } finally { gate.Release(); }
    }

    /// <summary>
    /// Does something with a service's files while nothing changes them, and keeps rollouts, sleep and wake away meanwhile.
    /// For a copy its processes are only frozen. All files are then from one moment, as after a power cut, which is what
    /// databases know how to recover from, and visitors wait a little instead of seeing an error.
    /// </summary>
    public async Task<T> Still<T>(string serviceId, bool stop, Func<Task<T>> work, CancellationToken ct)
    {
        var gate = _locks.GetOrAdd(serviceId, _ => new(1, 1));
        await gate.WaitAsync(ct);
        var held = new ConcurrentBag<string>();
        try
        {
            var rt = runtimes.For(serviceId);
            var all = await docker.List($"{SvcLabel}={serviceId}", ct);
            if (stop) rt.Endpoints = []; // unpublished first, so that nobody takes it for a crash
            if (stop && Directory.Exists(StackDir(serviceId))) await StopStack(serviceId, all, 30, ct);
            else await Task.WhenAll(all.Where(c => c.State == "running" || stop && c.State is "restarting" or "paused").Select(async c =>
            {
                held.Add(c.Id);
                if (stop) await docker.Stop(c.Id, 30, ct); else await docker.Pause(c.Id, ct);
            }));
            return await work();
        }
        finally
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(90)); // also when the work was cancelled
            try
            {
                if (!stop) await Task.WhenAll(held.Select(id => docker.Unpause(id, limit.Token)));
                else if (Spec.Workloads.FirstOrDefault(x => x.ServiceId == serviceId) is { Kind: ServiceKind.Compose, Stopped: false } w) _status[serviceId] = await ApplyCompose(w, limit.Token);
                else foreach (var id in held) await docker.Start(id, limit.Token);
            }
            catch (Exception e) { Log.Error("node", $"{serviceId} did not continue after its files were copied, trying again", e); }
            gate.Release();
            Kick(serviceId);
        }
    }

    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public const string ToolLabel = "adj.tool", ToolForLabel = "adj.for";

    /// <summary>Finishes what an earlier process of ours began and did not live to end: copies, restores, and what it froze for them.</summary>
    private async Task TakeOver(CancellationToken ct)
    {
        foreach (var c in await docker.List(ToolLabel, ct))
        {
            if (c.Labels[ToolLabel] != "rw" || c.State != "running") { await docker.Remove(c.Id, ct); continue; } // nobody waits for this copy any more
            // A restore goes on without us, and nothing may use the files before it is complete.
            var id = c.Labels.GetValueOrDefault(ToolForLabel, "");
            var gate = _locks.GetOrAdd(id, _ => new(1, 1));
            if (!await gate.WaitAsync(0, ct)) continue;
            Log.Warn("node", $"waiting for the restore of {id} that was running when the agent stopped");
            _ = Task.Run(async () =>
            {
                try { while ((await docker.List(ToolLabel, ct)).Any(x => x.Id == c.Id && x.State == "running")) await Task.Delay(500, ct); await docker.Remove(c.Id, ct); }
                catch (Exception e) when (e is DockerException or HttpRequestException) { Log.Warn("node", $"lost sight of the restore of {id}: {e.Message}"); }
                finally { gate.Release(); Kick(id); }
            }, ct);
        }
        foreach (var c in (await docker.List(SvcLabel, ct)).Where(c => c.State == "paused"))
        {
            await docker.Unpause(c.Id, ct);
            Log.Warn("node", $"{c.Labels.GetValueOrDefault("adj.name")} was still frozen from an interrupted backup, and continues");
        }
    }

    // ── Docker events ───────────────────────────────────────────────────────

    private int CrashCount(string id) { if (!_crashes.TryGetValue(id, out var l)) return 0; lock (l) return l.Count(t => t > DateTime.UtcNow.AddHours(-1)); }

    private async Task WatchEvents(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await foreach (var e in docker.Events(ct))
                {
                    var a = e.Actor?.Attributes;
                    if (a is null || !a.TryGetValue(SvcLabel, out var svc)) continue;
                    if (e.Action is "die" or "oom") await OnDeath(svc, e, a, ct);
                    else if (e.Action == "start" || e.Action!.StartsWith("health_status", StringComparison.Ordinal)) Kick(svc);
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested) { Log.Warn("node", $"docker event stream dropped: {ex.Message}"); }
            try { await Task.Delay(2000, ct); } catch (OperationCanceledException) { return; }
            Kick();
        }
    }

    private async Task OnDeath(string svc, DkEvent e, Dictionary<string, string> a, CancellationToken ct)
    {
        var rt = runtimes.Find(svc);
        var id = e.Actor!.ID ?? "";
        var ours = rt?.Endpoints.Any(x => x.ContainerId == id) == true;
        if (rt is null || !ours) return; // a planned stop: rollouts and sleep unpublish first
        rt.Endpoints = [.. rt.Endpoints.Where(x => x.ContainerId != id)];
        var exit = a.GetValueOrDefault("exitCode") ?? "?";
        var list = _crashes.GetOrAdd(svc, _ => []);
        int recent;
        lock (list) { list.Add(DateTime.UtcNow); list.RemoveAll(t => t < DateTime.UtcNow.AddHours(-1)); recent = list.Count; }
        var oom = e.Action == "oom" || exit == "137" && await WasOom(id, ct);
        var name = a.GetValueOrDefault("adj.name") ?? svc;
        Event?.Invoke(new NodeEvent(oom ? "oom" : "crash", svc, oom ? $"{name} ran out of memory" : $"{name} exited with code {exit}{(recent > 1 ? $", {recent} times this hour" : "")}", await docker.TailLogs(id, 60, ct)));
        Kick(svc);
    }

    private async Task<bool> WasOom(string id, CancellationToken ct) { try { return (await docker.Inspect(id, ct)).State.OOMKilled; } catch (DockerException) { return false; } }
}
