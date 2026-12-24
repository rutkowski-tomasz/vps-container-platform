using System.Collections.Concurrent;

namespace Adjutant.Server;

/// <summary>
/// Moves deployments through queued → building → rolling → live. Every step is a stored state change driven
/// by an event from a node, so a control-plane restart in the middle loses nothing.
/// </summary>
public sealed class Deployer
{
    private readonly Store _store;
    private readonly Vault _vault;
    private readonly Hub _hub;
    private readonly Planner _planner;
    private readonly Scheduler _scheduler;
    private readonly string _logDir;
    private readonly Lock _gate = new();
    private readonly ConcurrentDictionary<string, List<TaskCompletionSource<Deployment>>> _waiters = new();

    public event Action<string, string>? LogAppended;
    public event Action<Deployment>? Finished;
    /// <summary>Asked for capacity when nothing fits; the autoscaler answers.</summary>
    public event Action<Service>? Overcommitted;

    public Deployer(Store store, Vault vault, Hub hub, Planner planner, Scheduler scheduler, string dataDir)
    {
        (_store, _vault, _hub, _planner, _scheduler) = (store, vault, hub, planner, scheduler);
        _logDir = Path.Combine(dataDir, "logs");
        Directory.CreateDirectory(_logDir);
        hub.OnBuildLog += b => AppendLog(b.DeploymentId, b.Text);
        hub.OnBuildDone += OnBuildDone;
        hub.OnObserved += (_, o) => { foreach (var w in o.Workloads) Settle(w.ServiceId); };
        hub.Connected += _ => Pump();
    }

    // ── Logs: one append-only file per deployment ───────────────────────────

    private string LogPath(string id) => Path.Combine(_logDir, id + ".log");
    public string ReadLog(string id) { try { return File.Exists(LogPath(id)) ? File.ReadAllText(LogPath(id)) : ""; } catch (IOException) { return ""; } }

    public void AppendLog(string id, string text)
    {
        if (!text.EndsWith('\n')) text += "\n";
        lock (_gate) File.AppendAllText(LogPath(id), text);
        LogAppended?.Invoke(id, text);
    }

    // ── Entry points ────────────────────────────────────────────────────────

    public Deployment Start(Service s, Actor by, string reason, string? gitRef = null, string? commit = null, string? message = null, string? upload = null, Deployment? reuse = null)
    {
        lock (_gate)
        {
            // A newer push makes a waiting one pointless; one that is already rolling is allowed to finish.
            foreach (var old in _store.Deployments.All.Where(d => d.ServiceId == s.Id && d.Status is (DeployStatus.Queued or DeployStatus.Building)).ToList())
            {
                if (old.Status == DeployStatus.Building && old.BuiltOn is { } n) _hub.Send(n, new CancelBuild(old.Id));
                Finish(old, DeployStatus.Superseded, "A newer deployment replaced this one.");
            }
            var number = _store.Deployments.All.Where(d => d.ServiceId == s.Id).Select(d => d.Number).DefaultIfEmpty().Max() + 1;
            var dep = _store.Deployments.Put(new Deployment
            {
                Id = Ids.New("dep"), ServiceId = s.Id, Number = number, Status = DeployStatus.Queued, By = by, Reason = reason, Ref = gitRef, Commit = commit ?? reuse?.Commit, CommitMessage = message ?? reuse?.CommitMessage, UploadBlob = upload,
                Image = reuse?.Image, Site = reuse?.Site, BuiltOn = reuse?.BuiltOn, Detected = reuse?.Detected, DetectedPort = reuse?.DetectedPort, CreatedAt = DateTimeOffset.UtcNow,
            });
            Trim(s.Id);
            AppendLog(dep.Id, $"Deployment {number} of {s.Project}/{s.Name}: {reason}");
            _ = Task.Run(Pump);
            return dep;
        }
    }

