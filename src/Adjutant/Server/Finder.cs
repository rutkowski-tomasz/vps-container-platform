using System.Text.RegularExpressions;

namespace Adjutant.Server;

/// <summary>
/// Finds actions by what somebody wants, for agents that see only a few of them. Rare words count more than common ones,
/// and a word in a name counts more than one in an argument.
/// </summary>
public sealed partial class Finder
{
    [GeneratedRegex(@"[a-z0-9]+")] private static partial Regex Word();

    private static readonly HashSet<string> Noise = [.. "a an and any all are as at be by can do does for from get give has have how i if in into is it its make me my new of on one or our please set so some something that the their them this to up us use want we what when which who why will with you your".Split(' ')];

    /// <summary>What people say when they mean it, where the action's own words differ.</summary>
    private static readonly Dictionary<string, string> Also = new()
    {
        ["activity.list"] = "audit history changed changes",
        ["advice.list"] = "optimise optimize recommendations cheaper",
        ["backup.platform"] = "disaster recovery",
        ["backup.policy"] = "retention schedule nightly",
        ["backup.restore"] = "recover undo",
        ["backup.run"] = "backup dump snapshot database",
        ["channel.add"] = "alert notify notification message email",
        ["compose.deploy"] = "yaml stack",
        ["cost.report"] = "price prices money spend bill",
        ["database.url"] = "connect connection password credentials",
        ["deployment.log"] = "build failed output",
        ["domain.add"] = "https ssl tls certificate www redirect password protect login limit dns address url",
        ["incident.list"] = "wrong broken errors down failing alerts",
        ["job.set"] = "cron cronjob schedule timer nightly periodic task",
        ["metrics.get"] = "graph chart usage load slow performance ram",
        ["node.drain"] = "evacuate empty maintenance",
        ["node.join"] = "server machine vps agent connect",
        ["node.prune"] = "clean cleanup space full",
        ["node.provision"] = "add buy create server machine vps hetzner",
        ["node.remove"] = "server machine vps cancel delete",
        ["registry.set"] = "private image ghcr docker hub",
        ["secret.set"] = "api key hetzner cloudflare claude github anthropic password",
        ["service.create"] = "app website site folder upload github static preview previews pull request",
        ["service.deploy"] = "release publish push build image tag redeploy",
        ["service.exec"] = "terminal ssh console bash",
        ["service.move"] = "migrate another server",
        ["service.rollback"] = "roll back revert undo previous",
        ["service.scale"] = "instances copies horizontal",
        ["service.traffic"] = "access log visitors",
        ["service.update"] = "environment variable env memory cpu limit resources sleep preview previews pull request webhook branch volume port",
        ["storage.set"] = "bucket r2 minio offsite",
        ["template.search"] = "install apps marketplace wordpress",
        ["token.create"] = "mcp api key permission",
    };

    private readonly List<(ActionDef Def, Dictionary<string, double> Words)> _all;
    private readonly Dictionary<string, double> _rare;

    public Finder(IEnumerable<ActionDef> actions)
    {
        _all = [.. actions.Select(a => (a, Index(a)))];
        _rare = _all.SelectMany(x => x.Words.Keys).GroupBy(w => w).ToDictionary(g => g.Key, g => Math.Log(1 + (double)_all.Count / g.Count()));
    }

    private static Dictionary<string, double> Index(ActionDef a)
    {
        var words = new Dictionary<string, double>();
        void Add(string? text, double weight) { foreach (var w in Words(text ?? "")) words[w] = Math.Max(words.GetValueOrDefault(w), weight); }
        Add(a.Name, 3); Add(Also.GetValueOrDefault(a.Name), 2.5); Add(a.Description, 1.5);
        if (a.Schema["properties"] is System.Text.Json.Nodes.JsonObject p) foreach (var (name, about) in p) { Add(Spaced().Replace(name, " $1"), 0.8); Add(about?["description"]?.ToString(), 0.4); }
        return words;
    }

    [GeneratedRegex("([A-Z])")] private static partial Regex Spaced();

    private static IEnumerable<string> Words(string text) => Word().Matches(text.ToLowerInvariant()).Select(m => m.Value).Where(w => w.Length > 1 && !Noise.Contains(w)).Select(Stem);

    private static string Stem(string w) => w.Length > 5 && w.EndsWith("ing", StringComparison.Ordinal) ? w[..^3] : w.Length > 4 && w.EndsWith("ies", StringComparison.Ordinal) ? w[..^3] + "y" : w.Length > 3 && w[^1] == 's' && w[^2] != 's' ? w[..^1] : w;

    public IEnumerable<ActionDef> Find(string query)
    {
        var words = Words(query).Distinct().ToList();
        if (words.Count == 0) return query.Trim().Length == 0 ? _all.Select(x => x.Def) : [];
        var hits = _all.Select(x => (x.Def, Score: words.Sum(w => Score(x.Words, w)))).Where(x => x.Score > 0).OrderByDescending(x => x.Score).ThenBy(x => x.Def.Name, StringComparer.Ordinal).ToList();
        // A long tail of actions that share one common word only costs the reader tokens.
        return hits.Where(h => h.Score > hits[0].Score * 0.3).Select(h => h.Def);
    }

    private double Score(Dictionary<string, double> words, string w)
    {
        if (words.TryGetValue(w, out var exact)) return exact * _rare[w];
        if (w.Length < 4) return 0;
        // "deploying" finds "deploy", "cert" finds "certificate".
        return words.Where(x => x.Key.Length >= 4 && (x.Key.StartsWith(w, StringComparison.Ordinal) || w.StartsWith(x.Key, StringComparison.Ordinal))).Select(x => x.Value * _rare[x.Key] * 0.7).DefaultIfEmpty(0).Max();
    }
}
