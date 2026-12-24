using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using System.Text.Json.Serialization.Metadata;

namespace Adjutant.Server;

/// <summary>Every answer comes in two forms: text that is cheap to read, and data for programs.</summary>
/// <param name="Activity">
/// The sentence for the audit trail, which everybody with read access sees. A plain string is its own sentence, so return
/// one only when it holds no credential or command output. With the constructor nothing leaks by default: leave this out
/// and only the action's name is recorded. Empty means the action already said it through <see cref="Call.Note"/>.
/// </param>
public sealed record Reply(string Text, JsonNode? Data = null, string? Activity = null)
{
    public static implicit operator Reply(string text) => new(text, null, text);
    /// <summary>The action ran but what it set out to do did not work, such as a release that failed its health check.</summary>
    public bool Failed => Data is JsonObject o && o["ok"]?.GetValueKind() == JsonValueKind.False;
}

public sealed record Call(Control C, Actor Actor, ApiToken? Token, CancellationToken Ct)
{
    /// <summary>Records what was done before the slow part, so that the trail reads in the order things happened.</summary>
    public Action<string> Note { get; init; } = _ => { };

    /// <summary>What a person agreed to when they allowed this very call.</summary>
    public IReadOnlyList<string> Allowed { get; init; } = [];

    /// <summary>An image that was built here belongs to the service it was built for.</summary>
    public string? Image(string? image) => Token?.Project is { } p && image?.TrimStart().StartsWith("adj/", StringComparison.Ordinal) == true ? throw new Refusal($"{image} was built here for another service. This token is limited to project '{p}'.", 403) : image;

    /// <summary>Reaching outside a project takes a person, or a token that is trusted with the whole server.</summary>
    public void MayReach(IReadOnlyList<string> reach)
    {
        if (Token is null || Token is { Scope: Risk.Destructive, Project: null, Id: not "" } || reach.All(Allowed.Contains)) return;
        throw new NeedsPerson(reach);
    }

    /// <summary>Letting go of something that cannot be brought back takes the same trust as deleting it.</summary>
    public void MayLose(string what)
    {
        if (Token is null or { Scope: Risk.Destructive } || Allowed.Contains(what)) return;
        throw new NeedsPerson([what]) { Lead = "It cannot be undone", Refusal = $"This token may not delete anything, and this would {what}." };
    }

    public Service Service(string reference)
    {
        var s = C.Find(reference);
        if (Token?.Project is { } p && s.Project != p) throw new Refusal($"This token is limited to project '{p}'.", 403);
        return s;
    }

    /// <summary>For changes that would get in the way of a service on its way to another server.</summary>
    public Service Settled(string reference) => Service(reference) is var s && s.Moving is { } m ? throw new Refusal($"{s.Name} is moving to {C.Store.Nodes.Find(m.To)?.Name} right now. Try again when it is there.", 409) : s;

    public string Project(string name)
    {
        name = Ids.Slug(name);
        if (name.Length == 0) throw new Refusal("The project needs a name.");
        if (Token?.Project is { } p && name != p) throw new Refusal($"This token is limited to project '{p}'.", 403);
        return name;
    }

    public IEnumerable<Service> Visible => C.Store.Services.All.Where(s => Token?.Project is null || s.Project == Token.Project).OrderBy(s => s.Project, StringComparer.Ordinal).ThenBy(s => s.Name, StringComparer.Ordinal);

    /// <summary>Values of secrets are shown to people and to tokens trusted with everything, nobody else.</summary>
    public bool MaySeeSecrets => Token is null || Token.Scope == Risk.Destructive;
}

public sealed record ActionDef(string Name, Risk Risk, string Description, JsonNode Schema, bool FleetWide, Func<Call, JsonElement, Task<Reply>> Run, Action<JsonElement> Check);

