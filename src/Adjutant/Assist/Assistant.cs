using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Adjutant.Server;

namespace Adjutant.Assist;

public sealed record Proposal(string Action, JsonObject Args, string Summary)
{
    /// <summary>Reads as a button label.</summary>
    public string Summary { get; init; } = Summary.Length == 0 ? Summary : char.ToUpperInvariant(Summary[0]) + Summary[1..].TrimEnd('.', '?');
}

public sealed record Answer(string Speech)
{
    public string By { get; init; } = "rules";
    public string Conversation { get; init; } = "";
    /// <summary>Where the interface should turn its attention, for example "service/svc_1".</summary>
    public string? Go { get; init; }
    /// <summary>Something that waits for a yes.</summary>
    public Proposal? Proposal { get; init; }
    /// <summary>Longer text to read rather than hear: logs, tables, commands.</summary>
    public string? Detail { get; init; }
    public IReadOnlyList<string> Did { get; init; } = [];
    public IReadOnlyList<string> Choices { get; init; } = [];

    public JsonObject ToJson()
    {
        var o = new JsonObject { ["speech"] = Speech, ["by"] = By, ["conversation"] = Conversation };
        if (Go is not null) o["go"] = Go;
        if (Detail is not null) o["detail"] = Detail;
        if (Proposal is not null) o["proposal"] = new JsonObject { ["action"] = Proposal.Action, ["args"] = Proposal.Args.DeepClone(), ["summary"] = Proposal.Summary };
        if (Did.Count > 0) o["did"] = new JsonArray([.. Did.Select(d => (JsonNode?)d)]);
        if (Choices.Count > 0) o["choices"] = new JsonArray([.. Choices.Select(d => (JsonNode?)d)]);
        return o;
    }
}

/// <summary>
/// Understands everyday requests with plain grammar: no model, no network, microseconds. What it cannot parse goes to
/// Claude when that is enabled, with the same actions and the same permission rules as everyone else.
/// </summary>
public sealed class Assistant
{
    private sealed class Talk { public DateTimeOffset Last, Asked; public Proposal? Pending, Open; public bool Model; public string? Subject; public readonly SemaphoreSlim Turn = new(1, 1); public List<JsonNode> Messages = []; public bool Tainted; }

    private readonly Control _c;
    private readonly Dictionary<string, Talk> _talks = [];
    private readonly Claude _claude;
    private Toolbox? _tools;
    private (Regex Pattern, Func<Ctx, Task<Answer?>> Run)[]? _rules;

    public Assistant(Control c) { _c = c; _claude = new Claude(c); }

    public Toolbox Tools => _tools ??= new Toolbox(_c.Actions);
    public long TokensThisMonth => _claude.TokensThisMonth;

    private sealed record Ctx(Call Call, string Text, string Raw, Match M, Talk Talk)
    {
        public string this[string group] => M.Groups[group].Value.Trim();
    }

    public async Task<Answer> Ask(Call call, string text, string? conversation)
    {
        text = text.Trim();
        if (text.Length == 0) return new Answer("I'm listening.");
        if (text.Length > 4000) throw new Refusal("That is a bit long for a question. Keep it under 4000 characters.");
        var id = conversation is { Length: > 0 and < 60 } ? conversation : Ids.New("tlk");
        Talk talk;
        lock (_talks)
        {
            foreach (var old in _talks.Where(t => t.Value.Last < DateTimeOffset.UtcNow.AddHours(-2)).Select(t => t.Key).ToList()) _talks.Remove(old);
            var key = $"{call.Actor.Name}|{id}"; // conversations are private to whoever started them
            if (!_talks.TryGetValue(key, out talk!)) _talks[key] = talk = new Talk();
            talk.Last = DateTimeOffset.UtcNow;
        }
        await talk.Turn.WaitAsync(call.Ct);
        try
        {
            // A question is answered by the very next message or not at all: a "yes" to something else must not mean it.
            talk.Open = talk.Asked > DateTimeOffset.UtcNow - Patience ? talk.Pending : null;
            talk.Pending = null;
            var answer = await Rules(call, text, talk);
            if (answer is null)
            {
                var settings = _c.Store.Settings;
                if (settings.Assistant.LlmEnabled && settings.Secrets.ContainsKey("anthropic"))
                {
                    var (speech, did, tainted) = await _claude.Converse(call, text, talk.Messages, talk.Tainted, Tools);
                    talk.Tainted = tainted;
                    answer = new Answer(speech) { By = "claude", Did = did };
                }
                else answer = Lost(call, text);
            }
            talk.Pending = answer.Proposal;
            talk.Asked = DateTimeOffset.UtcNow;
            talk.Model = answer.By == "claude";
            return answer with { Conversation = id };
        }
        finally { talk.Turn.Release(); }
    }

    private static readonly TimeSpan Patience = TimeSpan.FromMinutes(10);

    /// <summary>What was proposed has been answered some other way, so a later "yes" must not mean it.</summary>
    public void Forget(Actor actor, string conversation) { lock (_talks) if (_talks.TryGetValue($"{actor.Name}|{conversation}", out var talk)) talk.Pending = null; }