    public Task<Deployment> Wait(string id, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<Deployment>(TaskCreationOptions.RunContinuationsAsynchronously);
        _waiters.AddOrUpdate(id, _ => [tcs], (_, l) => { lock (l) l.Add(tcs); return l; });
        if (_store.Deployments.Find(id) is { } d && Terminal(d.Status)) tcs.TrySetResult(d);
        return tcs.Task.WaitAsync(ct);
    }

    public static bool Terminal(DeployStatus s) => s is DeployStatus.Live or DeployStatus.Failed or DeployStatus.Superseded or DeployStatus.Cancelled;

    public void Cancel(string id)
    {
        var d = _store.Deployments.Get(id);
        if (Terminal(d.Status)) throw new Refusal($"This deployment already finished: {Text.Enum(d.Status)}.", 409);
        if (d.Status == DeployStatus.Building && d.BuiltOn is { } n) _hub.Send(n, new CancelBuild(id));
        if (d.Status == DeployStatus.Rolling) throw new Refusal("The new release is already starting. Roll back once it is live, or stop the service.", 409);
        Finish(d, DeployStatus.Cancelled, "Cancelled.");
    }

    // ── State machine ───────────────────────────────────────────────────────

    public void Pump()
    {
        foreach (var d in _store.Deployments.All.Where(d => d.Status == DeployStatus.Queued).OrderBy(d => d.CreatedAt).ToList())
        {
            try { Begin(d); }
            catch (Refusal e) { Finish(d, DeployStatus.Failed, e.Message); }
            catch (Exception e) { Log.Error("deploy", d.Id, e); Finish(d, DeployStatus.Failed, "Internal error: " + e.Message); }
        }
    }

    private void Begin(Deployment d)
    {
        lock (_gate)
        {
            if (_store.Deployments.Find(d.Id)?.Status != DeployStatus.Queued) return;
            if (_store.Services.Find(d.ServiceId) is not { } s) { Finish(d, DeployStatus.Cancelled, "The service was deleted."); return; }
            if (s.Moving is not null) { AppendLog(d.Id, "Waiting for the service to arrive on its new server."); return; }
            if (_store.Deployments.All.Any(o => o.ServiceId == s.Id && o.Status == DeployStatus.Rolling)) return; // picked up when that one settles

            var place = _scheduler.Place(s);
            if (place.Overcommitted) { AppendLog(d.Id, "No server has comfortable room for this. Placing it on the least loaded one."); Overcommitted?.Invoke(s); }
            var image = s.Source.Type == SourceType.Image ? s.Source.Image ?? throw new Refusal("The service has no image set.") : null;
            if (d.Image is null && image?.Contains("@sha256:", StringComparison.Ordinal) == true) d = d with { Image = image };
            var ready = d.Image is not null || d.Site is not null || s.Source.Type == SourceType.Compose;
            if (ready)
            {
                Roll(d, s, place.Nodes);
                return;
            }

            var builder = place.Nodes.FirstOrDefault(_hub.IsConnected) ?? _hub.ConnectedNodes.FirstOrDefault();
            if (builder is null) { AppendLog(d.Id, "Waiting for a node to come online."); return; }
            var token = GitCredential(s.Source);
            var previous = _store.Deployments.All.Where(x => x.ServiceId == s.Id && x.UploadBlob is not null).MaxBy(x => x.Number)?.UploadBlob;
            var upload = d.UploadBlob ?? (s.Source.Type == SourceType.Upload ? previous : null);
            if (s.Source.Type == SourceType.Upload && upload is null) throw new Refusal("Nothing has been uploaded yet. Run `adj up` in the project folder.");
            var next = _store.Deployments.Put(d with { Status = DeployStatus.Building, BuiltOn = builder, StartedAt = DateTimeOffset.UtcNow, UploadBlob = upload });
            var env = s.Env.Where(e => !e.Secret).Select(e => $"{e.Key}={_planner.Resolve(s, e.Value, builder, [])}").ToList();
            _hub.Send(builder, new BuildRequest
            {
                DeploymentId = d.Id, ServiceId = s.Id, ServiceName = s.Name, Project = s.Project, Image = image, Repo = s.Source.Repo, Ref = d.Ref ?? s.Source.Branch, Commit = d.Commit, RepoToken = token, UploadBlob = upload,
                Path = s.Source.Path, Build = s.Build, Kind = s.Kind, Env = env, Export = _store.Nodes.Count > 1, /* a copy off the build node is what makes failover possible */ Registries = [.. _store.Settings.Registries.Select(r => r with { Password = _vault.Unseal(r.Password) })],
            });
            if (image is null) AppendLog(d.Id, $"Building on {_store.Nodes.Find(builder)?.Name}");
            _ = next;
        }
    }

