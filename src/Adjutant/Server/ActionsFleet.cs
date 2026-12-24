using System.Text.Json;
using System.Text.Json.Nodes;

namespace Adjutant.Server;

public sealed partial class Actions
{
    private void RegisterFleet()
    {
        Add("node.list", Risk.Read, "Servers with load, services and monthly cost", A.NoArgs, (c, _) =>
        {
            var list = _c.Store.Nodes.All.OrderByDescending(n => n.Local).ThenBy(n => n.Name, StringComparer.Ordinal).ToList();
            var cur = _c.Store.Settings.Currency;
            return new Reply(Text.Table(["node", "status", "size", "cpu", "memory", "disk", "services", "cost"], list.Select(n =>
            {
                var m = _c.Metrics.Latest(n.Id);
                return new[] { n.Name + (n.Local ? "*" : ""), Text.Enum(n.Status) + (n.Cordoned ? ", cordoned" : ""), $"{n.Facts.Cpus}c {Text.Mb(n.Facts.MemoryMb)}", m is null ? "-" : $"{m[0]:0}%", m is null || n.Facts.MemoryMb == 0 ? "-" : $"{100 * m[1] / n.Facts.MemoryMb:0}%", m is null ? "-" : $"{100 * _c.Metrics.DiskFraction(n):0}%", _c.Store.Services.All.Count(s => s.Placement.Contains(n.Id)).ToString(), n.MonthlyCost > 0 ? Text.Money(n.MonthlyCost, cur) : "-" };
            })), new JsonArray([.. list.Select(n => (JsonNode?)_c.NodeView(n))]));
        });

        Add("node.join", Risk.Destructive, "Get the one-line command that adds any Linux server to the fleet. Valid for one hour, for one server", A.JoinArgs, (c, a) =>
        {
            var name = a.Name is { Length: > 0 } ? _c.Fleet.Unique(Ids.Slug(a.Name)) : "";
            string? id = null;
            if (a.MonthlyCost is { } cost && name.Length > 0) id = _c.Store.Nodes.Put(new FleetNode { Id = Ids.New("node"), Name = name, Status = NodeStatus.Provisioning, MonthlyCost = cost, CreatedAt = DateTimeOffset.UtcNow }).Id;
            var (_, command) = _c.Fleet.Invite(name, id);
            return new Reply($"Run this as root on the new server:\n{command}", new JsonObject { ["command"] = command }, $"Created an invitation for {(name.Length > 0 ? name : "a new server")}.");
        }, fleet: true);

        Add("node.offers", Risk.Read, "Server types you can order, cheapest first", A.OffersArgs, async (c, a) =>
        {
            var offers = (await _c.Fleet.Cloud(a.Provider).Offers(c.Ct)).Where(o => o.MemoryGb >= a.MinMemoryGb && (a.Arch is null || o.Arch == a.Arch)).ToList();
            return new Reply(Text.Table(["type", "arch", "cpu", "memory", "disk", "month", "per GB", "regions"], offers.Take(25).Select(o => new[] { o.Type, o.Arch, o.Cpus.ToString(), $"{o.MemoryGb:0.#} GB", $"{o.DiskGb} GB", Text.Money(o.Monthly, o.Currency), Text.Money(o.Monthly / (decimal)Math.Max(0.5, o.MemoryGb), o.Currency), string.Join(" ", o.Regions) })),
                new JsonArray([.. offers.Select(o => (JsonNode?)new JsonObject { ["type"] = o.Type, ["arch"] = o.Arch, ["cpus"] = o.Cpus, ["memoryGb"] = o.MemoryGb, ["diskGb"] = o.DiskGb, ["monthly"] = o.Monthly, ["currency"] = o.Currency, ["regions"] = new JsonArray([.. o.Regions.Select(r => (JsonNode?)r)]) })]));
        }, fleet: true);

        Add("node.provision", Risk.Destructive, "Order a new server from the provider. Costs money; respects the monthly budget", A.ProvisionArgs, async (c, a) =>
        {
            var n = await _c.Fleet.Provision(a.Provider, a.Type, a.Region, a.Name, c.Ct);
            return new Reply($"Ordered {n.Name} ({a.Type}, {a.Region}) for {Text.Money(n.MonthlyCost, "EUR")} a month. It joins by itself in about two minutes.", _c.NodeView(n), ""); // Fleet recorded it
        }, fleet: true);

        Add("node.update", Risk.Write, "Rename a node, set its cost, or keep new services away from it", A.NodeUpdateArgs, (c, a) =>
        {
            var n = _c.FindNode(a.Node);
            var name = a.Name is { Length: > 0 } ? Ids.Slug(a.Name) : n.Name;
            if (name != n.Name && _c.Store.Nodes.All.Any(x => x.Name == name)) throw new Refusal($"There is already a node named {name}.", 409);
            _c.Store.Nodes.Edit(n.Id, x => x with { Name = name, MonthlyCost = a.MonthlyCost ?? x.MonthlyCost, Cordoned = a.Cordoned ?? x.Cordoned, Status = a.Cordoned == false && x.Status == NodeStatus.Draining ? NodeStatus.Online : x.Status });
            return $"Updated {name}.";
        }, fleet: true);

        Add("node.drain", Risk.Destructive, "Move everything off a node before maintenance or removal: what keeps no data without downtime, the rest only with withData=true", A.DrainArgs, (c, a) =>
        {
            var n = _c.FindNode(a.Node);
            var before = _c.Store.Services.All.Where(s => s.Placement.Contains(n.Id)).ToList();
            var (moved, stuck) = _c.Fleet.Drain(n.Id);
            foreach (var s in before.Where(Fleet.Movable)) _ = _c.EnsureImageBlob(_c.Store.Services.Find(s.Id)!, _c.Store.Services.Find(s.Id)!.Placement);
            if (stuck.Count == 0) return $"Moving {Text.Plural(moved, "service")} off {n.Name}.";
            var names = string.Join(", ", stuck.Select(s => $"{s.Project}/{s.Name}"));
            if (!a.WithData) return $"Moving {Text.Plural(moved, "service")} off {n.Name}. Staying, because their data is there: {names}. withData=true takes them along.";
            _ = _c.Background(async ct => { await _c.Mover.MoveAll([.. stuck.Select(s => s.Id)], n.Id, c.Actor, ct); return ""; });
            return $"Moving {Text.Plural(moved, "service")} off {n.Name}, then one after another with their data: {names}. Each stands still while its files travel. activity.list tells how it goes.";
        }, fleet: true);

        Add("node.remove", Risk.Destructive, "Remove a node. If Adjutant ordered it, the server is deleted at the provider and billing stops", A.RemoveNodeArgs, async (c, a) => { var n = _c.FindNode(a.Node); var warning = await _c.Fleet.Remove(n.Id, a.Force, c.Ct); return $"Removed {n.Name}.{(warning is null ? "" : " " + warning)}"; }, fleet: true);

        Add("node.prune", Risk.Write, "Reclaim disk: old images and build cache. Running services and data are not touched", A.NodeArgs, async (c, a) => { var n = _c.FindNode(a.Node); var r = await _c.Hub.Run(n.Id, new RunTask { TaskId = Ids.New("task"), Kind = "prune", TimeoutSeconds = 600 }, c.Ct); return $"{n.Name}: {r.Output}"; }, fleet: true);

        Add("node.upgrade", Risk.Destructive, "Bring a node's agent to the control plane's version. Containers keep running", A.NodeArgs, async (c, a) =>
        {
            var n = _c.FindNode(a.Node);
            if (n.Local) throw new Refusal("The control plane is upgraded by running the installer again.");
            var arch = n.Facts.Arch;
            var file = _c.BinaryFor(arch) ?? throw new Refusal($"The control plane has no {arch} binary to hand out. Put one at {_c.DataDir}/dist/adj-linux-{arch}.", 409);
            await using var f = File.OpenRead(file);
            var sha = Convert.ToHexStringLower(await System.Security.Cryptography.SHA256.HashDataAsync(f, c.Ct));
            var r = await _c.Hub.Run(n.Id, new RunTask { TaskId = Ids.New("task"), Kind = "upgrade", Blob = $"dist-{arch}", Command = sha, TimeoutSeconds = 600 }, c.Ct);
            if (!r.Ok) throw new Refusal($"{n.Name} was not upgraded: {r.Output}", 502);
            return $"{n.Name} now runs {App.Version}.";
        }, fleet: true);

        // ── Projects, databases, templates ──────────────────────────────────

        Add("project.list", Risk.Read, "List projects", A.NoArgs, (c, _) => { var ps = _c.Store.Projects.All.Where(p => c.Token?.Project is null || p.Name == c.Token.Project).OrderBy(p => p.Name, StringComparer.Ordinal).ToList(); return new Reply(Text.Table(["project", "services", "about"], ps.Select(p => new[] { p.Name, _c.Store.Services.All.Count(s => s.Project == p.Name).ToString(), p.Description ?? "" })), J.Array(ps, J.Wire.Project)); });
        Add("project.create", Risk.Write, "Create a project", A.ProjectArgs, (c, a) => { var n = c.Project(a.Name); if (_c.Store.Projects.All.Any(p => p.Name == n)) throw new Refusal($"Project {n} already exists.", 409); _c.Store.Projects.Put(new Project { Id = Ids.New("prj"), Name = n, Description = a.Description, CreatedAt = DateTimeOffset.UtcNow }); return $"Created project {n}."; });
        Add("project.delete", Risk.Destructive, "Delete an empty project", A.ProjectArgs, (c, a) => { var n = c.Project(a.Name); var p = _c.Store.Projects.All.FirstOrDefault(p => p.Name == n) ?? throw new Refusal($"No project {n}.", 404); if (_c.Store.Services.All.Any(s => s.Project == n)) throw new Refusal($"{n} still has services. Delete them first.", 409); _c.Store.Projects.Remove(p.Id); return $"Deleted project {n}."; });

        Add("database.create", Risk.Write, "Create a managed database with generated credentials and daily backups", A.DatabaseArgs, async (c, a) =>
        {
            var e = Engine.All.GetValueOrDefault(a.Engine.ToLowerInvariant() switch { "postgresql" or "pg" => "postgres", "valkey" => "redis", "mongo" => "mongodb", var x => x }) ?? throw new Refusal($"Choose one of {string.Join(", ", Engine.All.Keys)}.");
            var project = c.Project(a.Project);
            var name = Ids.Slug(a.Name);
            var image = a.Version is null ? e.Image : Node.Docker.SplitImage(e.Image).Name + ":" + a.Version;
            var user = "app"; var password = Secrets.Text(28); var db = Ids.Slug(name).Replace('-', '_');
            var env = e.Env.Select(x => x.Split('=', 2)).Select(kv => new EnvVar { Key = kv[0], Secret = kv[1] == "{password}", Value = kv[1] switch { "{user}" => user, "{password}" => _c.Vault.Seal(password), "{name}" => db, var v => v } }).ToList();
            var s = NewService(project, name, ServiceKind.Database, new Source { Type = SourceType.Image, Image = image }) with { Engine = e.Id, Port = e.Port, Env = env, MemoryMb = a.MemoryMb ?? e.MemoryMb, Volumes = [new Volume("data", e.DataPath)], Backup = new BackupPolicy { Enabled = a.Backup }, Health = new HealthCheck { GraceSeconds = 180 }, Node = a.Node is null ? null : _c.FindNode(a.Node).Id };
            Save(s, project);
            var r = await Finish(c, _c.Deployer.Start(s, c.Actor, "Created"), a.Wait, $"Created the {e.Title} database {project}/{name}.");
            return r with { Text = r.Text + $"\nOther services in {project} can use ${{{{{name}.URL}}}} in their environment. Backups {(a.Backup ? "run daily" : "are off")}." };
        });

        Add("database.url", Risk.Destructive, "Reveal a database connection string, including its password", A.ServiceArgs, (c, a) =>
        {
            var s = c.Service(a.Service);
            var e = Engine.All.GetValueOrDefault(s.Engine ?? "") ?? throw new Refusal($"{s.Name} is not a managed database.");
            return new Reply($"Inside the project:  {_c.Planner.ConnectionUrl(s, e, s.Name, e.Port)}\nFrom other services: use ${{{{{s.Name}.URL}}}}{(s.Ports.Count > 0 ? $"\nFrom outside:        {_c.Planner.ConnectionUrl(s, e, _c.Store.Nodes.Find(s.Placement.FirstOrDefault() ?? "")?.Ip ?? "server", s.Ports[0].Host)}" : "\nIt is not reachable from the internet. To publish it: service.update with publishPorts.")}", null, $"Revealed the connection string of {s.Project}/{s.Name}.");
        });

        Add("template.search", Risk.Read, "Search the one-click catalogue of 340 self-hosted apps", A.TemplateSearchArgs, (c, a) =>
        {
            var found = Templates.Search(a.Query, a.Category).ToList();
            return new Reply(found.Count == 0 ? $"Nothing matches. Categories: {string.Join(", ", Templates.All.Values.Select(t => t.Category).Distinct().Order())}." : Text.Table(["template", "category", "what it is"], found.Take(a.Limit).Select(t => new[] { t.Id, t.Category, Text.Clip(t.Slogan, 100) })) + (found.Count > a.Limit ? $"\n… and {found.Count - a.Limit} more" : ""),
                new JsonArray([.. found.Take(Math.Max(a.Limit, 1)).Select(t => (JsonNode?)new JsonObject { ["id"] = t.Id, ["title"] = t.Title, ["slogan"] = t.Slogan, ["category"] = t.Category, ["docs"] = t.Docs, ["reach"] = ReachOf(t) })]));
            // Said before installing, not after.
            static JsonNode? ReachOf(Template t) { var r = Reach.Of((JsonObject)Yaml.ToJson(t.Compose)!, new Dictionary<string, string>()); return r.Count == 0 ? null : new JsonArray([.. r.Select(x => (JsonNode?)x)]); }
        });
        Add("template.deploy", Risk.Write, "Deploy an app from the catalogue with generated credentials", A.TemplateDeployArgs, async (c, a) =>
        {
            if (!Templates.All.TryGetValue(a.Template, out var t))
            {
                var near = Templates.Search(a.Template, null).Take(5).Select(x => x.Id).ToList();
                throw new Refusal($"No template '{a.Template}'.{(near.Count > 0 ? $" Close: {string.Join(", ", near)}." : "")}", 404);
            }
            return await Stack(c, a.Name ?? t.Id, a.Project, t.Compose, t.Port, a.Env, a.Domain, t.Id, a.Node, a.Wait);
        });
        Add("compose.deploy", Risk.Write, "Deploy a docker-compose stack, or update one with the same name. Coolify-style SERVICE_* variables are generated", A.ComposeArgs, (c, a) => Stack(c, a.Name, a.Project, a.Yaml, null, a.Env, a.Domain, null, a.Node, a.Wait));

        // ── Backups ─────────────────────────────────────────────────────────

        Add("backup.run", Risk.Write, "Back up a database, or everything a service or stack has stored, now", A.ServiceArgs, async (c, a) => { var s = c.Service(a.Service); var r = await _c.Backup(s, true, c.Ct); return r.Ok ? new Reply($"Backed up {s.Project}/{s.Name}: {Text.Bytes(r.Bytes)} in {r.Seconds:0.#}s{(r.Still > 0 ? $" (it stood still for {Math.Max(0.1, r.Still):0.#}s of that)" : "")}, stored in {(r.Location!.StartsWith("s3:", StringComparison.Ordinal) ? "object storage" : "the control plane's disk")}.", J.Node(r, J.Wire.BackupRun), $"Backed up {s.Project}/{s.Name}, {Text.Bytes(r.Bytes)}.") : throw new Refusal("The backup failed: " + r.Error, 500); });
        Add("backup.list", Risk.Read, "Backups of a service", A.ServiceArgs, (c, a) => { var s = c.Service(a.Service); var l = _c.Store.Backups.All.Where(b => b.ServiceId == s.Id).OrderByDescending(b => b.At).ToList(); return new Reply(Text.Table(["id", "when", "size", "result"], l.Select(b => new[] { b.Id, Text.Ago(b.At), Text.Bytes(b.Bytes), b.Ok ? "ok" : Text.Clip(b.Error, 80) })), J.Array(l, J.Wire.BackupRun)); });
        Add("backup.restore", Risk.Destructive, "Overwrite a service's data with a backup. Takes a safety backup first", A.RestoreArgs, async (c, a) => { var s = c.Settled(a.Service); return await _c.Restore(s, a.Backup, a.SkipCopy, c.Ct); });
        Add("backup.policy", Risk.Write, "Change when backups run and how many are kept", A.BackupPolicyArgs, (c, a) => { var s = c.Service(a.Service); if (a.Schedule is not null) Cron.Parse(a.Schedule); if (!s.KeepsData) throw new Refusal($"{s.Name} keeps no data."); var p = (s.Backup ?? new BackupPolicy()) with { Enabled = a.Enabled }; if (a.Schedule is not null) p = p with { Schedule = a.Schedule }; if (a.Keep is { } k) p = p with { Keep = Math.Clamp(k, 1, 365) }; if (_c.Store.Backups.All.Count(b => b.ServiceId == s.Id && b.Ok) > p.Keep && p.Keep < (s.Backup ?? new BackupPolicy()).Keep) c.MayLose("delete the oldest backups"); _c.Store.Services.Edit(s.Id, x => x with { Backup = p }); return $"{s.Project}/{s.Name}: backups {(p.Enabled ? $"on schedule {p.Schedule}, keeping {p.Keep}" : "off")}."; });

        Add("backup.platform", Risk.Write, "Copy the control plane's own state to object storage now. It also happens every night", A.NoArgs, async (c, _) => { await _c.SaveState(c.Ct); return new Reply("Copied. With the recovery key (sudo adj recovery-key), `adj recover` rebuilds this control plane on any server.", null, "Copied the control plane's own state to object storage."); }, fleet: true);

        // ── Settings and access ─────────────────────────────────────────────

        Add("settings.get", Risk.Read, "Platform settings, without secrets", A.NoArgs, (c, _) => { var v = _c.SettingsView(); return new Reply(v.ToJsonString(new JsonSerializerOptions(J.Wire.Options) { WriteIndented = true }), v); }, fleet: true);
        Add("settings.update", Risk.Destructive, "Change platform settings", A.SettingsArgs, (c, a) =>
        {
            var s = _c.Store.Settings;
            string Clean(string h) => h.Length == 0 ? "" : CleanHost(h).TrimStart('*', '.');
            _c.Store.Save(s with
            {
                BaseDomain = a.BaseDomain is null ? s.BaseDomain : Clean(a.BaseDomain), PanelHost = a.PanelHost is null ? s.PanelHost : Clean(a.PanelHost), AcmeEmail = a.AcmeEmail ?? s.AcmeEmail, AcmeEnabled = a.AcmeEnabled ?? s.AcmeEnabled, AcmeDirectory = a.AcmeDirectory ?? s.AcmeDirectory,
                MonthlyBudget = a.MonthlyBudget ?? s.MonthlyBudget, OwnerName = a.OwnerName ?? s.OwnerName, DnsZoneId = a.DnsZoneId is null ? s.DnsZoneId : a.DnsZoneId.Length == 0 ? null : a.DnsZoneId,
                Assistant = s.Assistant with { LlmEnabled = a.LlmEnabled ?? s.Assistant.LlmEnabled, Model = a.LlmModel is { Length: > 0 } model ? model.Trim() : s.Assistant.Model, Endpoint = a.LlmEndpoint is null ? s.Assistant.Endpoint : ModelApi(a.LlmEndpoint), MonthlyTokenCap = a.LlmMonthlyTokenCap ?? s.Assistant.MonthlyTokenCap },
                Autoscale = s.Autoscale with { Enabled = a.Autoscale ?? s.Autoscale.Enabled, MinNodes = a.AutoscaleMin ?? s.Autoscale.MinNodes, MaxNodes = a.AutoscaleMax ?? s.Autoscale.MaxNodes, ServerType = a.AutoscaleType ?? s.Autoscale.ServerType, Region = a.AutoscaleRegion ?? s.Autoscale.Region },
            });
            _c.DomainsChanged();
            return new Reply("Saved.", null, "Changed the settings.");
        }, fleet: true);
        Add("secret.set", Risk.Destructive, "Store a credential, encrypted. It can be used but never read back", A.SecretArgs, (c, a) =>
        {
            var name = a.Name.Trim();
            if (name.Length is 0 or > 60) throw new Refusal("The credential needs a name.");
            var s = _c.Store.Settings;
            var secrets = new Dictionary<string, string>(s.Secrets);
            var hosts = new Dictionary<string, string>(s.SecretHosts);
            if (a.Value.Length == 0) { secrets.Remove(name); hosts.Remove(name); }
            else { secrets[name] = _c.Vault.Seal(a.Value.Trim()); if (a.Host is not null) hosts[name] = CleanHost(a.Host); }
            _c.Store.Save(s with { Secrets = secrets, SecretHosts = hosts });
            return a.Value.Length == 0 ? $"Removed the credential {name}." : new Reply($"Stored {name}.{(hosts.TryGetValue(name, out var h) ? $" It is only ever sent to {h}." : "")}", null, $"Stored the credential {name}.");
        }, fleet: true);
        Add("storage.set", Risk.Destructive, "Send backups to S3-compatible object storage", A.StorageArgs, async (c, a) =>
        {
            if (a.Endpoint.Trim().Length == 0)
            {
                var now = _c.Store.Settings;
                _c.Store.Save(now with { BackupTarget = null, Secrets = now.Secrets.Where(x => x.Key != "s3").ToDictionary() });
                return "New backups stay on the control plane's disk. Older ones in object storage can no longer be restored from here.";
            }
            if (a.Bucket.Length == 0 || a.AccessKey.Length == 0 || a.SecretKey.Length == 0) throw new Refusal("Object storage needs bucket, accessKey and secretKey.");
            var target = new S3Settings { Endpoint = a.Endpoint, Bucket = a.Bucket, Region = a.Region, AccessKey = a.AccessKey, Prefix = a.Prefix.Trim('/') };
            await new S3(target, a.SecretKey).List(target.Prefix + "/", c.Ct); // prove it works before saving
            var s = _c.Store.Settings;
            _c.Store.Save(s with { BackupTarget = target, Secrets = new Dictionary<string, string>(s.Secrets) { ["s3"] = _c.Vault.Seal(a.SecretKey) } });
            return new Reply($"Backups now go to {a.Bucket} at {a.Endpoint}. Adjutant's own state goes there every night too; to be able to use it after losing this server, run `sudo adj recovery-key` now and keep what it prints somewhere else.", null, $"Backups now go to {a.Bucket}.");
        }, fleet: true);
        Add("registry.set", Risk.Destructive, "Store a container registry login", A.RegistryArgs, (c, a) => { var s = _c.Store.Settings; var l = s.Registries.Where(r => r.Host != a.Host).ToList(); if (a.Password.Length > 0) l.Add(new RegistryLogin { Host = a.Host, Username = a.Username, Password = _c.Vault.Seal(a.Password) }); _c.Store.Save(s with { Registries = l }); _c.Planner.Push(); return a.Password.Length > 0 ? $"Stored the login for {a.Host}." : $"Removed the login for {a.Host}."; }, fleet: true);
        Add("channel.add", Risk.Destructive, "Send alerts by email or to Discord, Slack, Telegram, ntfy or a webhook. Sends a test message", A.ChannelArgs, async (c, a) =>
        {
            if (a.Type is not ("email" or "discord" or "slack" or "telegram" or "ntfy" or "webhook")) throw new Refusal("The type is email, discord, slack, telegram, ntfy or webhook.");
            if (a.Type == "email") MailRoute.Parse(a.Target);
            if (a.Type == "telegram" && Assist.Telegram.IsBotToken(a.Target.Trim()))
            {
                // Whoever holds that phone commands the fleet, so an agent cannot hand this out, whatever its token may do.
                if (c.Actor.Kind != ActorKind.Human) throw new Refusal("Only a signed-in person can connect a chat that gives orders. Use 'token/chatId' for alerts.", 403);
                return await _c.Telegram.Pair(a.Target.Trim(), new NotifyChannel { Id = Ids.New("chn"), Type = a.Type, Target = "", MinSeverity = a.MinSeverity, Deployments = a.Deployments }, c.Actor.Name, c.Ct);
            }
            var ch = new NotifyChannel { Id = Ids.New("chn"), Type = a.Type, Target = _c.Vault.Seal(a.Target), MinSeverity = a.MinSeverity, Deployments = a.Deployments };
            if (await _c.Notifier.Send(ch, "Adjutant is connected", "Alerts will arrive here.", Severity.Info, true) is { } err) throw new Refusal($"The test message failed: {err}", 502);
            var s = _c.Store.Settings;
            _c.Store.Save(s with { Channels = [.. s.Channels, ch] });
            return $"Alerts from {Text.Enum(a.MinSeverity)} up go to {a.Type}. A test message is on its way.";
        }, fleet: true);
        Add("channel.remove", Risk.Destructive, "Stop sending alerts to a channel", A.IdArgs, (c, a) => { var s = _c.Store.Settings; _c.Store.Save(s with { Channels = [.. s.Channels.Where(x => x.Id != a.Id)] }); _c.Store.DropValue("telegram:" + a.Id); _c.Telegram.Sync(); return "Removed an alert channel."; }, fleet: true);

        Add("token.create", Risk.Destructive, "Create an access token for an agent, a CLI or CI. Shown once", A.TokenArgs, (c, a) =>
        {
            var secret = "adj_" + Secrets.Token(24);
            var t = _c.Store.Tokens.Put(new ApiToken { Id = Ids.New("tok"), Name = Text.Clip(a.Name.Trim(), 60), Hash = Secrets.Sha256(secret), Scope = a.Scope, AskAbove = a.AskAbove, Project = a.Project is null ? null : Ids.Slug(a.Project), CreatedAt = DateTimeOffset.UtcNow, ExpiresAt = a.Days > 0 ? DateTimeOffset.UtcNow.AddDays(a.Days) : null });
            return new Reply($"Token for {t.Name}: {secret}\nIt can run {Text.Enum(t.Scope)} actions{(t.AskAbove ? "; anything riskier asks you first" : "")}. This is the only time it is shown.", new JsonObject { ["token"] = secret, ["id"] = t.Id }, $"Created a token for {t.Name}, for {Text.Enum(t.Scope)} actions{(t.Project is null ? "" : $" in {t.Project}")}.");
        }, fleet: true);
        Add("token.list", Risk.Read, "Access tokens and when they were last used", A.NoArgs, (c, _) => { var l = _c.Store.Tokens.All.OrderByDescending(t => t.LastUsed ?? t.CreatedAt).ToList(); return new Reply(Text.Table(["id", "name", "scope", "project", "last used"], l.Select(t => new[] { t.Id, t.Name, Text.Enum(t.Scope) + (t.AskAbove ? ", asks above" : ""), t.Project ?? "all", t.LastUsed is { } u ? Text.Ago(u) : "never" })), J.Array(l.Select(t => t with { Hash = "" }), J.Wire.ApiToken)); }, fleet: true);
        Add("token.revoke", Risk.Destructive, "Revoke an access token immediately", A.IdArgs, (c, a) => _c.Store.Tokens.Remove(a.Id) ? "Revoked a token." : throw new Refusal("No such token.", 404), fleet: true);
    }

    /// <summary>The key travels there with every question, so only encrypted or on this machine.</summary>
    private static string ModelApi(string s) =>
        s.Trim() is not { Length: > 0 } at ? new AssistantSettings().Endpoint
        : Uri.TryCreate(at, UriKind.Absolute, out var u) && (u.Scheme == "https" || u.Scheme == "http" && u.IsLoopback) ? at.TrimEnd('/')
        : throw new Refusal("The address of the model API must start with https://.");

    private async Task<Reply> Stack(Call c, string rawName, string rawProject, string yaml, int? port, Dictionary<string, string?>? env, string? domain, string? template, string? node, bool wait)
    {
        var project = c.Project(rawProject);
        var name = Ids.Slug(rawName);
        var existing = _c.Store.Services.All.FirstOrDefault(s => s.Project == project && s.Name == name);
        if (existing is not null && (existing.Kind != ServiceKind.Compose || template is not null)) throw new Refusal($"{project}/{name} already exists. Choose another name.", 409);
        var s = existing ?? NewService(project, name, ServiceKind.Compose, new Source { Type = SourceType.Compose }) with { MemoryMb = 1024, Health = new HealthCheck { GraceSeconds = 300 } };
        if (node is { Length: > 0 })
        {
            var on = _c.FindNode(node);
            if (existing is null) s = s with { Node = on.Id };
            else if (!existing.Placement.Contains(on.Id)) throw new Refusal($"{project}/{name} runs on another node. Use service.move to bring it to {on.Name}.", 409);
        }
        var stackName = project is "main" ? name : $"{name}-{project}";
        var r = ComposeImporter.Import(yaml, stackName, _c.Planner.BaseDomain(), port, _c.Vault, existing?.Env);
        var domains = existing?.Domains.Count > 0 ? existing.Domains : r.Domains;
        var values = r.Env;
        if (domain is { Length: > 0 } && domains.Count == 0)
        {
            var (container, at) = ComposeImporter.Front(yaml, CleanHost(domain));
            domains = [new Domain { Host = Claim(c, CleanHost(domain), "/", existing?.Id), Port = at, ComposeService = container }];
        }
        else if (domain is { Length: > 0 })
        {
            // The generated hostname is baked into URL variables too, so swap it everywhere.
            var (from, to) = (domains[0].Host, Claim(c, CleanHost(domain), "/", existing?.Id));
            domains = [.. domains.Select(d => d.Host == from ? d with { Host = to, Generated = false } : d)];
            values = [.. values.Select(e => e.Secret ? e : e with { Value = e.Value.Replace(from, to) })];
        }
        s = s with { Source = new Source { Type = SourceType.Compose, Compose = yaml, Template = template }, Env = env is null ? values : MergeEnv(values, env), Domains = domains };
        var reach = ComposeRenderer.ReachOf(s, _c.Vault);
        c.MayReach(reach);
        var keeps = ComposeRenderer.KeepsOf(s, _c.Vault);
        s = s with { Source = s.Source with { Reach = reach.Count == 0 ? null : reach, Keeps = keeps.Count == 0 ? null : keeps }, Backup = s.Backup ?? (keeps.Count > 0 ? BackupPolicy.Files : null) };
        var missing = r.Required.Where(k => s.Env.FirstOrDefault(e => e.Key == k) is null or { Value: "" }).ToList();
        if (existing is null) Save(s, project); else { s = _c.Store.Services.Edit(s.Id, x => s with { OldCopy = x.OldCopy, Placement = x.Placement, Leaving = x.Leaving, Moving = x.Moving, Stopped = x.Stopped, ActiveDeployment = x.ActiveDeployment, Node = existing.Node == s.Node ? x.Node : s.Node })!; _c.DomainsChanged(); }
        var reply = await Finish(c, _c.Deployer.Start(s, c.Actor, existing is null ? template is null ? "Created" : $"Installed {template}" : "Stack changed"), wait, existing is not null ? $"Changed the stack {project}/{name}." : template is null ? $"Created the stack {project}/{name}." : $"Installed {project}/{name} from the catalogue.");
        if (reach.Count > 0) reply = reply with { Text = $"{reply.Text}\nThis stack can control the server: {string.Join("; ", reach)}." };
        return missing.Count == 0 ? reply : reply with { Text = reply.Text + $"\nThese variables are empty and may be needed: {string.Join(", ", missing)}." };
    }
}