/// <summary>
/// The one list of things Adjutant can do. The web UI, HTTP API, CLI, MCP server and assistant are all thin
/// layers over Invoke, so permissions, approvals and the audit trail cannot differ between them.
/// </summary>
public sealed partial class Actions
{
    private readonly Control _c;
    private readonly Dictionary<string, ActionDef> _all = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TaskCompletionSource<Reply>> _pending = [];
    private readonly Lock _gate = new();

    public IReadOnlyDictionary<string, ActionDef> All => _all;

    public Actions(Control c)
    {
        _c = c;
        RegisterServices();
        RegisterFleet();
        RegisterOperations();
    }

    internal JsonNode Schema<T>(JsonTypeInfo<T> info) => JsonSchemaExporter.GetJsonSchemaAsNode(info, new JsonSchemaExporterOptions
        {
            TreatNullObliviousAsNonNullable = true,
            TransformSchemaNode = static (ctx, node) =>
            {
                if (node is not JsonObject o) return node;
                // "string or null" doubles the tokens and tells the reader nothing: optional is already implied.
                if (o["type"] is JsonArray types && types.Count == 2) { var t = types.First(x => x!.GetValue<string>() != "null")!.GetValue<string>(); o["type"] = t; }
                if (o["type"] is JsonArray or null && o.ContainsKey("pattern")) { o.Remove("pattern"); o["type"] = ctx.TypeInfo.Type == typeof(int) || ctx.TypeInfo.Type == typeof(int?) || ctx.TypeInfo.Type == typeof(long?) ? "integer" : "number"; }
                if (o.ContainsKey("pattern")) o.Remove("pattern");
                if (o["default"]?.GetValueKind() is JsonValueKind.Null || o.ContainsKey("default") && o["default"] is null) o.Remove("default");
                if (o["enum"] is JsonArray e && e.Any(x => x is null)) o["enum"] = new JsonArray([.. e.Where(x => x is not null).Select(x => x!.DeepClone())]);
                var d = ctx.PropertyInfo?.AttributeProvider?.GetCustomAttributes(typeof(DescriptionAttribute), true).OfType<DescriptionAttribute>().FirstOrDefault()?.Description
                    ?? ctx.PropertyInfo?.AssociatedParameter?.AttributeProvider?.GetCustomAttributes(typeof(DescriptionAttribute), true).OfType<DescriptionAttribute>().FirstOrDefault()?.Description;
                if (d is not null) o["description"] = d;
                return o;
            },
        });

    private void Add<T>(string name, Risk risk, string description, JsonTypeInfo<T> info, Func<Call, T, Task<Reply>> run, bool fleet = false)
    {
        var schema = Schema(info);
        T Read(JsonElement json)
        {
            try { return json.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ? JsonSerializer.Deserialize("{}", info)! : json.Deserialize(info)!; }
            catch (JsonException e) { throw new Refusal($"{name}: {Explain(e)} Expected: {Usage(_all![name])}"); }
        }
        _all[name] = new ActionDef(name, risk, description, schema, fleet, (call, json) => run(call, Read(json)), json => Read(json));
    }

    private void Add<T>(string name, Risk risk, string description, JsonTypeInfo<T> info, Func<Call, T, Reply> run, bool fleet = false) => Add(name, risk, description, info, (c, a) => Task.FromResult(run(c, a)), fleet);

    private static string Explain(JsonException e)
    {
        var m = e.Message;
        if (m.Contains("missing required properties", StringComparison.Ordinal)) return "missing " + string.Join(", ", m.Split('\'').Where((_, i) => i % 2 == 1).Skip(1)) + ".";
        if (m.Contains("uplicate", StringComparison.Ordinal)) return "an argument is given twice.";
        // Ignoring a name nobody knows would report success for something that never happened.
        if (m.Contains("could not be mapped", StringComparison.Ordinal)) return $"there is no argument '{m.Split('\'')[1]}'.";
        return e.Path is { Length: > 1 } ? $"'{e.Path[2..]}' has the wrong type." : "the arguments are not valid JSON.";
    }