    /// <summary>
    /// Whoever may create services picks the repository address, and the credential travels to that address. So each
    /// credential is tied to one host; otherwise "deploy from my server with your token" would give it away.
    /// </summary>
    internal string? GitCredential(Source source)
    {
        if (source.Credential is not { Length: > 0 } name) return null;
        var settings = _store.Settings;
        if (name is "hetzner" or "cloudflare" or "anthropic" or "s3") throw new Refusal($"'{name}' is not a git credential.");
        if (!settings.Secrets.TryGetValue(name, out var value)) throw new Refusal($"There is no stored credential '{name}'. An owner can add it with secret.set.");
        var allowed = settings.SecretHosts.GetValueOrDefault(name) ?? name switch { "github" => "github.com", "gitlab" => "gitlab.com", "bitbucket" => "bitbucket.org", "codeberg" => "codeberg.org", _ => null }
            ?? throw new Refusal($"Say which host may receive '{name}': secret.set name={name} value=… host=git.example.com");
        if (!Uri.TryCreate(source.Repo, UriKind.Absolute, out var uri) || !string.Equals(uri.Host, allowed, StringComparison.OrdinalIgnoreCase)) throw new Refusal($"The credential '{name}' is only sent to {allowed}.");
        return _vault.Unseal(value);
    }

    private void OnBuildDone(string node, BuildDone b)
    {
        if (_store.Deployments.Find(b.DeploymentId) is not { Status: DeployStatus.Building } d) return;
        d = _store.Deployments.Put(d with { Commit = b.Commit ?? d.Commit, CommitMessage = b.CommitMessage ?? d.CommitMessage, Detected = b.Detected ?? d.Detected, BuiltAt = DateTimeOffset.UtcNow });
        if (!b.Ok) { AppendLog(d.Id, b.Error ?? "Build failed."); Finish(d, DeployStatus.Failed, b.Error ?? "Build failed."); return; }
        if (_store.Services.Find(d.ServiceId) is not { } s) { Finish(d, DeployStatus.Cancelled, "The service was deleted."); return; }
        if (s.Source.Type != SourceType.Image) AppendLog(d.Id, $"Built in {Text.Span(DateTimeOffset.UtcNow - (d.StartedAt ?? d.CreatedAt))}");
        d = d with { Image = b.Image, Site = b.Site, DetectedPort = b.Port };
        // A repository can turn out to be a static site, or stop being one.
        var kind = b.Site is not null ? ServiceKind.Static : s.Kind == ServiceKind.Static ? ServiceKind.App : s.Kind;
        lock (_gate) Roll(d, s with { Kind = kind }, _scheduler.Place(kind == s.Kind ? s : s with { Kind = kind, Placement = [] }).Nodes);
    }

    private void Roll(Deployment d, Service s, IReadOnlyList<string> nodes)
    {
        try { _planner.Check(s, d, nodes); }
        catch (Exception e) { Fail(d, e.Message); return; }
        d = _store.Deployments.Put(d with { Status = DeployStatus.Rolling, StartedAt = d.StartedAt ?? DateTimeOffset.UtcNow });
        AppendLog(d.Id, $"Rolling out to {string.Join(", ", nodes.Distinct().Select(n => _store.Nodes.Find(n)?.Name ?? n))}");
        _store.Services.Edit(s.Id, x => _planner.Moved(x, nodes) with { Kind = s.Kind, ActiveDeployment = d.Id, Stopped = false });
        _planner.Push();
        var limit = TimeSpan.FromSeconds(s.Health.GraceSeconds) + TimeSpan.FromMinutes(20); // pulls can be slow
        _ = Task.Delay(limit).ContinueWith(_ =>
        {
            if (_store.Deployments.Find(d.Id) is { Status: DeployStatus.Rolling } stuck) Fail(stuck, "The nodes did not report a result in time.");
        }, TaskScheduler.Default);
    }

