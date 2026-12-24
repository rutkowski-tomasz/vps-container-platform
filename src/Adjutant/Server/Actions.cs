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
        var raw = args.ValueKind == JsonValueKind.Undefined ? "{}" : args.GetRawText();
        var text = args.ValueKind == JsonValueKind.Undefined ? "{}" : Redact(args);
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
                approval = new Approval { Id = Ids.New("apr"), Action = def.Name, Args = text, Summary = Describe(def, text), By = actor, Why = Text.Clip(why, 500), CreatedAt = DateTimeOffset.UtcNow };
                _c.Store.SetValue("approval:" + approval.Id, _c.Vault.Seal(new JsonObject { ["args"] = raw, ["project"] = token.Project }.ToJsonString()));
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
    private (string Args, string? Project)? Recall(string id)
    {
        if (_c.Store.GetValue("approval:" + id) is not { Length: > 0 } saved) return null;
        try { var o = JsonNode.Parse(_c.Vault.Unseal(saved))!; return (o["args"]!.GetValue<string>(), o["project"]?.GetValue<string>()); }
        catch (System.Security.Cryptography.CryptographicException) { return null; } // the master key was replaced
    }

    /// <summary>What the card and the audit trail show. Secrets inside env and manifests are hidden wherever they are nested.</summary>
    internal static string Redact(JsonElement args)
    {
        static void Hide(JsonNode? n)
        {
            if (n is JsonArray a) { foreach (var x in a) Hide(x); return; }
            if (n is not JsonObject o) return;
            foreach (var (k, v) in o.ToList())
            {
                if (v is null) continue;
                if (v.GetValueKind() == JsonValueKind.String && (k is "value" or "password" or "secretKey" or "target" or "basicAuth" || SecretName().IsMatch(k)) && !v.GetValue<string>().StartsWith("${{", StringComparison.Ordinal)) o[k] = "•••";
                else Hide(v);
            }
        }
        var root = JsonNode.Parse(args.GetRawText());
        Hide(root);
        return root?.ToJsonString(J.Wire.Options) ?? "{}";
    }

    private static string Describe(ActionDef def, string redacted)
    {
        var parts = JsonNode.Parse(redacted) is JsonObject o ? o.Where(p => p.Key is not ("wait" or "value" or "password" or "secretKey" or "target") && p.Value is not null).Select(p => $"{p.Key} {Text.Clip(p.Value!.GetValueKind() == JsonValueKind.String ? p.Value.GetValue<string>() : p.Value.ToJsonString(J.Wire.Options), 160)}") : [];
        return $"{def.Name.Replace('.', ' ')}: {string.Join(", ", parts)}".TrimEnd(' ', ':');
    }

    public async Task<Reply> Decide(string id, bool approve, Actor by, CancellationToken ct)
    {
        var a = _c.Store.Approvals.Get(id);
        if (a.Status != ApprovalStatus.Pending) throw new Refusal($"This request was already {Text.Enum(a.Status)}.", 409);
        (string Args, string? Project)? saved;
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
            _c.Say(by, "denied", a.By.Name, a.Summary);
            return "Denied.";
        }
        // A token revoked in the meantime must not get its wish. The assistant's own token exists only in memory.
        if (a.By.TokenId is { } tid && tid != "assistant" && _c.Store.Tokens.Find(tid) is null)
        {
            _c.Store.Approvals.Edit(id, x => x with { Status = ApprovalStatus.Expired, Result = "The token was revoked." });
            throw new Refusal("The token that asked for this has been revoked, so it was not run.", 409);
        }
        var token = new ApiToken { Id = a.By.TokenId ?? "", Name = a.By.Name, Hash = "", Scope = Risk.Destructive, Project = saved.Value.Project };
        _c.Say(by, "approved", a.By.Name, a.Summary);
        Reply reply;
        using var doc = JsonDocument.Parse(saved.Value.Args);
        try { reply = await Run(_all[a.Action], doc.RootElement, a.By, token, ct); }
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
            _c.Store.DropValue("approval:" + a.Id);
            lock (_gate) { if (_pending.Remove(a.Id, out var d)) d.TrySetResult("Nobody decided within a day, so this expired."); }
        }
        foreach (var old in _c.Store.Approvals.All.Where(a => a.Status != ApprovalStatus.Pending).OrderByDescending(a => a.CreatedAt).Skip(100).ToList()) _c.Store.Approvals.Remove(old.Id);
    }
}