    // ── Grammar ─────────────────────────────────────────────────────────────

    private static string Normalise(string s)
    {
        s = Regex.Replace(s.ToLowerInvariant().Replace('’', '\''), @"\s+", " ").Trim().TrimEnd('.', '!', '?');
        string before;
        do
        {
            before = s;
            s = Regex.Replace(s, @"^(hey|hi|ok|okay|so|please|adjutant|jarvis|computer|now|and|then|just|can you|could you|would you|will you|i want you to|i want to|i'd like you to|i'd like to|i need you to|let's|go ahead and|help me|quickly)[, ]+(?=\S)", "");
        } while (s != before);
        return Regex.Replace(s, @"[, ]+(please|for me|now|right now|thanks|thank you|immediately)$", "");
    }

    private static readonly string[] Engines = ["postgres", "postgresql", "mysql", "mariadb", "redis", "valkey", "mongodb", "mongo"];

    private (Regex, Func<Ctx, Task<Answer?>>)[] Build()
    {
        static Regex R(string p) => new(p, RegexOptions.CultureInvariant);
        static Func<Ctx, Task<Answer?>> F(Func<Ctx, Answer?> f) => x => Task.FromResult(f(x));
        return
        [
            (R(@"^(yes|yep|yeah|sure|do it|do that|go ahead|go|confirm|confirmed|make it so|affirmative|proceed)$"), Yes),
            (R(@"^(approved?|allow)( (it|that|this|the request))?$"), x => x.Talk.Open is null ? Waiting(x) : Yes(x)),
            (R(@"^(no|nope|cancel|never ?mind|don't|stop that|forget it|leave it|cancel (it|that))$"), F(x => x.Talk.Open is not null ? new Answer("All right, I left it as it is.") : x.Talk.Model ? null : new Answer("Nothing to cancel."))),
            (R(@"^(deny|refuse|reject)( (it|that|this|the request))?$"), Refuse),
            (R(@"^(status|report|status report|briefing|brief me|sitrep|how are (things|we|you)( doing| going)?|how is everything( doing| going)?|what's (up|new|going on|the status)|good (morning|afternoon|evening)|hello|hi|hey|anything (wrong|new|i should know)|is everything (ok|okay|fine|alright)|what needs (me|my attention|attention))\b.*$"), F(x => new Answer(_c.Briefing.Compose(x.Call)) { Go = "bridge" })),
            (R(@"^(set|add|change) (?<key>[a-z_][a-z0-9_]*) ?(=|to) ?(?<value>\S+) (on|in|for|to) (?<rest>.+)$"), SetEnv),
            (R(@"\b(what's wrong|what is wrong|wrong with|why (is|does|did|has|was|are)|diagnose|investigate|debug|troubleshoot|what happened (to|with)|what's happening with|check( on)?|how is|how's)\b"), x => WithService(x, Explain, quiet: true)),
            (R(@"\b(logs?|output)\b( (of|for|from|in))?"), x => WithService(x, Logs, quiet: true)),
            (R(@"^(run|execute|exec) [`""“]?(?<cmd>.+?)[`""”]? (in|on|inside) (?<rest>\S+( \S+)?)$"), x => WithService(x, (y, s) => Do(y, "service.exec", new() { ["service"] = Name(s), ["command"] = RawGroup(y, "cmd") }, $"run “{RawGroup(y, "cmd")}” inside {s.Name}"))),
            (R(@"^(restart|reboot|bounce|cycle)\b"), x => WithService(x, (y, s) => Do(y, "service.restart", Ref(s), $"restart {s.Name}", $"Restarted {s.Name}."))),
            (R(@"^(roll ?back|revert|undo)\b(.*?\b(to|release|version) #?(?<n>\d+))?"), x => WithService(x, Rollback)),
            (R(@"^(re ?deploy|deploy|release|ship|publish|update|build|install|launch|create|add|set up|spin up)\b.*?(?<url>https?://\S+)"), FromRepo),
            (R(@"^(run|deploy|launch|start|create|add) (the |an? )?(docker |container )?image (?<image>\S+)( (as|called|named) (?<name>[\w-]+))?"), FromImage),
            (R(@"^(create|add|make|set up|spin up|launch|give me|i need|need|start) (me )?(a |an |another |new |a new )?(?<engine>postgresql|postgres|mysql|mariadb|redis|valkey|mongodb|mongo)( database| db| cache| instance| server)?(.*?\b(called|named) (?<name>[\w-]+))?(.*?\b(in|to|for|inside) (the )?(project )?(?<project>[\w-]+)( project)?)?$"), Database),
            (R(@"^(re ?deploy|deploy|release|ship|rebuild|publish)\b(?!.*\b(server|node|vps)\b)"), Deploy),
            (R(@"^(stop|shut down|shutdown|kill|turn off|pause|switch off)\b"), x => WithService(x, (y, s) => Do(y, "service.stop", Ref(s), $"stop {s.Name}", $"{s.Name} is stopped. Its data and settings stay."))),
            (R(@"^(start|wake( up)?|turn on|boot|resume|switch on)\b"), x => WithService(x, (y, s) => Do(y, "service.start", Ref(s), $"start {s.Name}", $"{s.Name} is starting."))),
            (R(@"\b(?<n>\d+|one|two|three|four|five|six|seven|eight|nine|ten) (replicas?|copies|copy|instances?)\b|^scale\b.*?\bto (?<n>\d+|one|two|three|four|five|six|seven|eight|nine|ten)\b"), Scale),
            (R(@"\b(?<n>\d+([.,]\d+)?) ?(?<unit>mb|mib|megabytes?|megs?|gb|gib|gigabytes?|gigs?|g|m)\b"), Memory),
            (R(@"\b(keep|make)\b.*\b(awake|always on|running|warm)\b|\b(never|don't|do not|stop)\b.*\bsleep(ing)?\b"), x => WithService(x, (y, s) => Do(y, "service.update", Ref(s, ("sleepAfterMinutes", 0)), $"keep {s.Name} always on", $"{s.Name} stays on from now."))),
            (R(@"\bsleep\b(.*?\b(?<n>\d+) ?(min|minutes?|m)\b)?"), x => WithService(x, (y, s) => { var m = y["n"].Length > 0 ? int.Parse(y["n"], CultureInfo.InvariantCulture) : 15; return Do(y, "service.update", Ref(s, ("sleepAfterMinutes", m)), $"let {s.Name} sleep", $"{s.Name} will sleep after {m} idle minutes and wake on the next visit."); })),
            (R(@"^(?:drain|empty|evacuate) (?<rest>.+)$"), x => WithNode(x, (y, n) => Do(y, "node.drain", new() { ["node"] = n.Name }, $"move everything off {n.Name}"))),
            (R(@"^(remove|delete|decommission|drop) (the )?(node|server|vps|machine) (?<rest>.+)$"), x => WithNode(x, (y, n) => Do(y, "node.remove", new() { ["node"] = n.Name }, $"remove {n.Name} from the fleet"))),
            (R(@"^(move|migrate|relocate) (?<rest>.+?) (to|onto) (?<node>.+)$"), Move),
            (R(@"^(back ?up|dump|take a backup of|make a backup of)\b"), x => WithService(x, (y, s) => Do(y, "backup.run", Ref(s), $"back up {s.Name}"))),
            (R(@"^restore\b"), x => WithService(x, (y, s) => Do(y, "backup.restore", Ref(s), $"restore the latest backup of {s.Name}", null, "It replaces the data the service has now; a safety copy is made first."))),
            (R(@"^(add|connect|point|attach|assign|use|map)\b.*?(?<host>(\*\.)?([a-z0-9-]+\.)+[a-z]{2,})\b.*?\b(to|for|on|at)\b (?<rest>.+)$"), x => WithService(x with { Text = x["rest"] }, (y, s) => Do(y, "domain.add", Ref(s, ("host", x["host"])), $"add {x["host"]} to {s.Name}"))),
            (R(@"^(delete|remove|destroy|drop)\b"), x => WithService(x, (y, s) => Do(y, "service.delete", Ref(s), $"delete {s.Name}", null, s.KeepsData ? "What it has stored is kept." : null))),
            (R(@"\b(save|cheaper|optimi[sz]e|optimi[sz]ation|waste|wasting|suggest|suggestions?|advice|recommend|recommendations?|improve)\b"), F(x => Advice(x.Call))),
            (R(@"\b(costs?|spend|spending|pay|paying|bill|expensive|money|budget)\b"), F(x => { if (!x.Call.SeesFleet()) return new Answer(Limited); var r = _c.Advisor.CostReport(); return new Answer(r.Text.Split('\n')[0]) { Go = "costs", Detail = r.Text }; })),
            (R(@"^(what|which|who|show|list)\b.*\b(memory|ram|cpu|processor|traffic|requests|busiest|biggest|heaviest|slowest)\b"), F(Top)),
            (R(@"\b(what changed|what happened|what did|who (did|deployed|changed)|history|activity|recently|recent changes)\b"), F(x => { var l = _c.Store.RecentActivity(x.Call.SeesFleet() ? 8 : 200).Where(x.Call.Sees).Take(8).ToList(); return new Answer(l.Count == 0 ? "Nothing has happened yet." : string.Join(" ", l.Take(3).Select(a => Sentence($"{Text.Ago(a.At)}, {Briefing.Lower(a.Text)}")))) { Go = "activity", Detail = string.Join("\n", l.Select(a => $"{Text.Ago(a.At)}  {a.By.Name}: {a.Text}")) }; })),
            (R(@"^(order|buy|provision|rent|get|add|create) (me )?(a |an |another )?(new )?(?<type>c[a-z]{2,3}\d{2})( (server|node|vps|machine))?( in (?<region>[a-z0-9-]+))?$"), Order),
            (R(@"^(add|join|connect|register|bring|new|get|attach) (me )?(a |an |another |new |my )*(server|node|vps|machine|box)\b"), Join),
            (R(@"^(?<verb>approve|allow|deny|reject|refuse)\b"), x => x["verb"] is "approve" or "allow" ? Waiting(x) : Refuse(x)),
            (R(@"^(install|add|deploy|set up|launch|spin up|give me|i need|get|run|create|start)\b (me |a |an |the |us )*(?<what>.+)$"), Template),
            (R(@"^(go to|open|show|show me|take me to|display|view|see|list|find|where is|focus on)\b (?<rest>.+)$"), F(Show)),
            (R(@"^(help|what can you do|commands)$"), F(_ => new Answer("Tell me what you want in plain words. I can release, roll back, restart, scale, move and diagnose services, add databases and apps from the catalogue, connect domains, run backups, add servers, and tell you what things cost.") { Choices = ["What needs me?", "Which service uses the most memory?", "How can I save money?"] })),
        ];
    }

