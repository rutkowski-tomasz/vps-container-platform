using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Adjutant.Server;

namespace Adjutant;

/// <summary>Git pushes and pull requests from GitHub, GitLab, Gitea/Forgejo and Bitbucket. The signature covers the raw body.</summary>
public sealed class Hooks(Control c)
{
    public const string Mismatch = "The signature does not match.";
    public bool Expects(string serviceId) => c.Store.Services.Find(serviceId) is { WebhookSecret.Length: > 0 };

    public (int Status, string Text) Receive(string serviceId, IHeaderDictionary headers, byte[] body)
    {
        // Unknown ids and bad signatures look the same from outside.
        if (c.Store.Services.Find(serviceId) is not { } s || !Genuine(s.WebhookSecret, headers, body)) return (401, Mismatch);
        var kind = (headers["X-GitHub-Event"].FirstOrDefault() ?? headers["X-Gitea-Event"].FirstOrDefault() ?? headers["X-Gitlab-Event"].FirstOrDefault() ?? headers["X-Event-Key"].FirstOrDefault() ?? "push").ToLowerInvariant();
        if (kind == "ping") return (200, "Connected.");
        using var doc = JsonDocument.Parse(body);
        var j = doc.RootElement;
        if (kind.Contains("pull_request", StringComparison.Ordinal) || kind.Contains("merge request", StringComparison.Ordinal) || kind.StartsWith("pullrequest:", StringComparison.Ordinal)) return PullRequest(s, j, kind);
        return kind.Contains("push", StringComparison.Ordinal) || kind.Contains("tag", StringComparison.Ordinal) ? Push(s, j) : (200, $"Nothing to do for {kind}.");
    }

