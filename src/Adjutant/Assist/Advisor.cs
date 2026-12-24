using System.Text.Json.Nodes;
using Adjutant.Server;

namespace Adjutant.Assist;

public sealed record Advice(string Id, string Kind, string Title, string Detail, decimal SavesMonthly = 0, double FreesMb = 0, string? Subject = null, string? Action = null, JsonObject? Args = null)
{
    public JsonObject ToJson() => new() { ["id"] = Id, ["kind"] = Kind, ["title"] = Title, ["detail"] = Detail, ["savesMonthly"] = SavesMonthly, ["freesMb"] = Math.Round(FreesMb), ["subject"] = Subject, ["action"] = Action, ["args"] = Args?.DeepClone() };
}

/// <summary>Turns what the fleet has been doing into suggestions a person can accept with one click. Pure arithmetic, no model.</summary>
public sealed class Advisor(Control c)
{
    private (DateTimeOffset At, List<Advice> List) _cache;

    public List<Advice> All()
    {
        // Range queries touch SQLite, so recompute at most once a minute, and only when somebody asks.
        if (DateTimeOffset.UtcNow - _cache.At < TimeSpan.FromMinutes(1)) return _cache.List;
        var list = Compute().OrderByDescending(a => a.SavesMonthly).ThenByDescending(a => a.Kind == "risk").ThenByDescending(a => a.FreesMb).ToList();
        _cache = (DateTimeOffset.UtcNow, list);
        return list;
    }

    private static string IdOf(string kind, string subject) => "adv_" + Secrets.Sha256(kind + subject)[..8];
    private static double RoundMb(double mb) => mb <= 128 ? Math.Ceiling(mb / 16) * 16 : mb <= 1024 ? Math.Ceiling(mb / 64) * 64 : Math.Ceiling(mb / 256) * 256;

    private IEnumerable<Advice> Compute()
    {
        var settings = c.Store.Settings;
        var cur = settings.Currency;
        if ((c.Fleet.Spare() ?? c.Fleet.Spare(withData: true)) is { } spare)
        {
            var kept = c.Store.Services.All.Where(s => s.Placement.Contains(spare.Id) && !Fleet.Movable(s)).Select(s => s.Name).Order().ToList();
            yield return new(IdOf("spare", spare.Id), "cost", $"You could do without {spare.Name}", $"Everything on it fits on the other nodes with room to spare. {(spare.MonthlyCost > 0 ? $"Removing it saves {Text.Money(spare.MonthlyCost, cur)} a month. " : "")}Draining moves its services first, without downtime{(kept.Count > 0 ? $", except {string.Join(", ", kept)}: {(kept.Count == 1 ? "it stands" : "they stand")} still while {(kept.Count == 1 ? "its" : "their")} files travel" : "")}.", spare.MonthlyCost, 0, spare.Id, "node.drain", kept.Count > 0 ? new() { ["node"] = spare.Name, ["withData"] = true } : new() { ["node"] = spare.Name });
        }

        foreach (var s in c.Store.Services.All.Where(s => !s.Stopped && s.PreviewOf is null))
        {
            var name = $"{s.Project}/{s.Name}";
            if (s.KeepsData && s.Backup is not { Enabled: true })
                yield return new(IdOf("nobackup", s.Id), "risk", $"{name} has no backups", "What it stores is on one disk only. If that goes, so does the data.", 0, 0, s.Id, "backup.policy", new() { ["service"] = name, ["enabled"] = true });
            if (s.Kind is ServiceKind.Static or ServiceKind.Compose) continue;

            var (t, v) = c.Metrics.Range(s.Id, TimeSpan.FromDays(7));
            if (t.Length < 30 || t[^1] - t[0] < 1800 || v.Length < 3) continue;
            var peak = Math.Max(v[1].Where(x => !float.IsNaN(x)).DefaultIfEmpty().Max(), c.Metrics.PeakMemory(s.Id));
            var watched = Text.Span(TimeSpan.FromSeconds(t[^1] - t[0]));
            if (peak > 0 && s.MemoryMb >= 128 && peak * 2.5 < s.MemoryMb)
            {
                var to = Math.Max(64, RoundMb(peak * 1.6));
                if (s.Engine is not null) to = Math.Max(to, 192); // caches fill slowly; do not starve a database on a quiet week
                if (to <= s.MemoryMb * 0.7) yield return new(IdOf("shrink", s.Id), "cost", $"{name} reserves more memory than it uses", $"It peaked at {peak:0} MB over {watched} but reserves {s.MemoryMb} MB. {to:0} MB leaves a comfortable margin.", 0, (s.MemoryMb - to) * s.Replicas, s.Id, "service.update", new() { ["service"] = name, ["memoryMb"] = (int)to });
            }
            else if (peak > s.MemoryMb * 0.88)
                yield return new(IdOf("grow", s.Id), "risk", $"{name} is close to its memory limit", $"It peaked at {peak:0} of {s.MemoryMb} MB. Past the limit the kernel kills it.", 0, 0, s.Id, "service.update", new() { ["service"] = name, ["memoryMb"] = (int)RoundMb(s.MemoryMb * 1.5) });

            if (s.Kind == ServiceKind.App && s.SleepAfterSeconds == 0 && s.Domains.Count > 0 && s.Volumes.Count == 0 && t[^1] - t[0] > 86400 / 2)
            {
                // Share of samples with any request. Rarely visited things are cheaper asleep.
                var busy = v[2].Count(x => x > 0) / (double)v[2].Length;
                if (busy < 0.05) yield return new(IdOf("sleep", s.Id), "cost", $"{name} is almost never visited", $"It had traffic {busy:P0} of the time over {watched}. Asleep it costs nothing, and the first visitor waits about a second while it starts.", 0, c.Metrics.Latest(s.Id)?[1] ?? s.MemoryMb / 2.0, s.Id, "service.update", new() { ["service"] = name, ["sleepAfterMinutes"] = 15 });
            }
        }

        foreach (var n in c.Store.Nodes.All.Where(n => n.Status == NodeStatus.Online))
        {
            if (c.Metrics.DiskFullInDays(n) is { } days and < 21) yield return new(IdOf("disk", n.Id), "risk", $"{n.Name} runs out of disk in about {Text.Plural((int)Math.Max(1, days), "day")}", $"{c.Metrics.DiskFraction(n):P0} is used and it keeps growing at the same pace. Old images and build cache are the usual reason.", 0, 0, n.Id, "node.prune", new() { ["node"] = n.Name });
            var over = c.Scheduler.Committed(n.Id) / Scheduler.Capacity(n);
            if (over > 1.05) yield return new(IdOf("full", n.Id), "risk", $"{n.Name} has promised more memory than it has", $"Its services may use {over:P0} of what fits. If they all get busy together, some will be killed. Add a node or lower a limit.", 0, 0, n.Id);
        }

        if (c.Store.Services.All.Any(s => s.Backup is { Enabled: true }) && settings.BackupTarget is null)
            yield return new(IdOf("offsite", "fleet"), "risk", "Backups stay on this server", "They protect against mistakes, not against losing the machine. Any S3-compatible bucket works; Cloudflare R2 and Backblaze have free tiers that fit most databases.", 0, 0, "settings");
        if (!settings.AcmeEnabled && c.Store.Services.All.Any(s => s.Domains.Any(d => !d.Generated && Acme.Eligible(d.Host))))
            yield return new(IdOf("https", "fleet"), "risk", "Your domains are served without HTTPS", "Certificates are free and renew by themselves once this is on.", 0, 0, "settings", "settings.update", new() { ["acmeEnabled"] = true });
    }