    private async Task<Answer?> Rules(Call call, string raw, Talk talk)
    {
        _rules ??= Build();
        var text = Normalise(raw);
        foreach (var (pattern, run) in _rules)
        {
            var m = pattern.Match(text);
            if (!m.Success) continue;
            try { if (await run(new Ctx(call, text, raw, m, talk)) is { } a) return a; }
            catch (Refusal e) { return new Answer(Sentence(e.Message)); }
        }
        // Just a name: show it.
        if (text.Split(' ').Length <= 4 && Services(call, text) is [var only]) { talk.Subject = only.Id; return await Explain(new Ctx(call, text, raw, Match.Empty, talk), only); }
        return null;
    }

    // ── Pieces of sentences ─────────────────────────────────────────────────

    private static string Name(Service s) => $"{s.Project}/{s.Name}";
    private static string Sentence(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..] + (s[^1] is '.' or '?' or '!' ? "" : ".");
    private static string RawGroup(Ctx x, string g) { var i = x.Raw.IndexOf(x[g], StringComparison.OrdinalIgnoreCase); return i < 0 ? x[g] : x.Raw.Substring(i, x[g].Length); }
    private static int Count(string s) => int.TryParse(s, out var n) ? n : Array.IndexOf(["zero", "one", "two", "three", "four", "five", "six", "seven", "eight", "nine", "ten"], s);

