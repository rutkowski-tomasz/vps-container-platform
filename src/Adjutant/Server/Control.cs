using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text.Json.Nodes;
using Adjutant.Assist;
using Adjutant.Node;

namespace Adjutant.Server;

public sealed record ControlOptions
{
    public required string DataDir { get; init; }
    public EdgePorts Ports { get; init; } = new(80, 443, 7443);
    public int PanelPort { get; init; } = 7700;
    public bool PanelTls { get; init; } = true;
}

/// <summary>The control plane: owns every part, connects their events, and runs the few clocks there are.</summary>
public sealed class Control : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _acmeWork = new(1, 1);
    private volatile bool _domainsAgain;
    private readonly Timer _domains;
    private readonly Dictionary<string, Task> _exporting = [];

    public ControlOptions Options { get; }
    public string DataDir => Options.DataDir;
    public Store Store { get; }
    public Vault Vault { get; }
    public Hub Hub { get; }
    public Planner Planner { get; }
    public Metrics Metrics { get; }
    public Scheduler Scheduler { get; }
    public Deployer Deployer { get; }
    public Notifier Notifier { get; }
    public Watch Watch { get; }
    public Fleet Fleet { get; }
    public Mover Mover { get; }
    public Acme Acme { get; }
    public BlobStore Blobs { get; }
    public Live Live { get; }
    public Advisor Advisor { get; }
    public Briefing Briefing { get; }
    public Assistant Assistant { get; }
    public Telegram Telegram { get; }
    public Actions Actions { get; }
    public NodeHost Local { get; }

    public Control(ControlOptions options, string? pin)
    {
        Options = options;
        Directory.CreateDirectory(DataDir);
        File.SetUnixFileMode(DataDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Store = new Store(Path.Combine(DataDir, "state.db"));
        Vault = Vault.Open(DataDir);
        Hub = new Hub(Store);
        Planner = new Planner(Store, Vault, Hub);
        Metrics = new Metrics(Store);
        Scheduler = new Scheduler(Store, Metrics);
        Deployer = new Deployer(Store, Vault, Hub, Planner, Scheduler, DataDir);
        Notifier = new Notifier(Store, Vault);
        Watch = new Watch(Store, Hub, Metrics, Deployer, Notifier);
        Mover = new Mover(this);
        Fleet = new Fleet(Store, Vault, Hub, Planner, Scheduler, Metrics, Watch, PanelUrl, pin);
        Acme = new Acme(Store, Vault, Planner, Watch);
        Blobs = new BlobStore(Path.Combine(DataDir, "blobs"));
        Advisor = new Advisor(this);
        Briefing = new Briefing(this);
        Assistant = new Assistant(this);
        Telegram = new Telegram(this);
        Actions = new Actions(this);
        Live = new Live(this);
        Local = new NodeHost(Path.Combine(DataDir, "node"), Blobs, options.Ports);
        _domains = new Timer(_ => _ = ArrangeDomains());

        Hub.OnMetrics += Metrics.Ingest;
        Hub.Connected += node => { Planner.Forget(node); Planner.PushNow(); Hub.Send(node, new Cadence(Pace)); };
        Hub.Disconnected += n => Fleet.Lost(n, _stop.Token);
        Hub.OnObserved += Planner.Observed;
        Planner.Unclear += (s, why) => { if (why is null) Watch.Close("plan", s.Id); else Watch.Open("plan", s.Id, Severity.Warning, $"{s.Name} cannot be changed", $"Its configuration cannot be worked out, so servers keep running what they have. {why}", null); };
        Fleet.Said += (verb, text) => Say(Actor.System, verb, null, text);
        Deployer.Finished += d => { if (Store.Services.Find(d.ServiceId) is { } s && d.Status is DeployStatus.Live or DeployStatus.Failed) Say(d.By, d.Status == DeployStatus.Live ? "released" : "release failed", $"{s.Project}/{s.Name}", d.Status == DeployStatus.Live ? $"{s.Project}/{s.Name} release {d.Number} is live{(d.CommitMessage is null ? "." : ": " + Text.Clip(d.CommitMessage, 160))}" : $"{s.Project}/{s.Name} release {d.Number} failed: {Text.Clip(d.Error, 200)}"); };
        Deployer.Overcommitted += s => _ = Fleet.GrowFor(s);
        Live.WatchersChanged += () => Hub.Broadcast(new Cadence(Pace));
    }

    /// <summary>Sampling costs CPU on every node, so it is only frequent while somebody is looking.</summary>
    private int Pace => Live.Watchers > 0 ? 2 : 15;

    public async Task Start(CancellationToken ct)
    {
        var facts = await Local.Facts(ct);
        if (Store.Nodes.Find(Planner.LocalNode) is null)
            Store.Nodes.Put(new FleetNode { Id = Planner.LocalNode, Name = Ids.Slug(facts.Hostname) is { Length: > 0 } h ? h : "home", Local = true, CreatedAt = DateTimeOffset.UtcNow, Facts = facts, Ip = facts.PublicIp });
        foreach (var n in Store.Nodes.All.Where(n => !n.Local && n.Status == NodeStatus.Online).ToList()) Store.Nodes.Edit(n.Id, x => x with { LastSeen = DateTimeOffset.UtcNow }); // grace period to reconnect
        Local.Out = m => Hub.Receive(Planner.LocalNode, m);
        Local.Start();
        var recovered = Recovery.Begin(this, facts.PublicIp);
        Hub.Attach(Planner.LocalNode, new LocalConnection(Local), facts);
        Mover.Resume();
        Deployer.Resume();
        Telegram.Sync();
        if (recovered) _ = Task.Run(async () => { try { await Recovery.Finish(this, _stop.Token); } catch (Exception e) when (e is not OperationCanceledException) { Log.Error("recovery", "finish", e); } });
        _ = Clock();
        DomainsChanged();
    }

    // ── Clocks ──────────────────────────────────────────────────────────────

    private async Task Clock()
    {
        var ct = _stop.Token;
        while (!ct.IsCancellationRequested)
        {
            var now = DateTimeOffset.UtcNow;
            try { await Task.Delay(TimeSpan.FromSeconds(60 - now.Second) - TimeSpan.FromMilliseconds(now.Millisecond), ct); } catch (OperationCanceledException) { return; }
            await Minute(DateTimeOffset.UtcNow);
        }
    }

    internal async Task Minute(DateTimeOffset now)
    {
        async Task Guard(string what, Func<Task> work) { try { await work(); } catch (Exception e) when (e is not OperationCanceledException) { Log.Error("clock", what, e); } }
        await Guard("fleet", () => Fleet.Tick(_stop.Token));
        await Guard("jobs", () => { StartJobs(now); return Task.CompletedTask; });
        await Guard("approvals", () => { Actions.ExpireOld(); return Task.CompletedTask; });
        await Guard("previews", async () => { foreach (var s in Store.Services.All.Where(s => s.ExpiresAt < now).ToList()) { await DeleteService(s, true, _stop.Token); Say(Actor.System, "expired", $"{s.Project}/{s.Name}", $"The preview {s.Name} expired."); } });
        if (now.Minute % 5 == 0) await Guard("metrics", () => { Metrics.Flush(); return Task.CompletedTask; });
        if (now.Minute % 10 == 0) await Guard("domains", ArrangeDomains);
        if (now is { Hour: 3, Minute: 40 }) _ = Guard("housekeeping", Nightly);
    }

    private void StartJobs(DateTimeOffset now)
    {
        foreach (var s in Store.Services.All.Where(s => !s.Stopped && s.Placement.Count > 0))
        {
            foreach (var j in s.Jobs.Where(j => !j.Paused && Cron.Parse(j.Schedule).Matches(now)))
                _ = Task.Run(async () => { try { await RunJob(s, j, _stop.Token); } catch (Exception e) { Watch.Open("job", s.Id, Severity.Warning, $"Job {j.Name} on {s.Name} could not run", e.Message, null); } });
            if (s.Backup is { Enabled: true } b && Cron.Parse(b.Schedule).Matches(now)) _ = Task.Run(() => Backup(s, false, _stop.Token));
        }
    }

    private async Task Nightly()
    {
        Metrics.Flush();
        var keep = Store.Services.All.Select(s => s.ActiveDeployment).OfType<string>().Select(Store.Deployments.Find).OfType<Deployment>().SelectMany(d => new[] { $"image-{d.Id}", d.Site, d.UploadBlob }).OfType<string>().ToHashSet();
        foreach (var b in Store.Backups.All) if (b.Location?.StartsWith("local:", StringComparison.Ordinal) == true) keep.Add(b.Location[6..]);
        Blobs.Sweep(keep);
        Store.Housekeep();
        if (ObjectStorage() is not null) await SaveState(_stop.Token);
    }

    private readonly SemaphoreSlim _saving = new(1, 1);
    private int _saveAsked;

    public async Task SaveState(CancellationToken ct)
    {
        var s3 = ObjectStorage() ?? throw new Refusal("Connect object storage first: storage.set", 409);
        await _saving.WaitAsync(ct); // they all use the same files
        try { Volatile.Write(ref _saveAsked, 0); await Recovery.Save(this, s3.Client, s3.Prefix, ct); } finally { _saving.Release(); }
    }

    /// <summary>Copies the state away now instead of tonight, if there is somewhere to copy it to.</summary>
    public void Remember()
    {
        if (ObjectStorage() is null || Interlocked.Exchange(ref _saveAsked, 1) == 1) return; // one that waits its turn will save this too
        _ = Task.Run(async () => { try { await SaveState(_stop.Token); } catch (Exception e) when (e is not OperationCanceledException) { Log.Error("clock", "saving the state", e); } });
    }

    public void DomainsChanged() { Planner.Push(); _domains.Change(1500, Timeout.Infinite); }

    private async Task ArrangeDomains()
    {
        // Issuing can take minutes. A change made meanwhile must not be lost.
        if (!await _acmeWork.WaitAsync(0)) { _domainsAgain = true; return; }
        _domainsAgain = false;
        try
        {
            var settings = Store.Settings;
            if (settings.DnsZoneId is { } zone && settings.Secrets.TryGetValue("cloudflare", out var token))
            {
                var hosts = Store.Services.All.SelectMany(s => s.Domains).Select(d => d.Host).Where(h => h != settings.PanelHost).Distinct().ToList();
                var ips = Store.Nodes.All.Where(n => n.Status == NodeStatus.Online && n.Ip.Length > 0).Select(n => n.Ip).ToList();
                // Any node can serve any app, but only this one has the control plane.
                var records = hosts.SelectMany(h => ips.Select(ip => (h, ip)));
                if (settings.PanelHost.Length > 0 && Store.Nodes.Find(Planner.LocalNode)?.Ip is { Length: > 0 } home) records = records.Append((settings.PanelHost, home));
                if (ips.Count > 0)
                    try { var n = await new CloudflareDns(Vault.Unseal(token), zone, Environment.GetEnvironmentVariable("ADJ_CLOUDFLARE_URL") ?? "https://api.cloudflare.com/client/v4").Sync(records, _stop.Token); if (n > 0) Say(Actor.System, "dns", null, $"Updated {Text.Plural(n, "DNS record")}."); Watch.Close("dns", "fleet"); }
                    catch (Exception e) { Watch.Open("dns", "fleet", Severity.Warning, "DNS records could not be updated", e.Message, null); }
            }
            await Acme.Sweep(_stop.Token);
        }
        catch (Exception e) when (e is not OperationCanceledException) { Log.Error("domains", "sweep", e); }
        finally { _acmeWork.Release(); if (_domainsAgain && !_stop.IsCancellationRequested) _domains.Change(500, Timeout.Infinite); }
    }

    // ── Lookup ──────────────────────────────────────────────────────────────

    public Service Find(string reference)
    {
        if (Store.Services.Find(reference) is { } byId) return byId;
        var parts = reference.Trim().ToLowerInvariant().Split('/', 2);
        var hits = Store.Services.All.Where(s => parts.Length == 2 ? s.Project == parts[0] && s.Name == parts[1] : s.Name == parts[0]).ToList();
        if (hits.Count == 1) return hits[0];
        if (hits.Count > 1) return hits.FirstOrDefault(s => s.Project == "main") ?? throw new Refusal($"'{reference}' exists in several projects: {string.Join(", ", hits.Select(s => $"{s.Project}/{s.Name}"))}. Use the full name.", 409);
        var near = Store.Services.All.Select(s => $"{s.Project}/{s.Name}").Where(n => n.Contains(parts[^1], StringComparison.Ordinal) || Fuzzy.Distance(n.Split('/')[1], parts[^1]) <= 2).Take(4).ToList();
        throw new Refusal($"No service '{reference}'.{(near.Count > 0 ? $" Did you mean {string.Join(" or ", near)}?" : "")}", 404);
    }

    public FleetNode FindNode(string reference) =>
        Store.Nodes.Find(reference) ?? Store.Nodes.All.FirstOrDefault(n => n.Name == reference.Trim().ToLowerInvariant())
        ?? throw new Refusal($"No node '{reference}'. The fleet is: {string.Join(", ", Store.Nodes.All.Select(n => n.Name))}.", 404);

    public string PanelUrl()
    {
        var ip = Store.Nodes.Find(Planner.LocalNode)?.Ip ?? "127.0.0.1";
        return $"{(Options.PanelTls ? "https" : "http")}://{ip}:{Options.PanelPort}";
    }

    /// <summary>The control room under a name whose certificate browsers and agents accept, once there is one.</summary>
    public string? TrustedUrl() => Planner.PanelHosts(Store.Settings).FirstOrDefault(h => Store.Certificates.Find(h) is { PfxSealed.Length: > 0 }) is { } host
        ? $"https://{host}{(Options.Ports.Https == 443 ? "" : ":" + Options.Ports.Https)}" : null;

    public string UrlOf(Domain d)
    {
        var tls = Store.Certificates.Find(d.Host) is { PfxSealed.Length: > 0 };
        var port = tls ? Options.Ports.Https : Options.Ports.Http;
        return $"{(tls ? "https" : "http")}://{d.Host}{(port is 80 or 443 ? "" : ":" + port)}";
    }

    public string? BinaryFor(string arch)
    {
        var mine = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture == System.Runtime.InteropServices.Architecture.Arm64 ? "arm64" : "x64";
        var file = arch == mine ? Environment.ProcessPath! : Path.Combine(DataDir, "dist", $"adj-linux-{(arch is "arm64" ? "arm64" : "x64")}");
        return File.Exists(file) ? file : null;
    }

    // ── Views ───────────────────────────────────────────────────────────────

    public JsonNode ServiceView(Service s, bool reveal = false)
    {
        var o = (JsonObject)J.Node(s with { WebhookSecret = reveal ? s.WebhookSecret : "", Source = reveal || s.Source.Compose is null ? s.Source : s.Source with { Compose = Redaction.Scrub(s.Source.Compose) }, Env = [.. s.Env.Select(e => e with { Value = !e.Secret ? e.Value : reveal ? Vault.Unseal(e.Value) : "" })], Domains = [.. s.Domains.Select(d => d.BasicAuth is null ? d : d with { BasicAuth = d.BasicAuth.Split(':')[0] })] }, J.Wire.Service)!;
        var st = Hub.Summary(s);
        o["state"] = Text.Enum(st.State);
        o["running"] = st.Running;
        if (st.Error is not null) o["error"] = Text.Clip(st.Error, 500);
        o["urls"] = new JsonArray([.. s.Domains.Select(d => (JsonNode?)JsonValue.Create(UrlOf(d) + (d.PathPrefix == "/" ? "" : d.PathPrefix)))]);
        if (Metrics.Latest(s.Id) is { } m) o["load"] = Numbers(m);
        if (s.ActiveDeployment is { } id && Store.Deployments.Find(id) is { } dep) o["release"] = dep.Number;
        return o;
    }

    public JsonNode NodeView(FleetNode n)
    {
        var o = (JsonObject)J.Node(n with { SecretHash = "" }, J.Wire.FleetNode)!;
        if (Metrics.Latest(n.Id) is { } m) o["load"] = Numbers(m);
        o["committedMb"] = Math.Round(Scheduler.Committed(n.Id));
        o["capacityMb"] = Math.Round(Scheduler.Capacity(n));
        return o;
    }

    public JsonNode SettingsView()
    {
        var s = Store.Settings;
        var o = (JsonObject)J.Node(s with { Secrets = new Dictionary<string, string>(), Channels = [.. s.Channels.Select(c => c with { Target = "" })], Registries = [.. s.Registries.Select(r => r with { Password = "" })] }, J.Wire.Settings)!;
        o["secrets"] = new JsonArray([.. s.Secrets.Keys.Where(k => k != "s3").Order().Select(k => (JsonNode?)k)]);
        o["baseDomainInUse"] = Planner.BaseDomain();
        o["panelHosts"] = new JsonArray([.. Planner.PanelHosts(s).Select(h => (JsonNode?)h)]);
        if (TrustedUrl() is { } url) o["panelUrl"] = url;
        o["llmTokensThisMonth"] = Assistant.TokensThisMonth;
        o["version"] = App.Version;
        return o;
    }

    public static JsonArray Numbers(float[] v) => new([.. v.Select(x => (JsonNode?)JsonValue.Create(MathF.Round(x, 2)))]);

    // ── Voice of the system ─────────────────────────────────────────────────

    public void Say(Actor actor, string verb, string? subject, string text)
    {
        var a = Store.AddActivity(new Activity { At = DateTimeOffset.UtcNow, By = actor, Verb = verb, Subject = subject, Text = text });
        Live.Activity(a);
    }

    public void Announce(Approval a)
    {
        var (exact, buttons) = Telegram.For(a, TrustedUrl());
        foreach (var c in Store.Settings.Channels) _ = Notifier.Send(c, $"{a.By.Name} asks for permission", c.Listen ? exact : $"{a.Summary}{(a.Why is null ? "" : $"\n{a.Why}")}", Severity.Warning, false, c.Listen ? (System.Text.Json.Nodes.JsonArray)buttons.DeepClone() : null);
    }

    /// <summary>Work that goes on when whoever asked for it hangs up. It ends with this process at the latest.</summary>
    public Task<string> Background(Func<CancellationToken, Task<string>> work)
    {
        var task = Task.Run(() => work(_stop.Token));
        _ = task.ContinueWith(t => { if (t.Exception?.InnerException is not Refusal and { } e) Log.Error("background", "failed", e); }, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        return task;
    }

    // ── Work on services ────────────────────────────────────────────────────

    public async Task DeleteService(Service s, bool deleteData, CancellationToken ct)
    {
        foreach (var p in Store.Services.All.Where(x => x.PreviewOf == s.Id).ToList()) await DeleteService(p, true, ct);
        foreach (var d in Store.Deployments.All.Where(d => d.ServiceId == s.Id && !Deployer.Terminal(d.Status)).ToList()) try { Deployer.Cancel(d.Id); } catch (Refusal) { /* already rolling; removal below ends it */ }
        Store.Services.Remove(s.Id);
        Planner.PushNow();
        if (deleteData) foreach (var n in Hub.ConnectedNodes.ToList()) await Hub.Run(n, new RunTask { TaskId = Ids.New("task"), Kind = "purge", ServiceId = s.Id, Volumes = [.. s.Volumes.Select(v => v.Name)], TimeoutSeconds = 240 }, ct); // also where it lived before it moved
        foreach (var i in Store.Incidents.All.Where(i => i.Subject == s.Id && i.ResolvedAt is null).ToList()) Watch.Close(i.Kind, s.Id);
        foreach (var d in Store.Deployments.All.Where(d => d.ServiceId == s.Id).ToList()) Store.Deployments.Remove(d.Id);
        Metrics.Forget(s.Id);
        DomainsChanged();
    }

    public async Task<string> Logs(Service s, int tail, string? grep, string? since, CancellationToken ct)
    {
        var parts = await Task.WhenAll(s.Placement.Distinct().Where(Hub.IsConnected).Select(async node =>
        {
            var sb = new System.Text.StringBuilder();
            var done = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var stream = Ids.New("str");
            // With a filter, look further back so that `tail` counts matching lines.
            Hub.Open(node, stream, new OpenLogs(stream, s.Id, grep is null ? tail : 5000, false, since, grep), d => { lock (sb) sb.Append(d.Data); }, e => done.TrySetResult(e));
            try { await done.Task.WaitAsync(TimeSpan.FromSeconds(20), ct); } catch (TimeoutException) { Hub.CloseStream(stream); }
            lock (sb) return sb.ToString();
        }));
        var lines = parts.SelectMany(p => p.Split('\n', StringSplitOptions.RemoveEmptyEntries)).ToList();
        if (parts.Length > 1) lines = [.. lines.Order(StringComparer.Ordinal)];
        return string.Join('\n', lines.TakeLast(tail));
    }

    public async Task<TaskDone> RunJob(Service s, CronJob j, CancellationToken ct)
    {
        var node = s.Placement.FirstOrDefault() ?? throw new Refusal($"{s.Name} is not running anywhere.", 409);
        var r = await Hub.Run(node, new RunTask { TaskId = Ids.New("task"), Kind = "exec", ServiceId = s.Id, Command = j.Command, TimeoutSeconds = 3600 }, ct);
        Store.Services.Edit(s.Id, x => x with { Jobs = [.. x.Jobs.Select(k => k.Name == j.Name ? k with { LastRun = DateTimeOffset.UtcNow, LastExit = r.ExitCode } : k)] });
        if (r.Ok) Watch.Close("job", s.Id);
        else Watch.Open("job", s.Id, Severity.Warning, $"Job {j.Name} on {s.Name} failed", $"It ended with code {r.ExitCode}.", Text.Tail(r.Output, 3000));
        return r;
    }

    /// <summary>Built images live where they were built. Before other nodes need one, get a copy to the control plane.</summary>
    /// <returns>Ends when the image can be fetched, or when it is clear that it cannot be.</returns>
    public Task EnsureImageBlob(Service s, IReadOnlyList<string> nodes)
    {
        if (s.ActiveDeployment is not { } id || Store.Deployments.Find(id) is not { BuiltOn: { } origin, Image: { } image } d || !image.StartsWith("adj/", StringComparison.Ordinal) || nodes.All(n => n == origin)) return Task.CompletedTask;
        if (File.Exists(Blobs.PathOf($"image-{d.Id}"))) return Task.CompletedTask;
        lock (_exporting) return _exporting.TryGetValue(d.Id, out var going) ? going : _exporting[d.Id] = Task.Run(async () =>
        {
            try
            {
                var r = await Hub.Run(origin, new RunTask { TaskId = Ids.New("task"), Kind = "export", Command = image, Blob = $"image-{d.Id}", TimeoutSeconds = 900 }, _stop.Token);
                if (!r.Ok) Watch.Open("move", s.Id, Severity.Warning, $"{s.Name} cannot move yet", $"Its image could not be copied from the node that built it: {r.Output}", null);
                else Watch.Close("move", s.Id);
            }
            catch (Refusal e) { Watch.Open("move", s.Id, Severity.Warning, $"{s.Name} cannot move yet", e.Message, null); }
            finally { lock (_exporting) _exporting.Remove(d.Id); }
        });
    }

    // ── Backups ─────────────────────────────────────────────────────────────

    private (S3 Client, string Prefix)? ObjectStorage()
    {
        var s = Store.Settings;
        return s.BackupTarget is { } t && s.Secrets.TryGetValue("s3", out var key) ? (new S3(t, Vault.Unseal(key)), t.Prefix) : null;
    }

    private readonly ConcurrentDictionary<string, SemaphoreSlim> _copying = new();

    /// <summary>The backup each running restore reads from, by service. It must outlive the restore.</summary>
    private readonly ConcurrentDictionary<string, string> _restoring = new();

    public async Task<BackupRun> Backup(Service s, bool extra, CancellationToken ct)
    {
        while (true)
        {
            var node = s.Placement.FirstOrDefault() ?? "";
            using var turn = await CopyTurn(node, ct);
            s = Store.Services.Find(s.Id) ?? s; // it may have moved while this waited, and what it left behind is old
            if ((s.Placement.FirstOrDefault() ?? "") == node) return await BackupNow(s, extra, ct);
        }
    }

    /// <summary>One copy at a time on each server: they all start at the same minute, and the disk has other work too.</summary>
    public async Task<IDisposable> CopyTurn(string node, CancellationToken ct)
    {
        var turn = _copying.GetOrAdd(node, _ => new(1, 1));
        await turn.WaitAsync(ct);
        return new Turn(turn);
    }

    private sealed class Turn(SemaphoreSlim held) : IDisposable { public void Dispose() => held.Release(); }

    public bool IsRestoring(string service) => _restoring.ContainsKey(service);

    private async Task<BackupRun> BackupNow(Service s, bool extra, CancellationToken ct)
    {
        var id = Ids.New("bak");
        var run = new BackupRun { Id = id, ServiceId = s.Id, At = DateTimeOffset.UtcNow, Extra = extra };
        try
        {
            if (!s.KeepsData) throw new Refusal($"{s.Name} keeps no data, so there is nothing to back up.");
            var node = s.Placement.FirstOrDefault() ?? throw new Refusal($"{s.Name} is not running anywhere.", 409);
            var blob = $"backup-{s.Id}-{id}";
            var r = await Hub.Run(node, new RunTask { TaskId = Ids.New("task"), Kind = "backup", ServiceId = s.Id, Engine = s.Engine, Blob = blob, Volumes = [.. s.Volumes.Select(v => v.Name)], TimeoutSeconds = 3600 }, ct);
            if (!r.Ok) throw new Refusal(r.Output);
            var location = "local:" + blob;
            if (ObjectStorage() is { } s3)
            {
                var key = $"{s3.Prefix}/{s.Project}/{s.Name}/{run.At:yyyyMMdd-HHmmss}-{id}.gz";
                await s3.Client.Put(key, Blobs.PathOf(blob), ct);
                Blobs.Delete(blob);
                location = "s3:" + key;
            }
            run = run with { Ok = true, Bytes = r.Bytes, Seconds = r.Seconds, Still = r.Still, Location = location };
            Watch.Close("backup", s.Id);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            run = run with { Error = Text.Clip(e.Message, 500) };
            if (e.Message != NodeHost.NothingYet) Watch.Open("backup", s.Id, Severity.Critical, $"Backup of {s.Project}/{s.Name} failed", e.Message, null);
        }
        Store.Backups.Put(run);
        var mine = Store.Backups.All.Where(b => b.ServiceId == s.Id).OrderByDescending(b => b.At).ToList();
        var keep = s.Backup?.Keep ?? 7;
        foreach (var old in mine.Where(b => b.Ok && !b.Extra).Skip(keep).Concat(mine.Where(b => b.Ok && b.Extra).Skip(keep)).Concat(mine.Where(b => !b.Ok).Skip(5)).ToList())
            if (_restoring.GetValueOrDefault(s.Id) != old.Id) await Forget(old, ct);
        return run;
    }

    private async Task Forget(BackupRun b, CancellationToken ct)
    {
        try
        {
            if (b.Location?.StartsWith("local:", StringComparison.Ordinal) == true) Blobs.Delete(b.Location[6..]);
            else if (b.Location?.StartsWith("s3:", StringComparison.Ordinal) == true && ObjectStorage() is { } s3) await s3.Client.Delete(b.Location[3..], ct);
            Store.Backups.Remove(b.Id);
        }
        catch (Exception e) when (e is HttpRequestException or Refusal) { Log.Warn("backup", $"could not delete {b.Location}: {e.Message}"); }
    }

    public async Task<Reply> Restore(Service s, string? backup, bool skipCopy, CancellationToken ct)
    {
        var all = Store.Backups.All.Where(b => b.ServiceId == s.Id && b.Ok).OrderByDescending(b => b.At).ToList();
        var from = backup is null ? all.FirstOrDefault() : all.FirstOrDefault(b => b.Id == backup);
        if (from is null) throw new Refusal(all.Count == 0 ? $"{s.Name} has no good backup." : $"No backup '{backup}'. See backup.list.", 404);
        var node = s.Placement.FirstOrDefault() ?? throw new Refusal($"{s.Name} is not running anywhere. Deploy it first, then restore.", 409);
        if (!_restoring.TryAdd(s.Id, from.Id)) throw new Refusal($"{s.Name} is already being restored.", 409);
        string? fetched = null;
        try
        {
            var blob = from.Location![6..];
            if (from.Location.StartsWith("s3:", StringComparison.Ordinal))
            {
                var s3 = ObjectStorage() ?? throw new Refusal("The object storage that holds this backup is no longer configured.", 409);
                blob = fetched = $"backup-{s.Id}-restore-{Ids.New("r")}";
                Blobs.NeedRoom(from.Bytes);
                await s3.Client.Get(from.Location[3..], Blobs.PathOf(blob), ct);
            }
            else if (!File.Exists(Blobs.PathOf(blob))) throw new Refusal("The file of this backup is gone from the control plane's disk. Nothing was changed.", 404);
            var undo = " No copy was made of the state before.";
            if (!skipCopy)
            {
                var safety = await Backup(s, true, ct);
                if (safety.Error == NodeHost.NothingYet) undo = "";
                else if (safety.Ok) undo = $" The state just before is kept as {safety.Id}.";
                else throw new Refusal($"Nothing was changed, because the data that is there now could not be copied first: {safety.Error} If it does not matter, restore with skipCopy=true.", 409);
            }
            var r = await Hub.Run(node, new RunTask { TaskId = Ids.New("task"), Kind = "restore", ServiceId = s.Id, Engine = s.Engine, Blob = blob, Volumes = [.. s.Volumes.Select(v => v.Name)], TimeoutSeconds = 3600 }, ct);
            return r.Ok ? $"Restored {s.Project}/{s.Name} to {Text.Ago(from.At)}.{undo}" : throw new Refusal($"The restore failed: {r.Output}{undo}", 500);
        }
        finally { _restoring.TryRemove(s.Id, out _); if (fetched is not null) Blobs.Delete(fetched); }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        Telegram.Dispose();
        await _domains.DisposeAsync();
        Metrics.Flush();
        await Local.DisposeAsync();
        Acme.Dispose();
        Store.Dispose();
    }
}
