using System.Text.Json;
using System.Text.Json.Nodes;

namespace Adjutant.Server;

public sealed partial class Actions
{
    private void RegisterOperations()
    {
        Add("overview", Risk.Read, "The whole fleet at a glance: health, problems, pending approvals, load and cost. Start here", A.NoArgs, (c, _) => new Reply(_c.Briefing.Overview(c)));

        Add("incident.list", Risk.Read, "Open problems", A.IncidentArgs, (c, a) =>
        {
            var l = _c.Store.Incidents.All.Where(i => c.Sees(i) && (a.All || i.ResolvedAt is null)).OrderByDescending(i => i.OpenedAt).Take(50).ToList();
            return new Reply(l.Count == 0 ? "No open incidents." : string.Join("\n", l.Select(i => $"{i.Id}  {Text.Enum(i.Severity)}  {Text.Ago(i.OpenedAt)}{(i.ResolvedAt is null ? "" : " (resolved)")}  {i.Title}. {i.Detail}")), J.Array(l, J.Wire.Incident));
        });
        Add("incident.acknowledge", Risk.Write, "Mark a problem as seen, so it stops asking for attention", A.IdArgs, (c, a) => { var i = c.Incident(a.Id); _c.Store.Incidents.Edit(a.Id, x => x with { Acknowledged = true }); return $"Acknowledged: {i.Title}."; });
        Add("incident.resolve", Risk.Write, "Close a problem", A.IdArgs, (c, a) => { var i = c.Incident(a.Id); _c.Watch.Resolve(a.Id); return $"Resolved: {i.Title}."; });

        Add("approval.list", Risk.Read, "Actions agents are waiting for a human to allow", A.NoArgs, (c, _) => { var l = _c.Store.Approvals.All.Where(x => x.Status == ApprovalStatus.Pending && (c.Actor.Kind == ActorKind.Human || x.By.TokenId == c.Token?.Id)).OrderBy(x => x.CreatedAt).ToList(); return new Reply(l.Count == 0 ? "Nothing is waiting." : string.Join("\n", l.Select(x => $"{x.Id}  {x.By.Name}, {Text.Ago(x.CreatedAt)}: {x.Summary}")), J.Array(l, J.Wire.Approval)); });
        Add("approval.get", Risk.Read, "The decision on an approval request, and the result if it ran", A.IdArgs, (c, a) => { var x = _c.Store.Approvals.Get(a.Id); if (c.Actor.Kind != ActorKind.Human && x.By.TokenId != c.Token?.Id) throw new Refusal("That request belongs to another token.", 403); return new Reply(x.Status == ApprovalStatus.Pending ? "Still waiting for a human." : $"{Text.Enum(x.Status)}{(x.DecidedBy is null ? "" : $" by {x.DecidedBy}")}.{(x.Result is null ? "" : "\n" + _c.Actions.ResultFor(x, c.Token?.Id))}", J.Node(x with { Result = _c.Actions.ResultFor(x, c.Token?.Id) }, J.Wire.Approval)); });
        Add("approval.decide", Risk.Destructive, "Allow or deny a waiting action. Humans only", A.DecideArgs, (c, a) => c.Actor.Kind == ActorKind.Human ? Decide(a.Id, a.Approve, c.Actor, c.Ct) : throw new Refusal("Only a signed-in person can decide this.", 403), fleet: true);

        Add("activity.list", Risk.Read, "Who did what, newest first", A.ActivityArgs, (c, a) => { var l = _c.Store.RecentActivity(Math.Clamp(a.Limit, 1, 200)).Where(x => c.Token?.Project is not { } p || x.By.TokenId == c.Token.Id || x.Subject?.StartsWith(p + "/", StringComparison.Ordinal) == true).Where(x => a.Subject is null || x.Subject?.Contains(a.Subject, StringComparison.OrdinalIgnoreCase) == true).ToList(); return new Reply(string.Join("\n", l.Select(x => $"{Text.Ago(x.At),-9} {x.By.Name,-14} {x.Text}")), J.Array(l, J.Wire.Activity)); });

        Add("cost.report", Risk.Read, "What the fleet costs per month, per project, and what could be saved", A.NoArgs, (c, _) => _c.Advisor.CostReport(), fleet: true);
        Add("advice.list", Risk.Read, "Concrete suggestions to save money or avoid trouble, each with the action that carries it out", A.NoArgs, (c, _) => { var l = _c.Advisor.All(); return new Reply(l.Count == 0 ? "Nothing to suggest right now." : string.Join("\n", l.Select(x => $"{x.Id}  {x.Title}. {x.Detail}{(x.Action is null ? "" : $"  → {x.Action} {x.Args?.ToJsonString()}")}")), new JsonArray([.. l.Select(x => (JsonNode?)x.ToJson())])); }, fleet: true);
        Add("advice.apply", Risk.Write, "Carry out a suggestion", A.AdviceArgs, async (c, a) =>
        {
            var x = _c.Advisor.All().FirstOrDefault(x => x.Id == a.Id) ?? throw new Refusal("That suggestion no longer applies.", 404);
            if (x.Action is null) throw new Refusal("This one needs a person; there is no action to run.");
            using var doc = JsonDocument.Parse(x.Args?.ToJsonString() ?? "{}");
            return await Invoke(x.Action, doc.RootElement, c.Actor, c.Token, c.Ct) with { Activity = "" }; // recorded by the action itself
        }, fleet: true);

        Add("manifest.plan", Risk.Read, "Compare a desired project description with reality, without changing anything", A.ManifestArgs, (c, a) => { var p = Manifest.Plan(_c, c, a.Manifest, a.Prune); return new Reply(p.Describe(), new JsonObject { ["hash"] = p.Hash, ["changes"] = p.Steps.Count }); });
        Add("manifest.apply", Risk.Write, "Make a project match its description. Pass the plan hash to be sure nothing changed in between", A.ManifestArgs, async (c, a) =>
        {
            var p = Manifest.Plan(_c, c, a.Manifest, a.Prune);
            if (a.PlanHash is not null && a.PlanHash != p.Hash) throw new Refusal("The plan changed since you reviewed it. Run manifest.plan again.", 409);
            var done = new List<string>();
            foreach (var step in p.Steps)
            {
                using var doc = JsonDocument.Parse(step.Args.ToJsonString());
                var r = await Invoke(step.Action, doc.RootElement, c.Actor, c.Token, c.Ct);
                done.Add(r.Text.Split('\n')[0]);
                if (r.Failed) { done.Add("Stopped here because that step failed."); break; }
            }
            return new Reply(done.Count == 0 ? "Already up to date." : string.Join("\n", done), null, "");
        });
        Add("manifest.export", Risk.Read, "Describe a project as a manifest you can keep in git. Secret values are left out", A.ExportArgs, (c, a) => { var m = Manifest.Export(_c, c.Project(a.Project)); return new Reply(m.ToJsonString(new JsonSerializerOptions(J.Wire.Options) { WriteIndented = true }), m); });

        Add("ask", Risk.Read, "Say what you want in plain words. Simple requests are understood without a model", A.AskArgs, async (c, a) => { var r = await _c.Assistant.Ask(c, a.Text, a.Conversation); return new Reply(r.Speech, r.ToJson()); });
        Add("briefing", Risk.Read, "What happened since you last looked, in a few sentences", A.NoArgs, (c, _) => { var b = _c.Briefing.Compose(c); return new Reply(b, new JsonObject { ["text"] = b }); });
    }
}

/// <summary>What a token that is limited to one project gets to see of things that belong to the whole fleet.</summary>
internal static class Sight
{
    public static bool Sees(this Call c, Incident i) => c.Token?.Project is not { } p || c.C.Store.Services.Find(i.Subject)?.Project == p;

    public static Incident Incident(this Call c, string id) => c.C.Store.Incidents.Find(id) is { } i && c.Sees(i) ? i : throw new Refusal("No such incident.", 404);

    public static bool Sees(this Call c, Deployment d) => c.Token?.Project is not { } p || c.C.Store.Services.Find(d.ServiceId)?.Project == p;

    /// <summary>Subjects read "project/name". What cannot be told apart stays hidden.</summary>
    public static bool Sees(this Call c, Activity a) => c.Token?.Project is not { } p || a.Subject?.StartsWith(p + "/", StringComparison.Ordinal) == true;

    public static bool SeesFleet(this Call c) => c.Token?.Project is null;
}