    private static JsonObject Ref(Service s, params (string Key, JsonNode Value)[] more)
    {
        var o = new JsonObject { ["service"] = Name(s) };
        foreach (var (k, v) in more) o[k] = v;
        return o;
    }

    private const string Limited = "This token only sees its own project, not the whole fleet.";

    private static List<Service> Services(Call call, string text) => Fuzzy.Find(text, call.Visible.Select(s => (s, s.Name, (string?)Name(s))));

    private async Task<Answer?> WithService(Ctx x, Func<Ctx, Service, Task<Answer?>> then, bool quiet = false)
    {
        var hits = Services(x.Call, x.Text);
        if (hits.Count == 0 && x.Talk.Subject is { } id && (Regex.IsMatch(x.Text, @"\b(it|that|this|there|them)\b") || x.Text.Split(' ').Length <= 2) && _c.Store.Services.Find(id) is { } last) hits = [last];
        if (hits.Count == 0)
        {
            if (quiet || _c.Store.Settings.Assistant.LlmEnabled) return null;
            return new Answer("Which service do you mean?") { Choices = [.. x.Call.Visible.Take(5).Select(s => $"{x.Text.Split(' ')[0]} {s.Name}")] };
        }
        if (hits.Count > 1) return new Answer($"I know {hits.Count} services by that name. Which one?") { Choices = [.. hits.Take(6).Select(s => Regex.Replace(x.Text, Regex.Escape(s.Name), Name(s)))] };
        x.Talk.Subject = hits[0].Id;
        return await then(x, hits[0]);
    }

    private async Task<Answer?> WithNode(Ctx x, Func<Ctx, FleetNode, Task<Answer?>> then)
    {
        var hits = Fuzzy.Find(x["rest"], _c.Store.Nodes.All.Select(n => (n, n.Name, (string?)null)));
        return hits.Count == 1 ? await then(x, hits[0]) : null;
    }

    /// <summary>Runs an action, or asks first when it cannot be taken back.</summary>
    /// <param name="what">A short order, "delete whoami": it becomes both the question and the label of the button.</param>
    /// <param name="note">What else is good to know before saying yes.</param>
    private async Task<Answer?> Do(Ctx x, string action, JsonObject args, string what, string? said = null, string? note = null)
    {
        var def = _c.Actions.All[action];
        if (def.Risk == Risk.Destructive && x.Call.Actor.Kind == ActorKind.Human) return new Answer($"Shall I {what}?{(note is null ? "" : " " + note)}") { Proposal = new Proposal(action, args, what) };
        return await Run(x, action, args, said);
    }