    /// <summary>Looks at what nodes report and decides whether a rolling deployment is done.</summary>
    private void Settle(string serviceId)
    {
        if (_store.Services.Find(serviceId) is not { ActiveDeployment: { } active } s) return;
        if (_store.Deployments.Find(active) is not { Status: DeployStatus.Rolling } d) return;
        var mine = _hub.StatusOf(serviceId).Where(x => s.Placement.Contains(x.Node) && x.Status.DeploymentId == active).ToList();
        var failed = mine.FirstOrDefault(x => x.Status.State == RunState.Failed);
        if (failed.Status is { } bad)
        {
            if (bad.Logs is { Length: > 0 }) AppendLog(d.Id, "Last output of the new release:\n" + bad.Logs.TrimEnd());
            Fail(d, bad.Error ?? "The new release did not start.");
            return;
        }
        if (s.Placement.Distinct().All(n => mine.Any(x => x.Node == n && x.Status.State is RunState.Running or RunState.Asleep && x.Status.Serving == active)))
        {
            AppendLog(d.Id, $"Live after {Text.Span(DateTimeOffset.UtcNow - d.CreatedAt)}");
            Finish(d, DeployStatus.Live, null);
        }
    }

    private void Fail(Deployment d, string error)
    {
        lock (_gate)
        {
            var previous = _store.Deployments.All.Where(x => x.ServiceId == d.ServiceId && x.Status == DeployStatus.Live && x.Number < d.Number).MaxBy(x => x.Number);
            if (previous is not null)
            {
                AppendLog(d.Id, $"Release {previous.Number} keeps serving.");
                _store.Services.Edit(d.ServiceId, s => s.ActiveDeployment == d.Id ? s with { ActiveDeployment = previous.Id } : s);
            }
            AppendLog(d.Id, error);
            Finish(d, DeployStatus.Failed, error);
        }
        _planner.Push();
    }

    private void Finish(Deployment d, DeployStatus status, string? error)
    {
        var done = _store.Deployments.Edit(d.Id, x => x with { Status = status, Error = status == DeployStatus.Failed ? error : null, FinishedAt = DateTimeOffset.UtcNow, StartedAt = x.StartedAt ?? DateTimeOffset.UtcNow });
        if (done is null) return;
        if (_waiters.TryRemove(d.Id, out var list)) lock (list) foreach (var w in list) w.TrySetResult(done);
        Finished?.Invoke(done);
        _ = Task.Run(Pump);
    }

    /// <summary>Thirty releases of history per service is plenty; images beyond the newest three are pruned on the node anyway.</summary>
    private void Trim(string serviceId)
    {
        foreach (var old in _store.Deployments.All.Where(d => d.ServiceId == serviceId && Terminal(d.Status)).OrderByDescending(d => d.Number).Skip(30).ToList())
        {
            if (_store.Services.Find(serviceId)?.ActiveDeployment == old.Id) continue;
            _store.Deployments.Remove(old.Id);
            File.Delete(LogPath(old.Id));
        }
    }

    /// <summary>After a restart: queued work continues, and builds whose node forgot them are queued again.</summary>
    public void Resume()
    {
        foreach (var d in _store.Deployments.All.Where(d => d.Status == DeployStatus.Building && d.BuiltOn == Planner.LocalNode).ToList())
        {
            AppendLog(d.Id, "The control plane restarted. Building again.");
            _store.Deployments.Put(d with { Status = DeployStatus.Queued });
        }
        Pump();
    }
}
