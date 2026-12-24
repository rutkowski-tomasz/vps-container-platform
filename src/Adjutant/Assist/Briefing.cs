using System.Text;
using Adjutant.Server;

namespace Adjutant.Assist;

/// <summary>Says what matters in the order it matters. Written by rules, so it is instant, free and never invents anything.</summary>
public sealed class Briefing(Control c)
{
    private static string Join(IReadOnlyList<string> x) => x.Count switch { 0 => "", 1 => x[0], _ => string.Join(", ", x.Take(x.Count - 1)) + " and " + x[^1] };

    /// <summary>A few spoken sentences.</summary>
    public string Compose(Call call)
    {
        var sb = new StringBuilder();
        var services = call.Visible.Where(s => s.PreviewOf is null).ToList();
        var states = services.Select(s => (s, st: c.Hub.Summary(s))).ToList();
        var nodes = c.Store.Nodes.All.ToList();
        var incidents = c.Store.Incidents.All.Where(i => i.ResolvedAt is null && !i.Acknowledged && call.Sees(i)).OrderByDescending(i => i.Severity).ThenByDescending(i => i.OpenedAt).ToList();

        if (services.Count == 0) return "Nothing is deployed yet. Give me a git address, an image name, or say what you need, for example “add a postgres database”.";
        if (incidents.Count == 0)
        {
            var asleep = states.Count(x => x.st.State == RunState.Asleep);
            var stopped = states.Count(x => x.st.State == RunState.Stopped);
            sb.Append($"All {(services.Count == 1 ? "is well with your service" : $"{services.Count} services are well")}");
            if (nodes.Count > 1) sb.Append($" on {nodes.Count} nodes");
            sb.Append(asleep > 0 ? $"; {asleep} {(asleep == 1 ? "is" : "are")} asleep until someone visits" : "").Append(stopped > 0 ? $", and {stopped} {(stopped == 1 ? "is" : "are")} stopped" : "").Append('.');
        }
        else
        {
            sb.Append(incidents.Count == 1 ? "One thing needs you. " : $"{Capital(Number(incidents.Count))} things need you. ").Append(incidents[0].Title).Append('.');
            if (incidents[0].Detail.Length > 0) sb.Append(' ').Append(Text.Clip(incidents[0].Detail.Split(". ")[0].TrimEnd('.'), 160)).Append('.');
            if (incidents.Count > 1) sb.Append(" Also: ").Append(Join([.. incidents.Skip(1).Take(3).Select(i => Lower(i.Title))])).Append('.');
        }

        var waiting = c.Store.Approvals.All.Where(a => a.Status == ApprovalStatus.Pending && (call.Token is null || a.By.TokenId == call.Token.Id)).ToList();
        if (waiting.Count > 0) sb.Append(waiting.Count == 1 ? $" {waiting[0].By.Name} is waiting for your permission to {Lower(waiting[0].Summary)}." : $" {waiting.Count} requests are waiting for your permission.");

        var since = Since(call.Actor.Name);
        var releases = c.Store.Deployments.All.Where(d => d.CreatedAt > since && call.Sees(d)).ToList();
        var live = releases.Where(d => d.Status == DeployStatus.Live).Select(d => c.Store.Services.Find(d.ServiceId)?.Name).OfType<string>().Distinct().ToList();
        var running = releases.Where(d => !Deployer.Terminal(d.Status)).Select(d => c.Store.Services.Find(d.ServiceId)?.Name).OfType<string>().Distinct().ToList();
        if (running.Count > 0) sb.Append($" {Join(running)} {(running.Count == 1 ? "is" : "are")} being released right now.");
        else if (live.Count > 0) sb.Append($" Since you last looked, {(live.Count <= 3 ? $"{Join(live)} went live" : $"{live.Count} services had new releases")}.");

        if (incidents.Count == 0 && call.SeesFleet())
        {
            var saves = c.Advisor.All();
            var money = saves.Sum(a => a.SavesMonthly);
            if (money > 0) sb.Append($" I see a way to save {Text.Money(money, c.Store.Settings.Currency)} a month when you have a minute.");
            else if (saves.FirstOrDefault(a => a.Kind == "risk") is { } risk) sb.Append($" One thing to look at when you have time: {Lower(risk.Title)}.");
        }
        c.Store.SetValue("seen:" + call.Actor.Name, DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString());
        return sb.ToString();
    }

    private readonly Dictionary<string, (DateTimeOffset Asked, DateTimeOffset Since)> _since = [];