    private async Task<Answer> Run(Ctx x, string action, JsonObject args, string? said)
    {
        if (_c.Actions.All[action].Schema["properties"]?["wait"] is not null) args["wait"] = false; // speak now, report when it is done
        using var doc = JsonDocument.Parse(args.ToJsonString());
        var r = await _c.Actions.Invoke(action, doc.RootElement, x.Call.Actor, x.Call.Token, x.Call.Ct);
        var first = r.Text.Split('\n')[0];
        var service = x.Talk.Subject is { } id && _c.Store.Services.Find(id) is not null ? $"service/{id}" : null;
        return new Answer(said ?? Sentence(first)) { Go = service, Did = [$"{action} {args.ToJsonString()}"], Detail = r.Text.Contains('\n') ? r.Text : null };
    }

    // ── Handlers ────────────────────────────────────────────────────────────

    private async Task<Answer?> Yes(Ctx x)
    {
        if (x.Talk.Open is { } p) return await Run(x, p.Action, p.Args, null);
        return x.Talk.Model ? null : await Waiting(x); // Claude asked something in its own words, so the answer is Claude's
    }

    /// <summary>
    /// Reads an agent's request out and asks about exactly that one. A bare "yes" never allows anything the person has not
    /// just been told, because requests arrive at any moment.
    /// </summary>
    private Task<Answer?> Waiting(Ctx x)
    {
        var open = Requests(x);
        return Task.FromResult<Answer?>(open switch
        {
            [] => new Answer("There is nothing waiting for a yes."),
            [var a] when a.Args.Length > 2000 => new Answer($"{a.By.Name} asks for permission: {a.Summary}. The request is too long to read out, so decide in the control room.") { Go = "bridge" },
            [var a] => new Answer($"{a.By.Name} asks for permission: {a.Summary}. Shall I allow it?") { Detail = $"{a.Action} {a.Args}", Proposal = new Proposal("approval.decide", new() { ["id"] = a.Id, ["approve"] = true }, $"allow {a.By.Name}") },
            _ => new Answer($"{open.Count} requests are waiting. Decide on them one at a time on the bridge.") { Go = "bridge" },
        });
    }

    private async Task<Answer?> Refuse(Ctx x)
    {
        if (x.Talk.Open is { Action: not "approval.decide" }) return new Answer("All right, I left it as it is.");
        var id = x.Talk.Open?.Args["id"]!.GetValue<string>();
        var open = Requests(x);
        if ((id is null ? open is [var only] ? only : null : open.Find(a => a.Id == id)) is not { } a) return open.Count > 1 ? await Waiting(x) : new Answer("Nobody is waiting for an answer.");
        await _c.Actions.Decide(a.Id, false, x.Call.Actor, x.Call.Ct);
        return new Answer($"Denied. {a.By.Name} has been told.");
    }

    private List<Approval> Requests(Ctx x) => x.Call.Actor.Kind != ActorKind.Human ? [] : [.. _c.Store.Approvals.All.Where(a => a.Status == ApprovalStatus.Pending).OrderBy(a => a.CreatedAt)];

    private Task<Answer?> SetEnv(Ctx x) => WithService(x with { Text = x["rest"] }, (y, s) =>
    {
        // Variable names are upper-case by convention, and speech or grammar lower-cased them.
        var key = Regex.Match(x.Raw, Regex.Escape(x["key"]), RegexOptions.IgnoreCase).Value;
        if (!s.Env.Any(e => e.Key == key)) key = s.Env.FirstOrDefault(e => e.Key.Equals(key, StringComparison.OrdinalIgnoreCase))?.Key ?? (key.Contains('_') || key == key.ToUpperInvariant() ? key.ToUpperInvariant() : key);
        if (key.ToLowerInvariant() is "memory" or "ram" or "replicas" or "cpu") return Task.FromResult<Answer?>(null);
        return Do(y, "service.update", Ref(s, ("env", new JsonObject { [key] = RawGroup(x, "value") })), $"set {key} on {s.Name}", $"Set {key} on {s.Name}. The change is rolling out.");
    });

    private Task<Answer?> Rollback(Ctx x, Service s)
    {
        var args = Ref(s);
        if (x["n"].Length > 0) args["release"] = int.Parse(x["n"], CultureInfo.InvariantCulture);
        return Do(x, "service.rollback", args, $"roll {s.Name} back");
    }

    private async Task<Answer?> Deploy(Ctx x)
    {
        if (Services(x.Call, x.Text).Count == 0 && !Regex.IsMatch(x.Text, @"\b(it|that|this)\b")) return null; // may be a template name
        return await WithService(x, (y, s) =>
        {
            var args = Ref(s);
            var branch = Regex.Match(x.Text, @"\b(branch|tag|ref) (?<b>[\w./-]+)|\b(?!(?:from|the|a|my|its|this|that)\b)(?<b>[\w./-]+) branch\b");
            if (branch.Success) args["ref"] = branch.Groups["b"].Value;
            return Do(y, "service.deploy", args, $"release {s.Name}", $"Releasing {s.Name}. The current release serves until the new one is healthy.");
        });
    }