    public Reply CostReport()
    {
        var cur = c.Store.Settings.Currency;
        var nodes = c.Store.Nodes.All.ToList();
        var total = nodes.Sum(n => n.MonthlyCost);
        var rows = new List<(string Project, decimal Cost, double Mb)>();
        decimal used = 0;
        foreach (var n in nodes)
        {
            var capacity = Scheduler.Capacity(n);
            foreach (var g in c.Store.Services.All.Where(s => s.Placement.Contains(n.Id)).GroupBy(s => s.Project))
            {
                var mb = g.Sum(s => s.Placement.Count(p => p == n.Id) * c.Scheduler.Demand(s));
                var cost = n.MonthlyCost * (decimal)Math.Min(1, mb / capacity);
                rows.Add((g.Key, cost, mb)); used += cost;
            }
        }
        var projects = rows.GroupBy(r => r.Project).Select(g => (Project: g.Key, Cost: g.Sum(x => x.Cost), Mb: g.Sum(x => x.Mb))).OrderByDescending(x => x.Cost).ToList();
        var saves = All().Sum(a => a.SavesMonthly);
        var budget = c.Store.Settings.MonthlyBudget;
        var text = total == 0
            ? "No node has a monthly cost set. Set it with node.update to see where the money goes."
            : $"{Text.Money(total, cur)} a month for {Text.Plural(nodes.Count, "node")}{(budget > 0 ? $" of a {Text.Money(budget, cur)} budget" : "")}. {Text.Money(used, cur)} is working, {Text.Money(total - used, cur)} is spare capacity.{(saves > 0 ? $" {Text.Money(saves, cur)} a month could be saved; see advice.list." : "")}\n\n" + Text.Table(["project", "month", "memory"], projects.Select(p => new[] { p.Project, Text.Money(p.Cost, cur), Text.Mb(p.Mb) }));
        return new Reply(text, new JsonObject
        {
            ["currency"] = cur, ["total"] = total, ["working"] = Math.Round(used, 2), ["budget"] = budget, ["couldSave"] = saves,
            ["nodes"] = new JsonArray([.. nodes.Select(n => (JsonNode?)new JsonObject { ["id"] = n.Id, ["name"] = n.Name, ["monthly"] = n.MonthlyCost, ["used"] = Math.Round(Math.Min(1, c.Scheduler.Committed(n.Id) / Scheduler.Capacity(n)), 3) })]),
            ["projects"] = new JsonArray([.. projects.Select(p => (JsonNode?)new JsonObject { ["project"] = p.Project, ["monthly"] = Math.Round(p.Cost, 2), ["memoryMb"] = Math.Round(p.Mb) })]),
        });
    }
}