    private static bool Genuine(string secret, IHeaderDictionary h, byte[] body)
    {
        if (secret.Length == 0) return false;
        if (h["X-Gitlab-Token"].FirstOrDefault() is { } token) return Secrets.Same(token, secret);
        var given = (h["X-Hub-Signature-256"].FirstOrDefault() ?? h["X-Hub-Signature"].FirstOrDefault() ?? h["X-Gitea-Signature"].FirstOrDefault())?.Replace("sha256=", "");
        return given is not null && Secrets.Same(given.ToLowerInvariant(), Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), body)));
    }

    private static string? Str(JsonElement e, params string[] path)
    {
        foreach (var p in path) if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(p, out e)) return null;
        return e.ValueKind == JsonValueKind.String ? e.GetString() : e.ValueKind == JsonValueKind.Number ? e.GetRawText() : null;
    }

    private (int, string) Push(Service s, JsonElement j)
    {
        if (!s.AutoDeploy) return (200, "Automatic releases are off for this service.");
        if (s.Source.Type != SourceType.Git) return (200, "This service is not built from git.");
        string? gitRef = Str(j, "ref"), commit = Str(j, "after"), message = Str(j, "head_commit", "message"), author = Str(j, "pusher", "name") ?? Str(j, "user_name") ?? Str(j, "sender", "login");
        if (gitRef is null && j.TryGetProperty("push", out var bb) && bb.TryGetProperty("changes", out var ch) && ch.GetArrayLength() > 0 && ch[0].TryGetProperty("new", out var n) && n.ValueKind == JsonValueKind.Object)
            (gitRef, commit, message, author) = ("refs/heads/" + Str(n, "name"), Str(n, "target", "hash"), Str(n, "target", "message"), Str(j, "actor", "display_name"));
        if (gitRef is null || !gitRef.StartsWith("refs/heads/", StringComparison.Ordinal)) return (200, "Not a branch push.");
        if (commit is null || commit.All(x => x == '0')) return (200, "The branch was deleted.");
        var branch = gitRef[11..];
        var wanted = s.Source.Branch ?? Str(j, "repository", "default_branch") ?? Str(j, "project", "default_branch") ?? "main";
        if (branch != wanted) return (200, $"This service follows {wanted}, not {branch}.");
        message = (message ?? LastMessage(j))?.Split('\n')[0];
        if (message is not null && (message.Contains("[skip ci]", StringComparison.OrdinalIgnoreCase) || message.Contains("[skip deploy]", StringComparison.OrdinalIgnoreCase))) return (200, "Skipped, as the commit message asks.");
        if (s.Source.Path is { Length: > 0 } sub && Files(j) is { Count: > 0 } files && !files.Any(f => f.StartsWith(sub.Trim('/') + "/", StringComparison.Ordinal))) return (200, $"Nothing under {sub} changed.");
        var d = c.Deployer.Start(s, new Actor(ActorKind.Webhook, author ?? "git"), "Push to " + branch, commit: commit, message: Text.Clip(message, 200));
        return (202, $"Release {d.Number} started.");
    }

    private static string? LastMessage(JsonElement j) => j.TryGetProperty("commits", out var cs) && cs.ValueKind == JsonValueKind.Array && cs.GetArrayLength() > 0 ? Str(cs[cs.GetArrayLength() - 1], "message") : null;

    private static List<string>? Files(JsonElement j)
    {
        if (!j.TryGetProperty("commits", out var cs) || cs.ValueKind != JsonValueKind.Array) return null;
        var list = new List<string>();
        foreach (var x in cs.EnumerateArray())
            foreach (var key in new[] { "added", "modified", "removed" })
                if (x.TryGetProperty(key, out var fs) && fs.ValueKind == JsonValueKind.Array) list.AddRange(fs.EnumerateArray().Select(f => f.GetString()!));
        // GitHub lists at most 2048 commits and trims file lists; when unsure, deploy.
        return cs.GetArrayLength() >= 20 ? null : list;
    }

    private (int, string) PullRequest(Service s, JsonElement j, string kind)
    {
        if (!s.Previews.Enabled) return (200, "Previews are off for this service.");
        var gitlab = j.TryGetProperty("object_attributes", out var mr);
        var number = gitlab ? Str(mr, "iid") : Str(j, "number") ?? Str(j, "pullrequest", "id");
        if (!int.TryParse(number, out var pr)) return (200, "No pull request number.");
        var action = (gitlab ? Str(mr, "action") : Str(j, "action")) ?? kind.Split(':')[^1];
        string? branch = gitlab ? Str(mr, "source_branch") : Str(j, "pull_request", "head", "ref") ?? Str(j, "pullrequest", "source", "branch", "name");
        string? sha = gitlab ? Str(mr, "last_commit", "id") : Str(j, "pull_request", "head", "sha") ?? Str(j, "pullrequest", "source", "commit", "hash");
        var title = gitlab ? Str(mr, "title") : Str(j, "pull_request", "title") ?? Str(j, "pullrequest", "title");
        var name = Ids.Slug($"{s.Name}-pr-{pr}", 60);
        var existing = c.Store.Services.All.FirstOrDefault(x => x.PreviewOf == s.Id && x.PreviewNumber == pr);
        if (action is "closed" or "close" or "merge" or "merged" or "fulfilled" or "rejected")
        {
            if (existing is null) return (200, "No preview to remove.");
            _ = c.DeleteService(existing, true, CancellationToken.None);
            c.Say(Actor.System, "preview removed", $"{s.Project}/{s.Name}", $"Pull request {pr} was closed, so its preview is gone.");
            return (202, "Preview removed.");
        }
        if (branch is null) return (200, "No branch.");
        // Code from a stranger's fork would run with this service's environment, so previews are for the repository's own branches.
        string? from = gitlab ? Str(mr, "source", "path_with_namespace") : Str(j, "pull_request", "head", "repo", "full_name") ?? Str(j, "pullrequest", "source", "repository", "full_name");
        string? to = gitlab ? Str(mr, "target", "path_with_namespace") : Str(j, "pull_request", "base", "repo", "full_name") ?? Str(j, "pullrequest", "destination", "repository", "full_name");
        if (from is null || from != to) return (200, "Previews are not built for forks.");
        var service = existing;
        if (service is null)
        {
            var taken = c.Store.Services.All.Select(x => x.LinkPort).ToHashSet();
            var port = 20000; while (taken.Contains(port)) port++;
            service = c.Store.Services.Put(s with
            {
                Id = Ids.New("svc"), Name = name, PreviewOf = s.Id, PreviewNumber = pr, Source = s.Source with { Branch = branch }, Replicas = 1, Placement = [], Leaving = [], Moving = null, OldCopy = null, Stopped = false, ActiveDeployment = null, Jobs = [], Backup = null, Ports = [],
                Domains = [new Domain { Host = $"{name}{(s.Project == "main" ? "" : "-" + s.Project)}.{c.Planner.BaseDomain()}", Generated = true }], SleepAfterSeconds = 300, Previews = new PreviewPolicy(), LinkPort = port, WebhookSecret = "", CreatedAt = DateTimeOffset.UtcNow,
            });
        }
        if (s.Previews.TtlHours > 0) c.Store.Services.Edit(service.Id, x => x with { ExpiresAt = DateTimeOffset.UtcNow.AddHours(s.Previews.TtlHours) });
        c.DomainsChanged();
        var d = c.Deployer.Start(c.Store.Services.Find(service.Id)!, new Actor(ActorKind.Webhook, "pull request " + pr), $"Pull request {pr}", branch, sha, Text.Clip(title, 200));
        return (202, $"Preview release {d.Number} started.");
    }
}