    private async Task<Answer?> FromRepo(Ctx x)
    {
        var url = RawGroup(x, "url").TrimEnd('.', ',');
        var name = Ids.Slug(url.TrimEnd('/').Split('/')[^1].Replace(".git", ""));
        if (Regex.Match(x.Text, @"\b(as|called|named) (?<n>[\w-]+)") is { Success: true } m) name = Ids.Slug(m.Groups["n"].Value);
        if (_c.Store.Services.All.Any(s => s.Name == name)) name = $"{name}-{Ids.New("x", 3)[2..]}";
        var a = await Do(x, "service.create", new() { ["name"] = name, ["repo"] = url }, $"deploy {url}", $"Building {name} from {url.Split("://")[1]}. I detect the framework, build it and give it an address.");
        return a is null ? null : a with { Go = GoTo(name) };
    }

    private async Task<Answer?> FromImage(Ctx x)
    {
        var image = RawGroup(x, "image");
        var name = x["name"].Length > 0 ? Ids.Slug(x["name"]) : Ids.Slug(Node.Docker.SplitImage(image).Name.Split('/')[^1]);
        var a = await Do(x, "service.create", new() { ["name"] = name, ["image"] = image }, $"run {image}", $"Starting {name} from {image}.");
        return a is null ? null : a with { Go = GoTo(name) };
    }

    private string? GoTo(string name) => _c.Store.Services.All.Where(s => s.Name == name).MaxBy(s => s.CreatedAt) is { } s ? $"service/{s.Id}" : null;

    private async Task<Answer?> Database(Ctx x)
    {
        var engine = x["engine"] switch { "postgresql" => "postgres", "valkey" => "redis", "mongo" => "mongodb", var e => e };
        var project = x["project"].Length > 0 ? Ids.Slug(x["project"]) : "main";
        var name = x["name"].Length > 0 ? Ids.Slug(x["name"]) : engine == "redis" ? "cache" : "db";
        for (var i = 2; _c.Store.Services.All.Any(s => s.Project == project && s.Name == name); i++) name = $"{(engine == "redis" ? "cache" : "db")}{i}";
        var a = await Do(x, "database.create", new() { ["engine"] = engine, ["name"] = name, ["project"] = project }, $"create a {engine} database", $"Creating {name}, a {engine} database, in {project}. Services there can use ${{{{{name}.URL}}}} to reach it. It is backed up every night.");
        return a is null ? null : a with { Go = GoTo(name) };
    }

    private Task<Answer?> Scale(Ctx x) => WithService(x, (y, s) =>
    {
        var n = Count(x["n"]);
        return Do(y, "service.scale", Ref(s, ("replicas", n)), $"run {n} replicas of {s.Name}", $"{s.Name} is going to {Text.Plural(n, "replica")}.");
    });

    private Task<Answer?> Memory(Ctx x) => WithService(x, (y, s) =>
    {
        var n = double.Parse(x["n"].Replace(',', '.'), CultureInfo.InvariantCulture) * (x["unit"].StartsWith('g') ? 1024 : 1);
        return Do(y, "service.update", Ref(s, ("memoryMb", (int)n)), $"give {s.Name} {Text.Mb(n)}", $"{s.Name} gets {Text.Mb(n)}. The change is rolling out.");
    }, quiet: true);

    private Task<Answer?> Move(Ctx x)
    {
        var nodes = Fuzzy.Find(x["node"], _c.Store.Nodes.All.Select(n => (n, n.Name, (string?)null)));
        if (nodes.Count != 1) return Task.FromResult<Answer?>(null);
        return WithService(x with { Text = x["rest"] }, (y, s) => Do(y, "service.move", Ref(s, ("node", nodes[0].Name)), $"move {s.Name} to {nodes[0].Name}", Fleet.Movable(s) ? $"Moving {s.Name} to {nodes[0].Name}. It keeps serving while it moves." : null));
    }

    private async Task<Answer?> Join(Ctx x)
    {
        var r = await _c.Actions.Invoke("node.join", default, x.Call.Actor, x.Call.Token, x.Call.Ct);
        return new Answer("Run this on the new server and it joins by itself. The command works once, for an hour.") { Detail = r.Data!["command"]!.GetValue<string>(), Go = "bridge" };
    }

    private Task<Answer?> Order(Ctx x)
    {
        var args = new JsonObject { ["type"] = x["type"] };
        if (x["region"].Length > 0) args["region"] = x["region"];
        return Do(x, "node.provision", args, $"order a {x["type"]}{(x["region"].Length > 0 ? $" in {x["region"]}" : "")}", null, "It costs money every month until you remove it.");
    }

    private async Task<Answer?> Template(Ctx x)
    {
        var what = Regex.Replace(x["what"], @"\b(app|application|service|instance|template|from the catalogue)\b", "").Trim();
        var project = "main";
        if (Regex.Match(what, @"^(?<w>.+?) (in|to|for) (the )?(project )?(?<p>[\w-]+)( project)?$") is { Success: true } m) (what, project) = (m.Groups["w"].Value, Ids.Slug(m.Groups["p"].Value));
        var id = Ids.Slug(what);
        var hit = Templates.All.GetValueOrDefault(id) ?? Templates.All.Values.FirstOrDefault(t => Fuzzy.Flat(t.Id) == Fuzzy.Flat(what) || Fuzzy.Flat(t.Title) == Fuzzy.Flat(what));
        if (hit is not null)
        {
            var a = await Do(x, "template.deploy", new() { ["template"] = hit.Id, ["project"] = project }, $"install {hit.Title}", $"Installing {hit.Title}. {Sentence(hit.Slogan)}");
            return a is null ? null : a with { Go = GoTo(Ids.Slug(hit.Id)) };
        }
        var near = Templates.Search(what, null).Take(5).ToList();
        if (near.Count == 0 || what.Split(' ').Length > 3) return null;
        return new Answer($"There is no {what} in the catalogue, but these come close.") { Choices = [.. near.Select(t => $"install {t.Id}")], Detail = string.Join("\n", near.Select(t => $"{t.Id}: {t.Slogan}")) };
    }

    private Answer? Show(Ctx x)
    {
        var rest = x["rest"];
        foreach (var (word, go) in new[] { ("cost", "costs"), ("spending", "costs"), ("catalog", "new"), ("template", "new"), ("setting", "settings"), ("token", "access"), ("agent", "access"), ("activity", "activity"), ("audit", "activity"), ("bridge", "bridge"), ("home", "bridge"), ("overview", "bridge"), ("everything", "bridge"), ("all services", "bridge"), ("services", "services"), ("nodes", "bridge"), ("servers", "bridge"), ("fleet", "bridge") })
            if (rest.Contains(word, StringComparison.Ordinal) && Services(x.Call, rest).Count == 0) return new Answer("Here you are.") { Go = go };
        if (Services(x.Call, rest) is [var s]) { x.Talk.Subject = s.Id; return new Answer($"{Sentence(s.Name)[..^1]}, {Text.Enum(_c.Hub.Summary(s).State)}.") { Go = $"service/{s.Id}" }; }
        if (Fuzzy.Find(rest, _c.Store.Nodes.All.Select(n => (n, n.Name, (string?)null))) is [var node]) return new Answer($"{node.Name}, {Text.Enum(node.Status)}.") { Go = $"node/{node.Id}" };
        return null;
    }

    private Answer Advice(Call call)
    {
        if (!call.SeesFleet()) return new Answer(Limited);
        var l = _c.Advisor.All();
        if (l.Count == 0) return new Answer("I have nothing to improve right now. Memory limits, idle services, disks and backups all look sensible.");
        var top = l[0];
        return new Answer($"{Sentence(top.Title)} {top.Detail}{(l.Count > 1 ? $" There {(l.Count == 2 ? "is one more suggestion" : $"are {l.Count - 1} more suggestions")}." : "")}{(top.Action is null ? "" : " Shall I take care of the first one?")}")
        {
            Go = "costs", Proposal = top.Action is null ? null : new Proposal(top.Action, (JsonObject)top.Args!.DeepClone(), top.Title), Detail = string.Join("\n", l.Select(a => a.Title)),
        };
    }

    private Answer? Top(Ctx x)
    {
        var (index, unit) = Regex.IsMatch(x.Text, "cpu|processor") ? (0, "cpu") : Regex.IsMatch(x.Text, "traffic|requests|busiest") ? (2, "requests") : Regex.IsMatch(x.Text, "slowest") ? (5, "latency") : (1, "memory");
        var l = x.Call.Visible.Select(s => (s, m: _c.Metrics.Latest(s.Id))).Where(y => y.m is not null && y.m[index] > 0).OrderByDescending(y => y.m![index]).Take(5).ToList();
        if (l.Count == 0) return new Answer("Nothing is using a noticeable amount right now.");
        string Show(float[] m) => unit switch { "cpu" => $"{m[0] / 10:0.#}% of a core", "requests" => $"{m[2]:0.##} requests a second", "latency" => $"{m[5]:0} ms at the 95th percentile", _ => $"{m[1]:0} MB" };
        x.Talk.Subject = l[0].s.Id;
        return new Answer($"{Sentence(l[0].s.Name)[..^1]}, with {Show(l[0].m!)}.{(l.Count > 1 ? $" Then {l[1].s.Name} with {Show(l[1].m!)}." : "")}") { Go = $"service/{l[0].s.Id}", Detail = string.Join("\n", l.Select(y => $"{Name(y.s)}  {Show(y.m!)}")) };
    }

    private async Task<Answer?> Logs(Ctx x, Service s)
    {
        var grep = Regex.Match(x.Raw, @"\b(with|containing|matching|about|for)\b [""“'](?<g>[^""”']+)", RegexOptions.IgnoreCase).Groups["g"].Value;
        var logs = await _c.Logs(s, 40, grep.Length > 0 ? grep : null, null, x.Call.Ct);
        return new Answer(logs.Length == 0 ? $"{s.Name} has written nothing{(grep.Length > 0 ? $" about {grep}" : "")}." : $"These are the latest lines from {s.Name}.") { Go = $"service/{s.Id}/logs", Detail = logs.Length == 0 ? null : logs };
    }

    /// <summary>Works out the likely cause from evidence at hand, and offers the fix.</summary>
    private Task<Answer?> Explain(Ctx x, Service s)
    {
        var go = $"service/{s.Id}";
        var st = _c.Hub.Summary(s);
        var m = _c.Metrics.Latest(s.Id);
        var last = _c.Store.Deployments.All.Where(d => d.ServiceId == s.Id).MaxBy(d => d.Number);
        var open = _c.Store.Incidents.All.Where(i => i.Subject == s.Id && i.ResolvedAt is null).OrderByDescending(i => i.Severity).ToList();
        var fresh = last is { Status: DeployStatus.Live } && DateTimeOffset.UtcNow - (last.FinishedAt ?? last.CreatedAt) < TimeSpan.FromHours(1);
        var before = _c.Store.Deployments.All.Where(d => d.ServiceId == s.Id && d.Status == DeployStatus.Live && d.Number < (last?.Number ?? 0)).MaxBy(d => d.Number);
        Answer A(string text, Proposal? p = null, string? detail = null) => new(text) { Go = go, Proposal = p, Detail = detail };
        Proposal? Back() => before is null ? null : new("service.rollback", Ref(s, ("release", before.Number)), $"roll {s.Name} back to release {before.Number}");

        Answer answer;
        if (s.Stopped) answer = A($"{s.Name} is stopped, on purpose. Shall I start it?", new("service.start", Ref(s), $"start {s.Name}"));
        else if (open.FirstOrDefault(i => i.Kind == "oom") is { } oom)
        {
            var to = (int)(Math.Ceiling(s.MemoryMb * 1.5 / 64) * 64);
            answer = A($"{s.Name} ran out of memory {Text.Ago(oom.OpenedAt)}. Its limit is {s.MemoryMb} MB. Shall I give it {to} MB?", new("service.update", Ref(s, ("memoryMb", to)), $"give {s.Name} {to} MB"), oom.Evidence);
        }
        else if (last is { Status: DeployStatus.Failed })
        {
            var reason = Text.Clip((last.Error ?? "unknown reason").Split('\n')[0], 220);
            answer = A($"Release {last.Number} of {s.Name} failed {Text.Ago(last.CreatedAt)}: {Sentence(reason)} {(before is null && st.State != RunState.Running ? "Nothing is serving yet." : "The release before it is still serving, so visitors notice nothing.")}", null, Text.Tail(_c.Deployer.ReadLog(last.Id).TrimEnd(), 3000));
        }
        else if (open.FirstOrDefault(i => i.Kind == "crash") is { } crash)
        {
            var line = crash.Evidence?.Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Trim();
            var guess = fresh ? $" It started after release {last!.Number}{(before is null ? "" : $". Shall I roll back to {before.Number}?")}" : "";
            answer = A($"{Sentence(crash.Title)}{(line is null ? "" : $" The last thing it said was: {Text.Clip(line, 160)}")}{guess}", fresh ? Back() : null, crash.Evidence);
        }
        else if (m is not null && m[3] > 2 && m[2] > 0.05) answer = A($"{m[3]:0}% of requests to {s.Name} end in a server error.{(fresh ? $" That may be release {last!.Number}, from {Text.Ago(last.CreatedAt)}.{(before is null ? "" : $" Shall I roll back to {before.Number}?")}" : " The logs are open for you.")}", fresh ? Back() : null);
        else if (open.Count > 0) answer = A($"{Sentence(open[0].Title)} {open[0].Detail}", null, open[0].Evidence);
        else if (st.State == RunState.Asleep) answer = A($"{s.Name} is healthy and asleep. The next request wakes it.");
        else if (st.State is RunState.Failed or RunState.Degraded) answer = A($"{s.Name} is {Text.Enum(st.State)}. {Sentence(st.Error ?? "The node gave no reason.")}", null, st.Logs);
        else if (st.State is RunState.Starting or RunState.Pending) answer = A(s.ActiveDeployment is null ? $"{s.Name} has not been released yet." : $"{s.Name} is starting. {Sentence(st.Error ?? "It has not answered its health check so far.")}");
        else if (s.Kind == ServiceKind.Static) answer = A($"{s.Name} is fine. The edge serves it directly, so there is no container that could fail.");
        else answer = A($"{s.Name} looks healthy{(m is null ? "" : $": {m[1]:0} of {s.MemoryMb} MB, {m[0] / 10:0.#}% of a core{(m[2] > 0 ? $", {m[2]:0.##} requests a second at {m[5]:0} ms" : "")}")}.");
        return Task.FromResult<Answer?>(answer);
    }

    private Answer Lost(Call call, string text)
    {
        var some = call.Visible.FirstOrDefault()?.Name ?? "api";
        return new Answer("I did not understand that. Say it more simply, or turn on Claude in Settings for free-form questions.") { Choices = [$"what's wrong with {some}", "add a postgres database", "how can I save money", "what changed recently"] };
    }
}