    public static string Usage(ActionDef a) =>
        a.Schema["properties"] is not JsonObject p || p.Count == 0 ? "no arguments"
        : string.Join(", ", p.Select(x => (a.Schema["required"] as JsonArray)?.Any(r => r!.GetValue<string>() == x.Key) == true ? x.Key : x.Key + "?"));

    private Finder? _finder;
    public IEnumerable<ActionDef> Search(string query) => (_finder ??= new Finder(_all.Values)).Find(query);

    // ── Invocation ──────────────────────────────────────────────────────────

    /// <param name="patience">How long a call that needs approval waits for the decision before returning "pending".</param>
    public async Task<Reply> Invoke(string name, JsonElement args, Actor actor, ApiToken? token, CancellationToken ct, TimeSpan patience = default, string? why = null)
    {
        if (!_all.TryGetValue(name, out var def))
        {
            var near = Search(name).Take(4).Select(a => a.Name).ToList();
            throw new Refusal($"There is no action '{name}'.{(near.Count > 0 ? $" Did you mean {string.Join(", ", near)}?" : " GET /api lists them all.")}", 404);
        }
        if (token?.Project is not null && def.FleetWide) throw new Refusal($"{name} is about the whole fleet; this token is limited to project '{token.Project}'.", 403);
        // Never queued: an agent asking to approve its own request is not a question for anybody.
        if (def.Name == "approval.decide" && actor.Kind != ActorKind.Human) throw new Refusal("Only a person can decide this.", 403);
        if (token is not null && def.Risk > token.Scope)
        {
            def.Check(args); // nobody should be asked to approve something that cannot run
            if (!token.AskAbove) throw new Refusal($"This token may only run {Text.Enum(token.Scope)} actions; {name} is {Text.Enum(def.Risk)}.", 403);
            return await Ask(def, args, actor, token, ct, patience, why);
        }
        try { return await Run(def, args, actor, token, ct); }
        catch (NeedsPerson e)
        {
            if (token is not { AskAbove: true }) throw new Refusal(e.Refusal, 403);
            return await Ask(def, args, actor, token, ct, patience, why, e);
        }
    }

    private async Task<Reply> Run(ActionDef def, JsonElement args, Actor actor, ApiToken? token, CancellationToken ct, IReadOnlyList<string>? allowed = null)
    {
        if (actor.TokenId == Assist.Telegram.Via && Assist.Telegram.Secretive.Contains(def.Name)) throw new Refusal("The answer to that is a secret, and a chat is not the place for it. Open the control room.", 403);
        try
        {
            var logged = def.Risk != Risk.Read && def.Name is not ("ask" or "approval.decide");
            var reply = await def.Run(new Call(_c, actor, token, ct) { Allowed = allowed ?? [], Note = line => { if (logged) _c.Say(actor, def.Name, Subject(args), line); } }, args);
            if (logged && reply.Activity is not "") _c.Say(actor, def.Name, Subject(args), FirstLine(reply.Activity ?? $"Ran {def.Name}."));
            return reply;
        }
        catch (Refusal e) when (def.Risk != Risk.Read) { _c.Say(actor, def.Name + " refused", Subject(args), FirstLine(Redaction.Scrub(e.Message))); throw; }
    }

    private static string FirstLine(string s) => Text.Clip(s.Split('\n')[0], 240);
    private static string? Subject(JsonElement a) => a.ValueKind != JsonValueKind.Object ? null : new[] { "service", "node", "name", "subject", "id", "project" }.Select(k => a.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null).FirstOrDefault(v => v is not null);

    // ── Approvals ───────────────────────────────────────────────────────────

