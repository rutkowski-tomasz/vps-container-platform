using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using System.Text.Json.Serialization.Metadata;

namespace Adjutant.Server;

/// <summary>Every answer comes in two forms: text that is cheap to read, and data for programs.</summary>
public sealed record Reply(string Text, JsonNode? Data = null)
{
    public static implicit operator Reply(string text) => new(text);
    /// <summary>The action ran but what it set out to do did not work, such as a release that failed its health check.</summary>
    public bool Failed => Data is JsonObject o && o["ok"]?.GetValueKind() == JsonValueKind.False;
}

public sealed record Call(Control C, Actor Actor, ApiToken? Token, CancellationToken Ct)
{
    public Service Service(string reference)
    {
        var s = C.Find(reference);
        if (Token?.Project is { } p && s.Project != p) throw new Refusal($"This token is limited to project '{p}'.", 403);
        return s;
    }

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

public sealed record ActionDef(string Name, Risk Risk, string Description, JsonNode Schema, bool FleetWide, Func<Call, JsonElement, Task<Reply>> Run);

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
        _all[name] = new ActionDef(name, risk, description, schema, fleet, async (call, json) =>
        {
            T args;
            try { args = json.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ? JsonSerializer.Deserialize("{}", info)! : json.Deserialize(info)!; }
            catch (JsonException e) { throw new Refusal($"{name}: {Explain(e)} Expected: {Usage(_all![name])}"); }
            return await run(call, args);
        });
    }

    private void Add<T>(string name, Risk risk, string description, JsonTypeInfo<T> info, Func<Call, T, Reply> run, bool fleet = false) => Add(name, risk, description, info, (c, a) => Task.FromResult(run(c, a)), fleet);

    private static string Explain(JsonException e)
    {
        var m = e.Message;
        if (m.Contains("missing required properties", StringComparison.Ordinal)) return "missing " + string.Join(", ", m.Split('\'').Where((_, i) => i % 2 == 1).Skip(1)) + ".";
        return e.Path is { Length: > 1 } ? $"'{e.Path[2..]}' has the wrong type." : "the arguments are not valid JSON.";
    }

    public static string Usage(ActionDef a) =>
        a.Schema["properties"] is not JsonObject p || p.Count == 0 ? "no arguments"
        : string.Join(", ", p.Select(x => (a.Schema["required"] as JsonArray)?.Any(r => r!.GetValue<string>() == x.Key) == true ? x.Key : x.Key + "?"));

    public IEnumerable<ActionDef> Search(string query)
    {
        var words = query.ToLowerInvariant().Split([' ', '.', '_', '-'], StringSplitOptions.RemoveEmptyEntries).Where(w => w.Length > 1).ToList();
        return _all.Values.Select(a => (a, score: words.Sum(w => (a.Name.Contains(w, StringComparison.OrdinalIgnoreCase) ? 3 : 0) + (a.Description.Contains(w, StringComparison.OrdinalIgnoreCase) ? 1 : 0)))).Where(x => x.score > 0 || words.Count == 0).OrderByDescending(x => x.score).Select(x => x.a);
    }

    // ── Invocation ──────────────────────────────────────────────────────────

    /// <param name="patience">How long a call that needs approval waits for the decision before returning "pending".</param>
    public async Task<Reply> Invoke(string name, JsonElement args, Actor actor, ApiToken? token, CancellationToken ct, TimeSpan patience = default, string? why = null)
    {
        if (!_all.TryGetValue(name, out var def))
        {
            var near = Search(name).Take(4).Select(a => a.Name).ToList();
            throw new Refusal($"There is no action '{name}'.{(near.Count > 0 ? $" Did you mean {string.Join(", ", near)}?" : " GET /api lists them all.")}", 404);
        }
        if (token?.Project is not null && def.FleetWide && def.Risk != Risk.Read) throw new Refusal($"{name} affects the whole fleet; this token is limited to project '{token.Project}'.", 403);
        // Never queued: an agent asking to approve its own request is not a question for anybody.
        if (def.Name == "approval.decide" && actor.Kind != ActorKind.Human) throw new Refusal("Only a person can decide this.", 403);
        if (token is not null && def.Risk > token.Scope)
        {
            if (!token.AskAbove) throw new Refusal($"This token may only run {Text.Enum(token.Scope)} actions; {name} is {Text.Enum(def.Risk)}.", 403);
            return await Ask(def, args, actor, token, ct, patience, why);
        }
        return await Run(def, args, actor, token, ct);
    }

    private async Task<Reply> Run(ActionDef def, JsonElement args, Actor actor, ApiToken? token, CancellationToken ct)
    {
        try
        {
            var reply = await def.Run(new Call(_c, actor, token, ct), args);
            if (def.Risk != Risk.Read && def.Name is not ("ask" or "approval.decide")) _c.Say(actor, def.Name, Subject(args), FirstLine(reply.Text));
            return reply;
        }
        catch (Refusal e) when (def.Risk != Risk.Read) { _c.Say(actor, def.Name + " refused", Subject(args), e.Message); throw; }
    }

    private static string FirstLine(string s) => Text.Clip(s.Split('\n')[0], 240);
    private static string? Subject(JsonElement a) => a.ValueKind != JsonValueKind.Object ? null : new[] { "service", "node", "name", "subject", "id", "project" }.Select(k => a.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null).FirstOrDefault(v => v is not null);

    // ── Approvals ───────────────────────────────────────────────────────────

    private async Task<Reply> Ask(ActionDef def, JsonElement args, Actor actor, ApiToken token, CancellationToken ct, TimeSpan patience, string? why)
    {
        var text = args.ValueKind == JsonValueKind.Undefined ? "{}" : Redact(args);
        // Asking again for the same thing joins the open request rather than stacking up cards.
        var approval = _c.Store.Approvals.All.FirstOrDefault(a => a.Status == ApprovalStatus.Pending && a.Action == def.Name && a.Args == text && a.By.TokenId == token.Id);
        TaskCompletionSource<Reply> done;
        lock (_gate)
        {
            approval ??= _c.Store.Approvals.Put(new Approval { Id = Ids.New("apr"), Action = def.Name, Args = text, Summary = Describe(def, args), By = actor, Why = Text.Clip(why, 500), CreatedAt = DateTimeOffset.UtcNow });
            if (!_pending.TryGetValue(approval.Id, out done!)) _pending[approval.Id] = done = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _approvalArgs[approval.Id] = (args.ValueKind == JsonValueKind.Undefined ? default : args.Clone(), token);
        }
        _c.Announce(approval);
        if (patience > TimeSpan.Zero)
        {
            try { return await done.Task.WaitAsync(patience, ct); } catch (TimeoutException) { }
        }
        return new Reply($"Waiting for a human to approve: {approval.Summary}\nApproval id: {approval.Id}. Call approval.get with it to see the decision; do not retry the action.", new JsonObject { ["pending"] = true, ["approval"] = approval.Id });
    }

    private readonly Dictionary<string, (JsonElement Args, ApiToken Token)> _approvalArgs = [];

    private static string Redact(JsonElement args)
    {
        var o = JsonNode.Parse(args.GetRawText());
        if (o is JsonObject obj) foreach (var k in new[] { "value", "password", "secretKey", "target", "basicAuth" }) if (obj[k] is not null) obj[k] = "•••";
        return o?.ToJsonString() ?? "{}";
    }

    private static string Describe(ActionDef def, JsonElement args)
    {
        var parts = args.ValueKind == JsonValueKind.Object ? args.EnumerateObject().Where(p => p.Name is not ("wait" or "value" or "password" or "secretKey")).Select(p => $"{p.Name} {Text.Clip(p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() : p.Value.GetRawText(), 120)}") : [];
        return $"{def.Name.Replace('.', ' ')}: {string.Join(", ", parts)}".TrimEnd(' ', ':');
    }

    public async Task<Reply> Decide(string id, bool approve, Actor by, CancellationToken ct)
    {
        var a = _c.Store.Approvals.Get(id);
        if (a.Status != ApprovalStatus.Pending) throw new Refusal($"This request was already {Text.Enum(a.Status)}.", 409);
        (JsonElement Args, ApiToken Token) saved;
        TaskCompletionSource<Reply>? done;
        lock (_gate) { _pending.Remove(id, out done); if (!_approvalArgs.Remove(id, out saved)) { _c.Store.Approvals.Put(a with { Status = ApprovalStatus.Expired, DecidedAt = DateTimeOffset.UtcNow }); throw new Refusal("The control plane restarted since this was requested. Ask the agent to try again.", 409); } }
        if (!approve)
        {
            _c.Store.Approvals.Put(a with { Status = ApprovalStatus.Denied, DecidedBy = by.Name, DecidedAt = DateTimeOffset.UtcNow });
            done?.TrySetResult(new Reply($"A human denied this: {a.Summary}. Do not try to reach the same result another way."));
            _c.Say(by, "denied", a.By.Name, a.Summary);
            return "Denied.";
        }
        _c.Store.Approvals.Put(a with { Status = ApprovalStatus.Approved, DecidedBy = by.Name, DecidedAt = DateTimeOffset.UtcNow });
        _c.Say(by, "approved", a.By.Name, a.Summary);
        Reply reply;
        try { reply = await Run(_all[a.Action], saved.Args, a.By, saved.Token with { Scope = Risk.Destructive }, ct); }
        catch (Refusal e) { reply = new Reply("Approved, but it failed: " + e.Message); }
        _c.Store.Approvals.Edit(id, x => x with { Result = Text.Clip(reply.Text, 2000) });
        done?.TrySetResult(reply);
        return reply;
    }

    public void ExpireOld()
    {
        foreach (var a in _c.Store.Approvals.All.Where(a => a.Status == ApprovalStatus.Pending && a.CreatedAt < DateTimeOffset.UtcNow.AddHours(-24)).ToList())
        {
            _c.Store.Approvals.Put(a with { Status = ApprovalStatus.Expired, DecidedAt = DateTimeOffset.UtcNow });
            lock (_gate) { _approvalArgs.Remove(a.Id); if (_pending.Remove(a.Id, out var d)) d.TrySetResult("Nobody decided within a day, so this expired."); }
        }
        foreach (var old in _c.Store.Approvals.All.Where(a => a.Status != ApprovalStatus.Pending).OrderByDescending(a => a.CreatedAt).Skip(100).ToList()) _c.Store.Approvals.Remove(old.Id);
    }
}
