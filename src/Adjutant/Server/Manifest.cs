using System.Text.Json;
using System.Text.Json.Nodes;

namespace Adjutant.Server;

/// <summary>
/// A project as one JSON document. plan → apply gives agents a safe loop: see the exact changes, then commit
/// to precisely those by hash.
/// </summary>
public static class Manifest
{
    public sealed record Step(string Action, JsonObject Args, string Line);
    public sealed record PlanResult(IReadOnlyList<Step> Steps, string Hash)
    {
        public string Describe() => Steps.Count == 0 ? "Already up to date." : string.Join("\n", Steps.Select(s => s.Line)) + $"\n\nPlan hash: {Hash}";
    }

    private static readonly string[] Comparable = ["image", "repo", "branch", "path", "credential", "port", "memoryMb", "cpu", "replicas", "volumes", "publishPorts", "healthPath", "graceSeconds", "sleepAfterMinutes", "command", "dockerfile", "installCommand", "buildCommand", "startCommand", "outputDir", "autoDeploy", "previews"];

    public static PlanResult Plan(Control c, Call call, JsonObject manifest, bool prune)
    {
        var project = call.Project(manifest["project"]?.GetValue<string>() ?? throw new Refusal("The manifest needs a 'project'."));
        var steps = new List<Step>();
        var named = new HashSet<string>();
        foreach (var (name, spec) in manifest["databases"] as JsonObject ?? [])
        {
            named.Add(name);
            if (c.Store.Services.All.Any(s => s.Project == project && s.Name == name)) continue;
            var args = spec as JsonObject ?? throw new Refusal($"databases.{name} must be an object.");
            args = (JsonObject)args.DeepClone();
            args["name"] = name; args["project"] = project;
            steps.Add(new("database.create", args, $"+ {name}: new {args["engine"]} database"));
        }
        foreach (var (name, spec) in manifest["services"] as JsonObject ?? [])
        {
            named.Add(name);
            var want = spec as JsonObject ?? throw new Refusal($"services.{name} must be an object.");
            foreach (var key in want.Select(k => k.Key)) if (!Comparable.Contains(key) && key is not ("env" or "domains" or "upload" or "node")) throw new Refusal($"services.{name}.{key} is not a known field. Known: {string.Join(", ", Comparable)}, env, domains, node.");
            var domains = (want["domains"] as JsonArray)?.Select(d => d!.GetValue<string>()).ToList();
            var have = c.Store.Services.All.FirstOrDefault(s => s.Project == project && s.Name == name);
            var fields = (JsonObject)want.DeepClone();
            fields.Remove("domains");
            if (have is null)
            {
                fields["name"] = name; fields["project"] = project;
                if (domains?.Count > 0) fields["domain"] = domains[0];
                steps.Add(new("service.create", fields, $"+ {name}: new service from {want["image"] ?? want["repo"] ?? "upload"}"));
                foreach (var extra in domains?.Skip(1) ?? []) steps.Add(new("domain.add", new() { ["service"] = $"{project}/{name}", ["host"] = extra }, $"+ {name}: address {extra}"));
                continue;
            }
            var now = Describe(c, have);
            var change = new JsonObject();
            var notes = new List<string>();
            foreach (var key in Comparable) if (want.ContainsKey(key) && !Same(want[key], now[key])) { change[key] = want[key]?.DeepClone(); notes.Add($"{key} {Show(now[key])} → {Show(want[key])}"); }
            if (want["env"] is JsonObject env)
            {
                var diff = new JsonObject();
                foreach (var (k, v) in env) if (have.Env.FirstOrDefault(e => e.Key == k) is not { } cur || c.Vault.Unseal(cur.Value) != v?.ToString()) { diff[k] = v?.DeepClone(); notes.Add(cur0(have, k) ? $"env {k} changed" : $"env {k} added"); }
                if (diff.Count > 0) change["env"] = diff;
            }
            if (change.Count > 0) { change["service"] = $"{project}/{name}"; steps.Add(new("service.update", change, $"~ {name}: {string.Join("; ", notes)}")); }
            if (domains is not null)
            {
                foreach (var d in domains.Where(d => have.Domains.All(x => x.Host != d))) steps.Add(new("domain.add", new() { ["service"] = $"{project}/{name}", ["host"] = d }, $"+ {name}: address {d}"));
                foreach (var d in have.Domains.Where(x => !x.Generated && !domains.Contains(x.Host))) steps.Add(new("domain.remove", new() { ["service"] = $"{project}/{name}", ["host"] = d.Host }, $"- {name}: address {d.Host}"));
            }
        }
        if (prune) foreach (var s in c.Store.Services.All.Where(s => s.Project == project && !named.Contains(s.Name) && s.PreviewOf is null).OrderBy(s => s.Name, StringComparer.Ordinal)) steps.Add(new("service.delete", new() { ["service"] = $"{project}/{s.Name}" }, $"- {s.Name}: delete (data is kept)"));
        var hash = Secrets.Sha256(string.Join("\n", steps.Select(s => s.Action + s.Args.ToJsonString())))[..12];
        return new(steps, hash);

        static bool cur0(Service s, string k) => s.Env.Any(e => e.Key == k);
    }