    private async Task<Reply> Ask(ActionDef def, JsonElement args, Actor actor, ApiToken token, CancellationToken ct, TimeSpan patience, string? why, NeedsPerson? needs = null)
    {
        var raw = args.ValueKind == JsonValueKind.Undefined ? "{}" : args.GetRawText();
        var text = args.ValueKind == JsonValueKind.Undefined ? "{}" : Redaction.Arguments(args);
        TaskCompletionSource<Reply> done;
        Approval? approval;
        var isNew = false;
        lock (_gate)
        {
            // Asking again for the same thing joins the open request rather than stacking up cards. "The same" means the real
            // arguments, not the redacted ones on the card: what a person approves must be what runs.
            approval = _c.Store.Approvals.All.FirstOrDefault(a => a.Status == ApprovalStatus.Pending && a.Action == def.Name && a.Args == text && a.By.TokenId == token.Id && Recall(a.Id)?.Args == raw);
            if (approval is null)
            {
                isNew = true;
                approval = new Approval { Id = Ids.New("apr"), Action = def.Name, Args = text, Summary = Describe(def, text) + (needs is null ? "" : $". {needs.Lead}: {needs.Message}"), By = actor, Why = Text.Clip(why, 500), CreatedAt = DateTimeOffset.UtcNow };
                _c.Store.SetValue("approval:" + approval.Id, _c.Vault.Seal(new JsonObject { ["args"] = raw, ["project"] = token.Project, ["reach"] = needs is null ? null : new JsonArray([.. needs.Reasons.Select(r => (JsonNode?)r)]) }.ToJsonString()));
                _c.Store.Approvals.Put(approval);
            }
            if (!_pending.TryGetValue(approval.Id, out done!)) _pending[approval.Id] = done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        if (isNew) _c.Announce(approval);
        if (patience > TimeSpan.Zero)
        {
            try { return await done.Task.WaitAsync(patience, ct); } catch (TimeoutException) { }
        }
        return new Reply($"Waiting for a human to approve: {approval.Summary}\nApproval id: {approval.Id}. Call approval.get with it to see the decision; do not retry the action.", new JsonObject { ["pending"] = true, ["approval"] = approval.Id });
    }

    /// <summary>What was really asked, sealed on disk, so a decision still works after a restart.</summary>
    private (string Args, string? Project, string[] Reach)? Recall(string id)
    {
        if (_c.Store.GetValue("approval:" + id) is not { Length: > 0 } saved) return null;
        try { var o = JsonNode.Parse(_c.Vault.Unseal(saved))!; return (o["args"]!.GetValue<string>(), o["project"]?.GetValue<string>(), [.. (o["reach"] as JsonArray ?? []).Select(r => r!.GetValue<string>())]); }
        catch (System.Security.Cryptography.CryptographicException) { return null; } // the master key was replaced
    }

    /// <summary>The request as an order a person can say yes or no to. The exact arguments are on the card as well.</summary>
    internal static string Describe(ActionDef def, string redacted)
    {
        var a = JsonNode.Parse(redacted) as JsonObject ?? [];
        string V(string k) => a[k] is { } v ? Text.Clip(v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : v.ToJsonString(J.Wire.Options), 160) : "";
        bool On(string k) => a[k]?.GetValueKind() == JsonValueKind.True;
        string Of(string k) => V(k) is { Length: > 0 } v ? $"{(V("project") is { Length: > 0 } p ? p : "main")}/{v}" : "a service";
        var s = V("service");
        var others = a.Select(p => p.Key).Where(k => k is not ("service" or "wait" or "apply")).ToList();
        return def.Name switch
        {
            "service.create" => $"Create {Of("name")} from {(V("image") is { Length: > 0 } i ? i : V("repo") is { Length: > 0 } r ? r : "an upload")}",
            "service.update" => others.Count == 0 ? $"Update {s}" : $"Change {string.Join(", ", others.Select(k => k == "env" ? "variables" : k == "memoryMb" ? "memory" : k))} of {s}{(a["env"] is JsonObject env ? $" ({string.Join(", ", env.Take(6).Select(e => e.Key))})" : "")}",
            "service.deploy" => $"Release {s}{(V("image") is { Length: > 0 } i ? $" from {i}" : V("ref") is { Length: > 0 } r ? $" at {r}" : "")}",
            "service.rollback" => $"Roll {s} back{(V("release") is { Length: > 0 } n ? $" to release {n}" : "")}",
            "service.restart" or "service.stop" or "service.start" => $"{char.ToUpperInvariant(def.Name[8])}{def.Name[9..]} {s}",
            "service.scale" => $"Run {V("replicas")} replicas of {s}",
            "service.move" => $"Move {s} to {V("node")}{(On("oldCopy") ? ", back to the old data there, without what was written since" : "")}",
            "service.delete" => $"Delete {s} and {(On("deleteData") ? "all its data" : "keep its volumes")}",
            "service.exec" => $"Run “{V("command")}” inside {s}",
            "database.create" => $"Create a {V("engine")} database {Of(a.ContainsKey("name") ? "name" : "engine")}",
            "database.url" => $"Reveal the password and address of {s}",
            "template.deploy" => $"Install {V("template")} from the catalogue",
            "compose.deploy" => $"Deploy the stack {Of("name")}",
            "domain.add" => $"Point {V("host")} at {s}",
            "domain.remove" => $"Take {V("host")} away from {s}",
            "backup.run" => $"Back up {s}",
            "backup.restore" => $"Overwrite the data of {s} with {(V("backup") is { Length: > 0 } b ? $"backup {b}" : "its latest backup")}{(On("skipCopy") ? ", without keeping a copy of what is there now" : "")}",
            "secret.set" => $"{(V("value").Length == 0 ? "Remove" : "Store")} the credential {V("name")}",
            "registry.set" when V("password").Length == 0 => $"Remove the login for {V("host")}",
            "storage.set" => V("endpoint").Trim().Length == 0 ? "Stop copying backups to object storage" : $"Send all backups to {V("bucket")} at {V("endpoint")}",
            "channel.add" => V("type") == "email" ? $"Send alerts by {V("target")}" : $"Send alerts to {V("type")}, {V("target")}",
            "settings.update" => $"Change the settings {string.Join(", ", others)}",
            "token.create" => $"Create an access token for {V("name")}, for {(V("scope") is { Length: > 0 } sc ? sc : "write")} actions",
            "project.create" => $"Create the project {V("name")}",
            "node.join" => "Invite a new server",
            "node.provision" => $"Order a {V("type")} server, which costs money every month",
            "node.drain" => $"Move everything off {V("node")}{(On("withData") ? ", data included" : " that keeps no data")}",
            "node.remove" => $"Remove the server {V("node")}{(On("force") ? ", and give up all data that is only there" : "")}",
            _ => $"{def.Description.Split(". ")[0].TrimEnd('.')}{(a.Count == 0 ? "" : $" ({string.Join(", ", a.Where(p => p.Value is not null).Select(p => $"{p.Key} {V(p.Key)}"))})")}",
        };
    }

    public async Task<Reply> Decide(string id, bool approve, Actor by, CancellationToken ct)
    {
        var a = _c.Store.Approvals.Get(id);
        if (a.Status != ApprovalStatus.Pending) throw new Refusal($"This request was already {Text.Enum(a.Status)}.", 409);
        (string Args, string? Project, string[] Reach)? saved;
        TaskCompletionSource<Reply>? done;
        lock (_gate)
        {
            if (_c.Store.Approvals.Get(id).Status != ApprovalStatus.Pending) throw new Refusal("Somebody else just decided this.", 409);
            saved = Recall(id);
            _c.Store.DropValue("approval:" + id);
            _pending.Remove(id, out done);
            _c.Store.Approvals.Put(a with { Status = saved is null ? ApprovalStatus.Expired : approve ? ApprovalStatus.Approved : ApprovalStatus.Denied, DecidedBy = by.Name, DecidedAt = DateTimeOffset.UtcNow });
        }
        if (saved is null) throw new Refusal("What was asked for can no longer be read. Ask the agent to try again.", 409);
        if (!approve)
        {
            done?.TrySetResult(new Reply($"A human denied this: {a.Summary}. Do not try to reach the same result another way."));
            _c.Say(by, "denied", a.By.Name, $"Denied {a.By.Name}: {a.Summary}.");
            return "Denied.";
        }
        // A token revoked in the meantime must not get its wish. The assistant's own token exists only in memory.
        if (a.By.TokenId is { } tid && tid != "assistant" && _c.Store.Tokens.Find(tid) is null)
        {
            _c.Store.Approvals.Edit(id, x => x with { Status = ApprovalStatus.Expired, Result = "The token was revoked." });
            throw new Refusal("The token that asked for this has been revoked, so it was not run.", 409);
        }
        var token = new ApiToken { Id = a.By.TokenId ?? "", Name = a.By.Name, Hash = "", Scope = Risk.Destructive, Project = saved.Value.Project };
        _c.Say(by, "approved", a.By.Name, $"Allowed {a.By.Name}: {a.Summary}.");
        Reply reply;
        using var doc = JsonDocument.Parse(saved.Value.Args);
        try { reply = await Run(_all[a.Action], doc.RootElement, a.By, token, ct, saved.Value.Reach); }
        catch (NeedsPerson e) { var text = $"Allowed, but it now asks for more than you agreed to: {e.Message}. Ask again."; reply = new Reply(text, new JsonObject { ["ok"] = false }, text); }
        catch (Refusal e) { var text = "Approved, but it failed: " + e.Message; reply = new Reply(text, new JsonObject { ["ok"] = false }, text); }
        var open = reply.Activity is { Length: > 0 } line ? line : reply.Failed ? Text.Clip(reply.Text, 2000) : "Done.";
        // The whole answer may be the very credential that was asked for. It is kept for the one who asked, sealed, for a day.
        if (reply.Text != open) _c.Store.SetValue("approval-result:" + id, _c.Vault.Seal(Text.Clip(reply.Text, 8000)));
        _c.Store.Approvals.Edit(id, x => x with { Result = open });
        done?.TrySetResult(reply);
        return new Reply(open, reply.Failed ? new JsonObject { ["ok"] = false } : null);
    }

    /// <summary>What the requester gets to read once its request ran.</summary>
    internal string? ResultFor(Approval a, string? tokenId) =>
        a.By.TokenId != tokenId || _c.Store.GetValue("approval-result:" + a.Id) is not { } kept ? a.Result
        : tokenId == "assistant" && Assist.Telegram.Secretive.Contains(a.Action) ? "The answer is a secret, so it is not repeated in a conversation. Get it in the control room." : _c.Vault.Unseal(kept);

    public void ExpireOld()
    {
        foreach (var a in _c.Store.Approvals.All.Where(a => a.DecidedAt < DateTimeOffset.UtcNow.AddHours(-24))) _c.Store.DropValue("approval-result:" + a.Id);
        foreach (var a in _c.Store.Approvals.All.Where(a => a.Status == ApprovalStatus.Pending && a.CreatedAt < DateTimeOffset.UtcNow.AddHours(-24)).ToList())
        {
            _c.Store.Approvals.Put(a with { Status = ApprovalStatus.Expired, DecidedAt = DateTimeOffset.UtcNow });
            _c.Store.DropValue("approval:" + a.Id);
            lock (_gate) { if (_pending.Remove(a.Id, out var d)) d.TrySetResult("Nobody decided within a day, so this expired."); }
        }
        foreach (var old in _c.Store.Approvals.All.Where(a => a.Status != ApprovalStatus.Pending).OrderByDescending(a => a.CreatedAt).Skip(100).ToList()) _c.Store.Approvals.Remove(old.Id);
    }
}
