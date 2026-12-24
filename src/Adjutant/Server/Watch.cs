using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;

namespace Adjutant.Server;

/// <summary>Opens and closes incidents from events and samples as they arrive. There is no polling loop.</summary>
public sealed class Watch
{
    private readonly Store _store;
    private readonly Metrics _metrics;
    private readonly Notifier _notifier;
    private readonly ConcurrentDictionary<string, long> _since = new(); // rule|subject → first second it held

    public event Action<Incident>? Opened;
    public event Action<Incident>? Resolved;

    public Watch(Store store, Hub hub, Metrics metrics, Deployer deployer, Notifier notifier)
    {
        (_store, _metrics, _notifier) = (store, metrics, notifier);
        metrics.Sampled += Evaluate;
        hub.OnEvent += (_, e) =>
        {
            if (e.ServiceId is null) return;
            Open(e.Kind, e.ServiceId, e.Kind == "oom" ? Severity.Critical : Severity.Warning, e.Text, e.Kind == "oom" ? "It hit its memory limit and was restarted. Raise memoryMb or look for a leak." : "Docker restarted it. The last output before the exit is attached.", e.Evidence);
        };
        hub.Connected += n => { Close("offline", n); };
        deployer.Finished += d =>
        {
            var s = store.Services.Find(d.ServiceId);
            var name = s is null ? d.ServiceId : $"{s.Project}/{s.Name}";
            if (d.Status == DeployStatus.Failed) Open("deploy", d.ServiceId, Severity.Warning, $"Release {d.Number} of {name} failed", d.Error ?? "", null);
            else if (d.Status == DeployStatus.Live) { Close("deploy", d.ServiceId); Close("crash", d.ServiceId); Close("oom", d.ServiceId); }
            if (d.Status is DeployStatus.Live or DeployStatus.Failed) notifier.Deployment(d, name);
        };
    }

    private bool Held(string rule, string subject, bool condition, int seconds)
    {
        var key = $"{rule}|{subject}";
        if (!condition) { _since.TryRemove(key, out _); return false; }
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return now - _since.GetOrAdd(key, now) >= seconds;
    }

    private void Evaluate(string subject, float[] v)
    {
        if (v.Length == Metrics.NodeFields)
        {
            if (_store.Nodes.Find(subject) is not { } n) return;
            var disk = _metrics.DiskFraction(n);
            if (disk > 0.95) Open("disk", subject, Severity.Critical, $"{n.Name} is out of disk", $"{disk:P0} of {n.Facts.DiskGb} GB is used. Reclaim space now or services will fail to write.", null);
            else if (disk > 0.85) Open("disk", subject, Severity.Warning, $"{n.Name} is running low on disk", $"{disk:P0} of {n.Facts.DiskGb} GB is used.", null);
            else if (disk < 0.8) Close("disk", subject);
            var mem = n.Facts.MemoryMb > 0 ? v[1] / n.Facts.MemoryMb : 0;
            if (Held("memory", subject, mem > 0.93, 180)) Open("memory", subject, Severity.Warning, $"{n.Name} is short on memory", $"{mem:P0} used for three minutes.", null);
            else if (mem < 0.88) Close("memory", subject);
            if (Held("cpu", subject, v[0] > 95, 600)) Open("cpu", subject, Severity.Warning, $"{n.Name} is running flat out", "The CPU has been above 95% for ten minutes.", null);
            else if (v[0] < 80) Close("cpu", subject);
        }
        else
        {
            if (_store.Services.Find(subject) is not { } s) return;
            if (Held("errors", subject, v[3] > 5 && v[2] > 0.1, 60)) Open("errors", subject, Severity.Critical, $"{s.Project}/{s.Name} is failing requests", $"{v[3]:0}% of requests ended in a server error over the last minute.", null);
            else if (v[3] < 1 && v[2] > 0.05) Close("errors", subject);
            // Crashes are points in time: an hour of quiet closes them.
            foreach (var i in _store.Incidents.All.Where(i => i.Subject == subject && i.ResolvedAt is null && i.Kind is ("crash" or "oom") && i.OpenedAt < DateTimeOffset.UtcNow.AddHours(-1)).ToList()) Close(i.Kind, subject);
        }
    }

    public Incident Open(string kind, string subject, Severity severity, string title, string detail, string? evidence)
    {
        var open = _store.Incidents.All.FirstOrDefault(i => i.Kind == kind && i.Subject == subject && i.ResolvedAt is null);
        if (open is not null)
        {
            if (open.Title == title && open.Severity == severity && (evidence is null || evidence == open.Evidence)) return open;
            var updated = _store.Incidents.Put(open with { Title = title, Detail = detail, Evidence = evidence ?? open.Evidence, Severity = severity, Acknowledged = open.Acknowledged && severity <= open.Severity });
            if (severity > open.Severity) _notifier.Incident(updated, false);
            return updated;
        }
        var i = _store.Incidents.Put(new Incident { Id = Ids.New("inc"), Kind = kind, Subject = subject, Severity = severity, Title = title, Detail = detail, Evidence = evidence, OpenedAt = DateTimeOffset.UtcNow });
        _notifier.Incident(i, false);
        Opened?.Invoke(i);
        return i;
    }