    private static bool Same(JsonNode? a, JsonNode? b)
    {
        if (a is JsonValue x && b is JsonValue y && x.GetValueKind() == JsonValueKind.Number && y.GetValueKind() == JsonValueKind.Number) return Math.Abs(double.Parse(x.ToJsonString()) - double.Parse(y.ToJsonString())) < 1e-9;
        return JsonNode.DeepEquals(a, b);
    }

    private static string Show(JsonNode? n) => n is null ? "default" : Text.Clip(n.ToJsonString().Trim('"'), 60);

    private static JsonObject Describe(Control c, Service s)
    {
        JsonObject? Map(IEnumerable<(string, JsonNode?)> items) { var o = new JsonObject(); foreach (var (k, v) in items) o[k] = v; return o.Count == 0 ? null : o; }
        return new JsonObject
        {
            ["image"] = s.Source.Image, ["repo"] = s.Source.Repo, ["branch"] = s.Source.Branch, ["path"] = s.Source.Path, ["credential"] = s.Source.Credential, ["port"] = s.Port, ["memoryMb"] = s.MemoryMb, ["cpu"] = s.Cpu, ["replicas"] = s.Replicas,
            ["volumes"] = Map(s.Volumes.Select(v => (v.Name, (JsonNode?)v.MountPath))), ["publishPorts"] = Map(s.Ports.Select(p => (p.Host.ToString(), (JsonNode?)p.Container))), ["healthPath"] = s.Health.Path, ["graceSeconds"] = s.Health.GraceSeconds,
            ["sleepAfterMinutes"] = s.SleepAfterSeconds / 60.0, ["command"] = s.Command, ["dockerfile"] = s.Build.Dockerfile, ["installCommand"] = s.Build.InstallCommand, ["buildCommand"] = s.Build.BuildCommand, ["startCommand"] = s.Build.StartCommand, ["outputDir"] = s.Build.OutputDir, ["autoDeploy"] = s.AutoDeploy, ["previews"] = s.Previews.Enabled,
        };
    }

    public static JsonObject Export(Control c, string project)
    {
        var services = new JsonObject();
        var databases = new JsonObject();
        var defaults = new Service { Id = "", Project = "", Name = "", Source = new Source() };
        var plain = Describe(c, defaults);
        foreach (var s in c.Store.Services.All.Where(s => s.Project == project && s.PreviewOf is null).OrderBy(s => s.Name, StringComparer.Ordinal))
        {
            if (s.Engine is not null) { databases[s.Name] = new JsonObject { ["engine"] = s.Engine, ["memoryMb"] = s.MemoryMb }; continue; }
            if (s.Kind == ServiceKind.Compose) continue; // the compose file is already the description
            var o = new JsonObject();
            foreach (var (k, v) in Describe(c, s)) if (v is not null && !Same(v, plain[k])) o[k] = v.DeepClone();
            if (s.Env.Any(e => !e.Secret)) { var env = new JsonObject(); foreach (var e in s.Env.Where(e => !e.Secret)) env[e.Key] = e.Value; o["env"] = env; }
            var own = s.Domains.Where(d => !d.Generated).Select(d => (JsonNode?)d.Host).ToArray();
            if (own.Length > 0) o["domains"] = new JsonArray(own);
            services[s.Name] = o;
        }
        var m = new JsonObject { ["project"] = project };
        if (databases.Count > 0) m["databases"] = databases;
        if (services.Count > 0) m["services"] = services;
        return m;
    }
}