    /// <summary>Reloading the page a minute later must not erase the news.</summary>
    private DateTimeOffset Since(string who)
    {
        lock (_since)
        {
            if (_since.TryGetValue(who, out var s) && DateTimeOffset.UtcNow - s.Asked < TimeSpan.FromMinutes(20)) return s.Since;
            var stored = long.TryParse(c.Store.GetValue("seen:" + who), out var t) ? DateTimeOffset.FromUnixTimeSeconds(t) : DateTimeOffset.UtcNow.AddDays(-1);
            if (stored < DateTimeOffset.UtcNow.AddDays(-14)) stored = DateTimeOffset.UtcNow.AddDays(-14);
            _since[who] = (DateTimeOffset.UtcNow, stored);
            return stored;
        }
    }

    internal static string Lower(string s) => s.Length > 1 && char.IsUpper(s[0]) && !char.IsUpper(s[1]) ? char.ToLowerInvariant(s[0]) + s[1..] : s;
    private static string Capital(string s) => char.ToUpperInvariant(s[0]) + s[1..];
    private static string Number(int n) => n switch { 2 => "two", 3 => "three", 4 => "four", 5 => "five", 6 => "six", 7 => "seven", 8 => "eight", 9 => "nine", _ => n.ToString() };

    /// <summary>The same facts laid out for an agent: dense, complete, about 300 tokens for a small fleet.</summary>
    public string Overview(Call call)
    {
        var sb = new StringBuilder();
        var cur = c.Store.Settings.Currency;
        var services = call.Visible.ToList();
        var states = services.Select(s => (s, st: c.Hub.Summary(s))).ToList();
        sb.AppendLine($"{Text.Plural(services.Count, "service")}: {string.Join(", ", states.GroupBy(x => x.st.State).OrderBy(g => g.Key).Select(g => $"{g.Count()} {Text.Enum(g.Key)}"))}".TrimEnd(' ', ':'));
        foreach (var n in c.Store.Nodes.All.OrderByDescending(n => n.Local).ThenBy(n => n.Name, StringComparer.Ordinal))
        {
            var m = c.Metrics.Latest(n.Id);
            sb.AppendLine($"node {n.Name}: {Text.Enum(n.Status)}, {n.Facts.Cpus} cpu {Text.Mb(n.Facts.MemoryMb)} {n.Facts.Arch}{(m is null ? "" : $", cpu {m[0]:0}%, memory {100 * m[1] / Math.Max(1, n.Facts.MemoryMb):0}%, disk {100 * c.Metrics.DiskFraction(n):0}%")}, promised {100 * c.Scheduler.Committed(n.Id) / Scheduler.Capacity(n):0}%{(n.MonthlyCost > 0 ? $", {Text.Money(n.MonthlyCost, cur)}/month" : "")}");
        }
        foreach (var i in c.Store.Incidents.All.Where(i => i.ResolvedAt is null && call.Sees(i)).OrderByDescending(i => i.Severity)) sb.AppendLine($"incident {i.Id} ({Text.Enum(i.Severity)}, {Text.Ago(i.OpenedAt)}): {i.Title}. {i.Detail}");
        foreach (var a in c.Store.Approvals.All.Where(a => a.Status == ApprovalStatus.Pending && (call.Token is null || a.By.TokenId == call.Token.Id))) sb.AppendLine($"waiting for approval {a.Id}: {a.Summary}");
        foreach (var d in c.Store.Deployments.All.Where(d => !Deployer.Terminal(d.Status) && call.Sees(d))) sb.AppendLine($"releasing {c.Store.Services.Find(d.ServiceId)?.Name} {d.Number}: {Text.Enum(d.Status)}");
        foreach (var (s, st) in states.Where(x => x.st.State is RunState.Failed or RunState.Degraded)) sb.AppendLine($"{s.Project}/{s.Name} is {Text.Enum(st.State)}: {Text.Clip(st.Error, 200)}");
        var busiest = states.Where(x => c.Metrics.Latest(x.s.Id) is { } m && m[1] > 0).OrderByDescending(x => c.Metrics.Latest(x.s.Id)![1]).Take(5).ToList();
        if (busiest.Count > 0) sb.AppendLine("largest: " + string.Join(", ", busiest.Select(x => $"{x.s.Project}/{x.s.Name} {c.Metrics.Latest(x.s.Id)![1]:0} MB")));
        var advice = c.Advisor.All();
        if (advice.Count > 0 && call.SeesFleet()) sb.AppendLine($"{Text.Plural(advice.Count, "suggestion")} in advice.list, first: {advice[0].Title}");
        return sb.ToString().TrimEnd();
    }
}