    public void Close(string kind, string subject)
    {
        foreach (var i in _store.Incidents.All.Where(i => i.Kind == kind && i.Subject == subject && i.ResolvedAt is null).ToList()) Resolve(i.Id);
    }

    public void Resolve(string id)
    {
        var i = _store.Incidents.Edit(id, x => x with { ResolvedAt = x.ResolvedAt ?? DateTimeOffset.UtcNow });
        if (i is null) return;
        if (!i.Acknowledged) _notifier.Incident(i, true);
        Resolved?.Invoke(i);
        foreach (var old in _store.Incidents.All.Where(x => x.ResolvedAt is not null).OrderByDescending(x => x.OpenedAt).Skip(200).ToList()) _store.Incidents.Remove(old.Id);
    }
}

/// <summary>Email, Discord, Slack, Telegram, ntfy or a plain JSON webhook.</summary>
public sealed class Notifier(Store store, Vault vault)
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };

    public void Incident(Incident i, bool resolved)
    {
        foreach (var c in store.Settings.Channels.Where(c => i.Severity >= c.MinSeverity)) _ = Send(c, resolved ? $"Resolved: {i.Title}" : i.Title, resolved ? "" : i.Detail, i.Severity, resolved, resolved ? null : Assist.Telegram.For(i, store.Services.Find(i.Subject) is not null));
    }

    public void Deployment(Deployment d, string name)
    {
        foreach (var c in store.Settings.Channels.Where(c => c.Deployments || c.Listen && d.By.TokenId == Assist.Telegram.Via)) _ = Send(c, d.Status == DeployStatus.Live ? $"{name} release {d.Number} is live" : $"{name} release {d.Number} failed", d.CommitMessage ?? d.Error ?? d.Reason, d.Status == DeployStatus.Live ? Severity.Info : Severity.Warning, d.Status == DeployStatus.Live);
    }

    public async Task<string?> Send(NotifyChannel c, string title, string body, Severity severity, bool good, JsonArray? buttons = null)
    {
        try
        {
            var target = vault.Unseal(c.Target);
            if (c.Type == "email")
            {
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                var room = store.Settings.PanelHost is { Length: > 0 } host ? $"https://{host}" : "";
                await Mail.Send(MailRoute.Parse(target), title, string.Join("\n\n", new[] { body.Length > 0 ? body : title, room }.Where(x => x.Length > 0)), limit.Token);
                return null;
            }
            HttpRequestMessage req;
            JsonObject payload;
            switch (c.Type)
            {
                case "discord": payload = new() { ["embeds"] = new JsonArray(new JsonObject { ["title"] = title, ["description"] = body, ["color"] = good ? 0x2fbf9b : severity == Severity.Critical ? 0xff4b3e : 0xffb84d }) }; req = new(HttpMethod.Post, target); break;
                case "slack": payload = new() { ["text"] = $"*{title}*\n{body}" }; req = new(HttpMethod.Post, target); break;
                case "telegram":
                    var p = target.Split('/', 2); // token/chat
                    payload = new() { ["chat_id"] = p[^1], ["text"] = $"{title}\n{body}" };
                    if (c.Listen && buttons is not null) payload["reply_markup"] = new JsonObject { ["inline_keyboard"] = buttons };
                    req = new(HttpMethod.Post, $"{Assist.Telegram.Api}/bot{p[0]}/sendMessage");
                    break;
                case "ntfy":
                    req = new(HttpMethod.Post, target) { Content = new StringContent(body.Length > 0 ? body : title) };
                    req.Headers.TryAddWithoutValidation("Title", title);
                    req.Headers.TryAddWithoutValidation("Priority", severity == Severity.Critical ? "5" : "3");
                    payload = [];
                    break;
                default: payload = new() { ["title"] = title, ["body"] = body, ["severity"] = Text.Enum(severity), ["resolved"] = good }; req = new(HttpMethod.Post, target); break;
            }
            req.Content ??= new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");
            using (req)
            {
                using var res = await Http.SendAsync(req);
                return res.IsSuccessStatusCode ? null : $"The {c.Type} endpoint answered {(int)res.StatusCode}.";
            }
        }
        catch (Exception e)
        {
            var why = e is OperationCanceledException ? "It did not answer in time." : e.Message;
            Log.Warn("notify", $"{c.Type}: {why}");
            return why;
        }
    }
}
