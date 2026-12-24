using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Adjutant.Server;

public sealed partial class Actions
{
    private static readonly ArgsJson A = ArgsJson.Default;


    private void RegisterServices()
    {
        Add("service.list", Risk.Read, "List services with state, load and address", A.ListServicesArgs, (c, a) =>
        {
            var rows = c.Visible.Where(s => a.Project is null || s.Project == a.Project).Select(s => (s, st: _c.Hub.Summary(s))).Where(x => a.State is null || Text.Enum(x.st.State) == a.State).ToList();
            return new Reply(Text.Table(["service", "state", "replicas", "cpu", "memory", "req/s", "address"], rows.Select(x =>
            {
                var m = _c.Metrics.Latest(x.s.Id);
                return new[] { $"{x.s.Project}/{x.s.Name}", Text.Enum(x.st.State), x.s.Kind is ServiceKind.Static ? "edge" : $"{x.st.Running}/{x.s.Replicas}", m is null ? "-" : $"{m[0] / 10:0.#}%", m is null ? "-" : $"{m[1]:0}/{x.s.MemoryMb} MB", m is null ? "-" : $"{m[2]:0.##}", x.s.Domains.FirstOrDefault()?.Host ?? (x.s.Engine ?? "-") };
            })), new JsonArray([.. rows.Select(x => (JsonNode?)_c.ServiceView(x.s))]));
        });

        Add("service.get", Risk.Read, "Everything about one service: configuration, state, recent releases", A.ServiceArgs, (c, a) => { var s = c.Service(a.Service); return new Reply(DescribeService(s), _c.ServiceView(s, c.MaySeeSecrets)); });

        Add("service.create", Risk.Write, "Create a service from an image, a git repository, or an upload, and deploy it", A.CreateArgs, async (c, a) =>
        {
            var name = Ids.Slug(a.Name);
            var project = c.Project(a.Project);
            var source = a.Image is not null ? new Source { Type = SourceType.Image, Image = c.Image(a.Image) }
                : a.Repo is not null ? new Source { Type = SourceType.Git, Repo = CleanRepo(a.Repo), Branch = a.Branch, Path = a.Path, Credential = a.Credential }
                : a.Upload ? new Source { Type = SourceType.Upload, Path = a.Path }
                : throw new Refusal("Say where the service comes from: image, repo, or upload=true.");
            var s = NewService(project, name, ServiceKind.App, source);
            s = Merge(s, Own(c, a));
            if (a.Domain != "none") s = s with { Domains = [new Domain { Host = Claim(c, Host(a.Domain, s), "/", s.Id), Generated = a.Domain is null }] };
            Save(s, project);
            if (!a.Deploy || a.Upload) return new Reply($"Created {project}/{name}.{(a.Upload ? " Upload its source with `adj up`, or PUT a .tar.gz to /api/upload and pass the id to service.deploy." : "")}", _c.ServiceView(s), $"Created {project}/{name}.");
            return await Finish(c, _c.Deployer.Start(s, c.Actor, "Created"), a.Wait, $"Created {project}/{name}.");
        });

        Add("service.update", Risk.Write, "Change configuration and roll it out. Unmentioned fields stay as they are", A.UpdateArgs, async (c, a) =>
        {
            var before = c.Service(a.Service);
            var after = Merge(before, Own(c, a));
            if (a.Image is not null) after = after with { Source = after.Source with { Type = SourceType.Image, Image = c.Image(a.Image) } };
            if (a.Repo is not null) after = after with { Source = after.Source with { Type = SourceType.Git, Repo = CleanRepo(a.Repo) } };
            if (a.Branch is not null || a.Path is not null || a.Credential is not null) after = after with { Source = after.Source with { Branch = a.Branch ?? after.Source.Branch, Path = a.Path ?? after.Source.Path, Credential = a.Credential ?? after.Source.Credential } };
            if (after.Volumes.Count > 0 && after.Replicas > 1) throw new Refusal("A service with volumes can only run one replica: its data lives on one node.");
            if (after.Kind == ServiceKind.Compose)
            {
                // Variables end up in mounts and image names, so a stack that can control the server is agreed to again.
                var reach = ComposeRenderer.ReachOf(after, _c.Vault);
                c.MayReach(reach);
                after = after with { Source = after.Source with { Reach = reach.Count == 0 ? null : reach } };
            }
            // Where it runs is not for this action to say, and may have changed meanwhile.
            after = _c.Store.Services.Edit(before.Id, x => after with { OldCopy = x.OldCopy, Placement = x.Placement, Leaving = x.Leaving, Moving = x.Moving, Stopped = x.Stopped, ActiveDeployment = x.ActiveDeployment, Node = a.Node is null ? x.Node : after.Node })!;
            var did = $"Changed {Changes(a)} of {after.Project}/{after.Name}.";
            if (!a.Apply || before.ActiveDeployment is null) return new Reply($"Saved {after.Project}/{after.Name}. It takes effect with the next deployment.", null, did);
            var rebuild = after.Build != before.Build || after.Source != before.Source && a.Image is null;
            if (rebuild) return await Finish(c, _c.Deployer.Start(after, c.Actor, "Build settings changed"), a.Wait, did);
            var replace = a.Env is not null || a.Port is not null || a.MemoryMb is not null || a.Cpu is not null || a.Volumes is not null || a.PublishPorts is not null || a.HealthPath is not null || a.Command is not null || a.Image is not null || a.Node is not null;
            if (!replace) { Reschedule(after, before); return new Reply($"Updated {after.Project}/{after.Name}.", null, did); }
            var current = _c.Store.Deployments.Find(before.ActiveDeployment);
            return await Finish(c, _c.Deployer.Start(after, c.Actor, "Configuration changed", reuse: a.Image is null ? current : null), a.Wait, did);
        });

        Add("service.deploy", Risk.Write, "Build and release the current source. The old release keeps serving until the new one is healthy", A.DeployArgs, async (c, a) =>
        {
            var s = c.Service(a.Service);
            if (c.Image(a.Image) is { } asked)
            {
                var image = asked.Contains('/') || asked.Contains(':') ? asked : Node.Docker.SplitImage(s.Source.Image ?? throw new Refusal("This service is not image-based.")).Name + ":" + asked;
                s = _c.Store.Services.Edit(s.Id, x => x with { Source = x.Source with { Type = SourceType.Image, Image = image } })!;
            }
            return await Finish(c, _c.Deployer.Start(s, c.Actor, a.Ref is null ? "Deployed by hand" : $"Deployed {a.Ref}", a.Ref, upload: a.Upload), a.Wait, $"Started a release of {s.Project}/{s.Name}{(a.Image ?? a.Ref) switch { null => "", var w => $" from {w}" }}.");
        });

        Add("service.rollback", Risk.Write, "Return to an earlier release. Uses the kept image, so nothing is rebuilt", A.RollbackArgs, async (c, a) =>
        {
            var s = c.Service(a.Service);
            var current = s.ActiveDeployment is { } id ? _c.Store.Deployments.Find(id) : null;
            var good = _c.Store.Deployments.All.Where(d => d.ServiceId == s.Id && d.Status == DeployStatus.Live && d.Id != current?.Id && (d.Image, d.Site) != (current?.Image, current?.Site)).OrderByDescending(d => d.Number).ToList();
            var target = a.Release is { } n ? _c.Store.Deployments.All.FirstOrDefault(d => d.ServiceId == s.Id && d.Number == n) ?? throw new Refusal($"There is no release {n}.", 404) : good.FirstOrDefault(d => d.Number < (current?.Number ?? int.MaxValue)) ?? throw new Refusal("There is no earlier release with a different image to return to.", 409);
            if (target.Image is null && target.Site is null) throw new Refusal($"Release {target.Number} never produced an image.", 409);
            return await Finish(c, _c.Deployer.Start(s, c.Actor, $"Rolled back to release {target.Number}", reuse: target), a.Wait, $"Rolled {s.Project}/{s.Name} back to release {target.Number}.");
        });

        Add("service.restart", Risk.Write, "Restart containers one at a time", A.ServiceArgs, async (c, a) =>
        {
            var s = c.Settled(a.Service);
            foreach (var n in s.Placement.Distinct()) { var r = await _c.Hub.Run(n, new RunTask { TaskId = Ids.New("task"), Kind = "restart", ServiceId = s.Id, TimeoutSeconds = 180 }, c.Ct); if (!r.Ok) throw new Refusal(r.Output); }
            return $"Restarted {s.Project}/{s.Name}.";
        });

        Add("service.stop", Risk.Write, "Stop a service and keep its configuration and data", A.ServiceArgs, (c, a) => { var s = c.Settled(a.Service); _c.Store.Services.Edit(s.Id, x => x with { Stopped = true }); _c.Planner.Push(); return $"Stopped {s.Project}/{s.Name}."; });

        Add("service.start", Risk.Write, "Start a stopped service, or wake a sleeping one", A.ServiceArgs, async (c, a) =>
        {
            var s = c.Settled(a.Service);
            if (s.ActiveDeployment is null) return await Finish(c, _c.Deployer.Start(s, c.Actor, "Started"), true, $"Started {s.Project}/{s.Name}.");
            var wake = !s.Stopped && _c.Hub.Summary(s).State == RunState.Asleep;
            _c.Store.Services.Edit(s.Id, x => x with { Stopped = false });
            _c.Planner.Push();
            if (wake) foreach (var n in s.Placement.Distinct()) await _c.Hub.Run(n, new RunTask { TaskId = Ids.New("task"), Kind = "wake", ServiceId = s.Id, TimeoutSeconds = 60 }, c.Ct);
            return $"{(wake ? "Woke" : "Started")} {s.Project}/{s.Name}.";
        });

        Add("service.scale", Risk.Write, "Set the number of replicas", A.ScaleArgs, (c, a) =>
        {
            var s = c.Settled(a.Service);
            if (a.Replicas is < 1 or > 20) throw new Refusal("Replicas must be between 1 and 20. Use service.stop to turn a service off.");
            if (a.Replicas > 1 && !Fleet.Movable(s)) throw new Refusal($"{s.Name} keeps data on one node, so it cannot have more than one replica.");
            var after = _c.Store.Services.Edit(s.Id, x => x with { Replicas = a.Replicas })!;
            Reschedule(after, s);
            return $"Scaled {s.Project}/{s.Name} from {s.Replicas} to {Text.Plural(a.Replicas, "replica")}.";
        });

        Add("service.move", Risk.Write, "Move a service to another node. Without data nobody notices; with data it stands still while its files travel, and stays put if anything goes wrong", A.MoveArgs, async (c, a) =>
        {
            var s = c.Settled(a.Service);
            var n = _c.FindNode(a.Node);
            if (Fleet.Movable(s))
            {
                if (a.OldCopy) throw new Refusal($"{s.Name} keeps no data, so there is no old copy of it.", 409);
                Reschedule(_c.Store.Services.Edit(s.Id, x => x with { Node = n.Id })!, s);
                return $"Moving {s.Project}/{s.Name} to {n.Name}.";
            }
            _c.Mover.Check(s, n, a.OldCopy);
            if (a.OldCopy) c.MayLose($"put {s.Project}/{s.Name} back to its data from {s.OldCopy!.At:yyyy-MM-dd HH:mm} UTC and leave what was written since on {_c.Store.Nodes.Find(s.Placement[0])?.Name}");
            var work = _c.Background(ct => _c.Mover.Move(s.Id, x => x.Placement.Contains(n.Id) ? null : n, c.Actor, ct, a.OldCopy)); // a caller that hangs up does not leave it halfway
            return new Reply(a.Wait ? await work.WaitAsync(c.Ct) : $"Moving {s.Project}/{s.Name} to {n.Name}. It works on until {n.Name} is ready, then stands still while its files travel.", null, "");
        });

        Add("service.delete", Risk.Destructive, "Delete a service. Volumes are kept unless deleteData is true", A.DeleteServiceArgs, async (c, a) =>
        {
            var s = c.Settled(a.Service);
            var users = _c.Planner.Dependants(s).ToList();
            if (users.Count > 0) throw new Refusal($"{string.Join(", ", users.Select(u => u.Name))} still refer{(users.Count == 1 ? "s" : "")} to {s.Name} in their environment. Change that first.", 409);
            await _c.DeleteService(s, a.DeleteData, c.Ct);
            return $"Deleted {s.Project}/{s.Name}{(a.DeleteData ? " and its data" : s.KeepsData ? "; its data is kept on the server" : "")}.";
        });

        // ── Looking inside ──────────────────────────────────────────────────

        Add("service.logs", Risk.Read, "Read container output", A.LogsArgs, async (c, a) =>
        {
            var s = c.Service(a.Service);
            var text = await _c.Logs(s, Math.Clamp(a.Tail, 1, 2000), a.Grep, Since(a.Since), c.Ct);
            return new Reply(text.Length == 0 ? "No output." : text, new JsonObject { ["logs"] = text });
        });

        Add("service.traffic", Risk.Read, "The most recent HTTP requests, with status and timing", A.TrafficArgs, async (c, a) =>
        {
            var s = c.Service(a.Service);
            // Any node may have received the requests, so ask them all.
            var parts = await Task.WhenAll(_c.Hub.ConnectedNodes.Select(n => _c.Hub.Run(n, new RunTask { TaskId = Ids.New("task"), Kind = "traffic", ServiceId = s.Id, Command = a.ErrorsOnly ? "errors" : "all", TimeoutSeconds = 10 }, c.Ct)));
            var text = string.Join("\n", parts.Where(p => p.Ok && p.Output != "(none)").Select(p => p.Output));
            return text.Length == 0 ? (a.ErrorsOnly ? "No failed requests in the last few hundred." : "No requests since the edge started.") : text;
        });

        Add("service.exec", Risk.Destructive, "Run a shell command inside the container", A.ExecArgs, async (c, a) =>
        {
            var s = c.Service(a.Service);
            if (s.Kind == ServiceKind.Static) throw new Refusal("A static site has no container to run commands in.");
            var node = s.Placement.FirstOrDefault() ?? throw new Refusal("The service is not placed on a node yet.", 409);
            var r = await _c.Hub.Run(node, new RunTask { TaskId = Ids.New("task"), Kind = "exec", ServiceId = s.Id, Command = a.Command, Engine = a.Container, TimeoutSeconds = Math.Clamp(a.TimeoutSeconds, 1, 600) }, c.Ct);
            return new Reply($"exit {r.ExitCode}\n{r.Output}".TrimEnd(), new JsonObject { ["exitCode"] = r.ExitCode, ["output"] = r.Output }, $"Ran {Program(a.Command)} inside {s.Project}/{s.Name}{(r.ExitCode == 0 ? "" : $", which ended with exit code {r.ExitCode}")}.");
        });

        Add("service.diagnose", Risk.Read, "Collect everything needed to explain a problem: state, last failure, incidents, errors, metrics, logs", A.ServiceArgs, async (c, a) => new Reply(await Diagnose(c, c.Service(a.Service))));

        Add("metrics.get", Risk.Read, "CPU, memory, traffic and latency over time for a service or node", A.MetricsArgs, (c, a) =>
        {
            var node = _c.Store.Nodes.All.FirstOrDefault(n => n.Id == a.Subject || n.Name == a.Subject);
            var id = node?.Id ?? c.Service(a.Subject).Id;
            var r = _c.Metrics.Range(id, Window(a.Window));
            var names = node is not null ? new[] { "cpu %", "memory MB", "disk GB", "in KB/s", "out KB/s", "load", "memory pressure %", "io pressure %" } : ["cpu milli", "memory MB", "req/s", "errors %", "p50 ms", "p95 ms", "running"];
            var text = r.T.Length == 0 ? "No samples in this window yet." : Text.Table(["metric", "now", "average", "peak"], names.Take(r.V.Length).Select((n, i) => { var ok = r.V[i].Where(x => !float.IsNaN(x)).DefaultIfEmpty().ToList(); return new[] { n, $"{ok[^1]:0.##}", $"{ok.Average():0.##}", $"{ok.Max():0.##}" }; }));
            return new Reply(text, Metrics.ToJson(r));
        });

        // ── Addresses, jobs, releases ───────────────────────────────────────

        Add("domain.add", Risk.Write, "Give a service a hostname, or change one it has. HTTPS is arranged automatically", A.DomainArgs, (c, a) =>
        {
            var s = c.Service(a.Service);
            var host = CleanHost(a.Host);
            var path = a.Path.StartsWith('/') ? a.Path : "/" + a.Path;
            Claim(c, host, path, s.Id);
            var old = s.Domains.FirstOrDefault(x => x.Host == host && x.PathPrefix == path);
            var auth = a.BasicAuth is "" ? null : a.BasicAuth?.Split(':', 2) is [var u, var p] ? $"{u}:{Secrets.Sha256(p)}" : a.BasicAuth is null ? old?.BasicAuth : throw new Refusal("basicAuth must look like user:password.");
            if (a.RateLimit is < 0 or > 1_000_000) throw new Refusal("rateLimit counts requests per minute, from 0 (no limit) to 1000000.");
            // What is not mentioned stays as it was; an empty text or 0 clears it.
            var d = (old ?? new Domain { Host = host, PathPrefix = path, ComposeService = s.Domains.FirstOrDefault()?.ComposeService }) with { BasicAuth = auth, RateLimit = a.RateLimit ?? old?.RateLimit ?? 0 };
            if (a.Port is { } port) d = d with { Port = port == 0 ? null : port };
            if (a.Container is { } container) d = d with { ComposeService = container.Length == 0 ? null : container };
            if (a.RedirectTo is { } to) d = d with { RedirectTo = to.Length == 0 ? null : to };
            _c.Store.Services.Edit(s.Id, x => x with { Domains = [.. x.Domains.Where(o => o.Host != host || o.PathPrefix != path), d] });
            _c.DomainsChanged();
            var ips = string.Join(" or ", _c.Store.Nodes.All.Where(n => n.Ip.Length > 0).Select(n => n.Ip));
            if (old is not null) return $"Changed {host}{(path == "/" ? "" : path)} on {s.Project}/{s.Name}.{(d.RateLimit > 0 ? $" One client may make {d.RateLimit} requests per minute." : "")}";
            return new Reply($"{host} now leads to {s.Project}/{s.Name}.{(_c.Store.Settings.DnsZoneId is null && ips.Length > 0 ? $" Point its DNS A record at {ips}." : "")}", null, $"{host} now leads to {s.Project}/{s.Name}.");
        });

        Add("domain.remove", Risk.Write, "Remove a hostname from a service", A.DomainArgs, (c, a) =>
        {
            var s = c.Service(a.Service);
            if (s.Domains.All(d => d.Host != a.Host)) throw new Refusal($"{s.Name} does not use {a.Host}.", 404);
            _c.Store.Services.Edit(s.Id, x => x with { Domains = [.. x.Domains.Where(d => d.Host != a.Host || a.Path != "/" && d.PathPrefix != a.Path)] });
            _c.DomainsChanged();
            return $"Removed {a.Host} from {s.Project}/{s.Name}.";
        });

        Add("job.set", Risk.Write, "Create or change a scheduled command", A.JobArgs, (c, a) =>
        {
            var s = c.Service(a.Service);
            c.MayReach(s.Source.Reach ?? []);
            var next = Cron.Parse(a.Schedule).Next(DateTimeOffset.UtcNow) ?? throw new Refusal("That schedule never happens.");
            _c.Store.Services.Edit(s.Id, x => x with { Jobs = [.. x.Jobs.Where(j => j.Name != a.Name), new CronJob { Name = a.Name, Schedule = a.Schedule, Command = a.Command, Paused = a.Paused, LastRun = x.Jobs.FirstOrDefault(j => j.Name == a.Name)?.LastRun }] });
            return $"Job '{a.Name}' on {s.Project}/{s.Name} {(a.Paused ? "is paused" : $"runs next at {next:yyyy-MM-dd HH:mm} UTC")}.";
        });
        Add("job.run", Risk.Write, "Run a scheduled command now", A.JobRefArgs, async (c, a) => { var s = c.Service(a.Service); var j = s.Jobs.FirstOrDefault(j => j.Name == a.Name) ?? throw new Refusal($"No job '{a.Name}'. This service has: {string.Join(", ", s.Jobs.Select(x => x.Name))}.", 404); var r = await _c.RunJob(s, j, c.Ct); return new Reply($"exit {r.ExitCode}\n{r.Output}".TrimEnd(), null, $"Ran job '{j.Name}' of {s.Project}/{s.Name}{(r.ExitCode == 0 ? "" : $", which ended with exit code {r.ExitCode}")}."); });
        Add("job.delete", Risk.Write, "Delete a scheduled command", A.JobRefArgs, (c, a) => { var s = c.Service(a.Service); _c.Store.Services.Edit(s.Id, x => x with { Jobs = [.. x.Jobs.Where(j => j.Name != a.Name)] }); return $"Deleted job '{a.Name}'."; });

        Add("deployment.list", Risk.Read, "Releases of a service, newest first", A.ServiceArgs, (c, a) =>
        {
            var s = c.Service(a.Service);
            var list = _c.Store.Deployments.All.Where(d => d.ServiceId == s.Id).OrderByDescending(d => d.Number).ToList();
            return new Reply(Text.Table(["release", "status", "when", "took", "by", "what"], list.Select(d => new[] { d.Number.ToString() + (d.Id == s.ActiveDeployment ? "*" : ""), Text.Enum(d.Status), Text.Ago(d.CreatedAt), d.FinishedAt is { } f ? Text.Span(f - d.CreatedAt) : "…", d.By.Name, Text.Clip(d.Error ?? d.CommitMessage ?? d.Reason, 90) })), J.Array(list, J.Wire.Deployment));
        });
        Add("deployment.log", Risk.Read, "Build and rollout log of a release", A.IdArgs, (c, a) =>
        {
            var d = _c.Store.Deployments.Get(a.Id);
            c.Service(d.ServiceId);
            var log = _c.Deployer.ReadLog(d.Id);
            return new Reply(log, new JsonObject { ["log"] = log });
        });
        Add("deployment.cancel", Risk.Write, "Cancel a waiting or building release", A.IdArgs, (c, a) => { c.Service(_c.Store.Deployments.Get(a.Id).ServiceId); _c.Deployer.Cancel(a.Id); return "Cancelled."; });
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

    /// <summary>A token inside the address would be shown to everybody who can see the service.</summary>
    private static string CleanRepo(string repo) => Uri.TryCreate(repo, UriKind.Absolute, out var u) && u.UserInfo.Length > 0 && u.Scheme is "http" or "https" ? throw new Refusal("Leave the credential out of the repository address. Store it with secret.set and name it in 'credential'.") : repo;

    private Service NewService(string project, string name, ServiceKind kind, Source source)
    {
        if (name.Length < 1) throw new Refusal("The service needs a name.");
        if (_c.Store.Services.All.Any(s => s.Project == project && s.Name == name)) throw new Refusal($"{project}/{name} already exists. Use service.update to change it.", 409);
        var taken = _c.Store.Services.All.Select(s => s.LinkPort).ToHashSet();
        var port = 20000;
        while (taken.Contains(port)) port++;
        return new Service { Id = Ids.New("svc"), Project = project, Name = name, Kind = kind, Source = source, LinkPort = port, WebhookSecret = Secrets.Token(20), CreatedAt = DateTimeOffset.UtcNow };
    }

    private void Save(Service s, string project)
    {
        if (_c.Store.Projects.All.All(p => p.Name != project)) _c.Store.Projects.Put(new Project { Id = Ids.New("prj"), Name = project, CreatedAt = DateTimeOffset.UtcNow });
        _c.Store.Services.Put(s);
        _c.DomainsChanged();
    }

    /// <summary>Checks that this address is free, and that a token for one project does not take a part of another's.</summary>
    private string Claim(Call c, string host, string path, string? service)
    {
        if (_c.Planner.PanelHosts(_c.Store.Settings).Contains(host)) throw new Refusal($"{host} is the address of Adjutant itself.", 409);
        var others = _c.Store.Services.All.Where(x => x.Id != service && x.Domains.Any(d => d.Host == host)).ToList();
        if (others.FirstOrDefault(x => x.Domains.Any(d => d.Host == host && d.PathPrefix == path)) is { } owner) throw new Refusal($"{host}{(path == "/" ? "" : path)} already belongs to {owner.Project}/{owner.Name}.", 409);
        if (c.Token?.Project is { } p && others.Any(x => x.Project != p)) throw new Refusal($"{host} belongs to another project.", 403);
        return host;
    }

    /// <summary>What only this caller's rights decide: a token for one project may not read another's variables.</summary>
    private static T Own<T>(Call c, T a) where T : ServiceFields
    {
        if (c.Token?.Project is { } p)
        {
            foreach (var (k, v) in a.Env ?? []) if (v is not null && Planner.Mentions(v).Any(x => x is not null && x != p)) throw new Refusal($"{k} refers to another project; this token is limited to '{p}'.", 403);
        }
        return a;
    }

    private string Host(string? asked, Service s)
    {
        if (asked is { Length: > 0 }) return CleanHost(asked);
        var host = s.Name == s.Project || s.Project == "main" ? $"{s.Name}.{_c.Planner.BaseDomain()}" : $"{s.Name}-{s.Project}.{_c.Planner.BaseDomain()}";
        return _c.Planner.PanelHosts(_c.Store.Settings).Contains(host) || _c.Store.Services.All.Any(x => x.Id != s.Id && x.Domains.Any(d => d.Host == host)) ? $"{s.Name}-{s.Project}-{Ids.New("x", 4)[2..]}.{_c.Planner.BaseDomain()}" : host;
    }

    [GeneratedRegex(@"^(\*\.)?([a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?\.)*[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?$")]
    private static partial Regex HostName();

    private static string CleanHost(string h)
    {
        h = h.Trim().ToLowerInvariant();
        if (h.Contains("://", StringComparison.Ordinal)) h = h.Split("://")[1];
        h = h.Split('/')[0].Split(':')[0];
        return HostName().IsMatch(h) ? h : throw new Refusal($"'{h}' is not a valid hostname.");
    }

    private IReadOnlyList<EnvVar> MergeEnv(IReadOnlyList<EnvVar> current, Dictionary<string, string?> changes)
    {
        var next = current.ToList();
        foreach (var (key, value) in changes)
        {
            if (key.Length == 0 || key.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '.' or '-')) || char.IsAsciiDigit(key[0])) throw new Refusal($"'{key}' is not a valid variable name.");
            var i = next.FindIndex(e => e.Key == key);
            if (value is null) { if (i >= 0) next.RemoveAt(i); continue; }
            // Sealed by name, unless it merely points at a neighbour and holds no secret itself.
            var secret = i >= 0 && next[i].Secret || Redaction.IsSecret(key, value);
            var v = new EnvVar { Key = key, Value = secret ? _c.Vault.Seal(value) : value, Secret = secret };
            if (i >= 0) next[i] = v; else next.Add(v);
        }
        return next;
    }

    private Service Merge(Service s, ServiceFields a)
    {
        static int Between(int v, int lo, int hi, string what) => v >= lo && v <= hi ? v : throw new Refusal($"{what} must be between {lo} and {hi}.");
        if (a.Port is { } p) s = s with { Port = Between(p, 0, 65535, "port") };
        if (a.MemoryMb is { } m) s = s with { MemoryMb = Between(m, 16, 1 << 20, "memoryMb") };
        if (a.Cpu is { } cpu) s = s with { Cpu = cpu is > 0 and <= 256 ? cpu : throw new Refusal("cpu must be above 0.") };
        if (a.Replicas is { } r) s = s with { Replicas = Between(r, 1, 20, "replicas") };
        if (a.Env is { } env) s = s with { Env = MergeEnv(s.Env, env) };
        if (a.Volumes is { } vols)
        {
            foreach (var (n, path) in vols) { if (Ids.Slug(n) != n) throw new Refusal($"Volume name '{n}' may only contain lowercase letters, digits and dashes."); if (!path.StartsWith('/')) throw new Refusal($"Volume '{n}' needs an absolute path inside the container."); }
            s = s with { Volumes = [.. vols.Select(v => new Volume(v.Key, v.Value))], Backup = s.Backup ?? (vols.Count > 0 ? BackupPolicy.Files : null) };
        }
        if (a.PublishPorts is { } ports) s = s with { Ports = [.. ports.Select(x => new PublishedPort(int.TryParse(x.Key, out var h) ? Between(h, 1, 65535, "host port") : throw new Refusal($"'{x.Key}' is not a port."), Between(x.Value, 1, 65535, "container port")))] };
        if (a.HealthPath is { Length: > 0 } hp && hp[0] != '/') throw new Refusal("healthPath starts with a slash, like /healthz.");
        if (a.HealthPath is not null) s = s with { Health = s.Health with { Path = a.HealthPath.Length == 0 ? null : a.HealthPath } };
        if (a.GraceSeconds is { } g) s = s with { Health = s.Health with { GraceSeconds = Between(g, 5, 900, "graceSeconds") } };
        if (a.SleepAfterMinutes is { } sleep) s = s with { SleepAfterSeconds = s.Kind == ServiceKind.Database && sleep > 0 ? throw new Refusal("Databases stay on: their clients expect an open connection.") : (int)(Math.Max(0, sleep) * 60) };
        if (a.Command is not null) s = s with { Command = a.Command.Length == 0 ? null : a.Command };
        if (a.AutoDeploy is { } auto) s = s with { AutoDeploy = auto };
        if (a.Previews is { } prev) s = s with { Previews = s.Previews with { Enabled = prev } };
        if (a.Node is not null)
        {
            var on = a.Node.Length == 0 ? null : _c.FindNode(a.Node);
            if (on is not null && s.Placement.Any(p => _c.Store.Nodes.Find(p) is not null) && !s.Placement.Contains(on.Id) && !Fleet.Movable(s)) throw new Refusal($"{s.Name} keeps data on another server, and a new place alone would start it empty. service.move takes the data along.", 409);
            s = s with { Node = on?.Id };
        }
        string? Keep(string? now, string? change) => change is null ? now : change.Length == 0 ? null : change;
        s = s with { Build = s.Build with { Dockerfile = Keep(s.Build.Dockerfile, a.Dockerfile), InstallCommand = Keep(s.Build.InstallCommand, a.InstallCommand), BuildCommand = Keep(s.Build.BuildCommand, a.BuildCommand), StartCommand = Keep(s.Build.StartCommand, a.StartCommand), OutputDir = Keep(s.Build.OutputDir, a.OutputDir) } };
        if (s.Volumes.Count > 0 && s.Replicas > 1) throw new Refusal("A service with volumes can only run one replica: its data lives on one node.");
        return s;
    }

    private void Reschedule(Service after, Service before)
    {
        if (after.ActiveDeployment is not null && (after.Replicas != before.Replicas || after.Node != before.Node))
        {
            var place = _c.Scheduler.Place(after);
            _c.Store.Services.Edit(after.Id, x => _c.Planner.Moved(x, place.Nodes));
            _ = _c.EnsureImageBlob(after, place.Nodes);
        }
        _c.Planner.Push();
    }

    /// <summary>The program only: arguments of a command line are a common place for passwords.</summary>
    private static string Program(string command)
    {
        var word = command.Split([' ', '\n', '\t', ';', '|', '&'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(w => !w.Contains('=')) ?? "a command";
        return word.Length <= 60 && word.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '/' or '.' or '-' or '_') ? word : "a command";
    }

    private static string Changes(UpdateArgs a)
    {
        var l = new List<string>();
        void Add(bool set, string what) { if (set && !l.Contains(what)) l.Add(what); }
        Add(a.Image is not null, "the image"); Add(a.Repo is not null || a.Branch is not null || a.Path is not null || a.Credential is not null, "the source");
        Add(a.Env is not null, "variables"); Add(a.MemoryMb is not null, "memory"); Add(a.Cpu is not null, "CPU"); Add(a.Replicas is not null, "replicas"); Add(a.Port is not null || a.PublishPorts is not null, "ports");
        Add(a.Volumes is not null, "volumes"); Add(a.HealthPath is not null || a.GraceSeconds is not null, "the health check"); Add(a.SleepAfterMinutes is not null, "sleep"); Add(a.Node is not null, "the server");
        Add(a.Command is not null || a.Dockerfile is not null || a.InstallCommand is not null || a.BuildCommand is not null || a.StartCommand is not null || a.OutputDir is not null, "build settings");
        Add(a.AutoDeploy is not null, "automatic releases"); Add(a.Previews is not null, "previews");
        return l.Count == 0 ? "nothing" : l.Count == 1 ? l[0] : string.Join(", ", l[..^1]) + " and " + l[^1];
    }

    private async Task<Reply> Finish(Call c, Deployment d, bool wait, string did)
    {
        c.Note(did); // the release itself is recorded when it ends
        if (wait)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(c.Ct);
            limit.CancelAfter(TimeSpan.FromMinutes(20));
            try { d = await _c.Deployer.Wait(d.Id, limit.Token); } catch (OperationCanceledException) when (!c.Ct.IsCancellationRequested) { }
        }
        var s = _c.Store.Services.Find(d.ServiceId);
        var name = s is null ? d.ServiceId : $"{s.Project}/{s.Name}";
        var url = s?.Domains.FirstOrDefault() is { } dom ? $" at {_c.UrlOf(dom)}" : "";
        var took = Text.Span((d.FinishedAt ?? DateTimeOffset.UtcNow) - d.CreatedAt);
        var text = d.Status switch
        {
            DeployStatus.Live => $"{name} release {d.Number} is live{url} after {took}.",
            DeployStatus.Failed => $"{name} release {d.Number} failed after {took}: {d.Error}\n{(_c.Store.Deployments.All.Any(x => x.ServiceId == d.ServiceId && x.Status == DeployStatus.Live) ? "The previous release is still serving." : "Nothing is serving yet.")}\n\nEnd of the log:\n{Text.Tail(_c.Deployer.ReadLog(d.Id).TrimEnd(), 2500)}",
            DeployStatus.Superseded => $"{name} release {d.Number} was replaced by a newer one before it finished.",
            DeployStatus.Cancelled => $"{name} release {d.Number} was cancelled.",
            _ => $"{name} release {d.Number} is {Text.Enum(d.Status)}. Follow it with deployment.log id={d.Id}.",
        };
        return new Reply(text, new JsonObject { ["deployment"] = J.Node(d, J.Wire.Deployment), ["ok"] = d.Status != DeployStatus.Failed }, "");
    }

    private static TimeSpan Window(string w) => w.Length > 1 && double.TryParse(w[..^1], out var n) && n > 0 ? w[^1] switch { 'm' => TimeSpan.FromMinutes(n), 'h' => TimeSpan.FromHours(n), 'd' => TimeSpan.FromDays(Math.Min(n, 90)), _ => TimeSpan.FromHours(1) } : throw new Refusal("The window looks like 15m, 6h or 7d.");
    private static string? Since(string? s) => s is null ? null : DateTimeOffset.TryParse(s, out var t) ? t.ToUnixTimeSeconds().ToString() : (DateTimeOffset.UtcNow - Window(s)).ToUnixTimeSeconds().ToString();

    private string DescribeService(Service s)
    {
        var st = _c.Hub.Summary(s);
        var m = _c.Metrics.Latest(s.Id);
        var sb = new StringBuilder();
        sb.AppendLine($"{s.Project}/{s.Name} is {Text.Enum(st.State)}{(st.Error is null ? "" : ": " + st.Error)}");
        sb.AppendLine($"source    {s.Source.Image ?? s.Source.Repo ?? s.Source.Template ?? Text.Enum(s.Source.Type)}{(s.Source.Branch is null ? "" : $" ({s.Source.Branch})")}");
        if (s.ActiveDeployment is { } id && _c.Store.Deployments.Find(id) is { } d) sb.AppendLine($"release   {d.Number}, {Text.Enum(d.Status)}, {Text.Ago(d.CreatedAt)}, {d.Detected ?? Text.Enum(s.Kind)}");
        sb.AppendLine($"runs on   {(s.Placement.Count == 0 ? "nothing yet" : string.Join(", ", s.Placement.Distinct().Select(n => _c.Store.Nodes.Find(n)?.Name ?? n)))}, {st.Running}/{s.Replicas} up{(s.SleepAfterSeconds > 0 ? $", sleeps after {s.SleepAfterSeconds / 60.0:0.#}m idle" : "")}");
        sb.AppendLine($"limits    {s.MemoryMb} MB, {s.Cpu} cpu");
        if (m is not null) sb.AppendLine($"load      cpu {m[0] / 10:0.#}%, memory {m[1]:0} MB, {m[2]:0.##} req/s, {m[3]:0.#}% errors, p95 {m[5]:0} ms");
        foreach (var x in s.Domains) sb.AppendLine($"address   {_c.UrlOf(x)}{(x.PathPrefix == "/" ? "" : x.PathPrefix)}{(x.BasicAuth is null ? "" : " (password)")}{(x.RateLimit > 0 ? $" ({x.RateLimit}/min per client)" : "")}");
        if (s.Env.Count > 0) sb.AppendLine($"env       {string.Join(", ", s.Env.Select(e => e.Key))}");
        foreach (var v in s.Volumes) sb.AppendLine($"volume    {v.Name} at {v.MountPath}");
        foreach (var v in s.Source.Keeps ?? []) sb.AppendLine($"volume    {v}");
        foreach (var j in s.Jobs) sb.AppendLine($"job       {j.Name}: {j.Schedule} → {j.Command}{(j.LastRun is { } l ? $" (last {Text.Ago(l)}, exit {j.LastExit})" : "")}");
        if (s.Backup is { Enabled: true } b) sb.AppendLine($"backup    {b.Schedule}, keeps {b.Keep}");
        return sb.ToString().TrimEnd();
    }

    private async Task<string> Diagnose(Call c, Service s)
    {
        var sb = new StringBuilder(DescribeService(s)).AppendLine();
        var last = _c.Store.Deployments.All.Where(d => d.ServiceId == s.Id).MaxBy(d => d.Number);
        if (last?.Status == DeployStatus.Failed) sb.AppendLine($"\nThe last release ({last.Number}, {Text.Ago(last.CreatedAt)}) failed: {last.Error}").AppendLine(Text.Tail(_c.Deployer.ReadLog(last.Id).TrimEnd(), 1500));
        else if (last is not null && DateTimeOffset.UtcNow - last.CreatedAt < TimeSpan.FromHours(6)) sb.AppendLine($"\nChanged recently: release {last.Number}, {Text.Ago(last.CreatedAt)}, {last.CommitMessage ?? last.Reason}");
        foreach (var i in _c.Store.Incidents.All.Where(i => i.Subject == s.Id && (i.ResolvedAt is null || i.OpenedAt > DateTimeOffset.UtcNow.AddDays(-1))).OrderByDescending(i => i.OpenedAt).Take(4))
            sb.AppendLine($"\nIncident {Text.Ago(i.OpenedAt)}{(i.ResolvedAt is null ? "" : " (resolved)")}: {i.Title}. {i.Detail}").AppendLine(i.Evidence is null ? "" : Text.Tail(i.Evidence.TrimEnd(), 1200));
        foreach (var n in s.Placement.Distinct())
        {
            if (_c.Store.Nodes.Find(n) is not { } node) continue;
            var v = _c.Metrics.Latest(n);
            sb.AppendLine($"\nNode {node.Name}: {Text.Enum(node.Status)}{(v is null ? "" : $", cpu {v[0]:0}%, memory {v[1]:0}/{node.Facts.MemoryMb} MB, disk {v[2]:0}/{node.Facts.DiskGb} GB, io pressure {v[7]:0.#}%")}");
        }
        var r = _c.Metrics.Range(s.Id, TimeSpan.FromHours(1));
        if (r.T.Length > 2 && r.V.Length >= 6) sb.AppendLine($"\nLast hour: memory peak {r.V[1].Max():0} of {s.MemoryMb} MB, cpu peak {r.V[0].Max() / 10:0}%, error rate peak {r.V[3].Max():0.#}%, p95 peak {r.V[5].Max():0} ms");
        if (s.Kind != ServiceKind.Static)
        {
            var logs = await _c.Logs(s, 60, null, null, c.Ct);
            if (logs.Length > 0) sb.AppendLine("\nLast output (written by the container, not by Adjutant):").AppendLine(Text.Tail(logs.TrimEnd(), 5000));
        }
        return sb.ToString().TrimEnd();
    }
}
