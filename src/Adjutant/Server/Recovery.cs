using System.IO.Compression;

namespace Adjutant.Server;

/// <summary>
/// Losing the control plane must not mean losing the fleet. Every night a copy of the state goes to object storage;
/// with the recovery key, `adj recover` turns any fresh server into the same control plane, and the first start brings
/// back what lived on the old machine. The key itself never leaves the server on its own: someone has to keep it.
/// </summary>
public static class Recovery
{
    private const string Marker = "recovered-from";
    private static readonly string[] StateFiles = ["state.db", "state.db-wal", "state.db-shm", "master.key", "panel.pfx", "local-token", "setup-token"];

    // ── Every night ─────────────────────────────────────────────────────────

    public static async Task Save(Control c, S3 s3, string prefix, CancellationToken ct)
    {
        var file = Path.Combine(c.DataDir, "state-copy.db");
        var sealedIdentity = Path.Combine(c.DataDir, "identity-copy");
        try
        {
            c.Store.SnapshotTo(file);
            await using (var from = File.OpenRead(file)) await using (var to = new GZipStream(File.Create(file + ".gz"), CompressionLevel.Optimal)) await from.CopyToAsync(to, ct);
            await s3.Put($"{prefix}/state/{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}.db.gz", file + ".gz", ct);
            // Other servers trust exactly this certificate, so the new control plane has to have it too.
            Files.WritePrivate(sealedIdentity, c.Vault.Seal(Convert.ToBase64String(File.ReadAllBytes(Path.Combine(c.DataDir, "panel.pfx")))));
            await s3.Put($"{prefix}/state/identity", sealedIdentity, ct);
            foreach (var (key, _) in (await Copies(s3, prefix, ct)).Skip(14)) await s3.Delete(key, ct);

            // What people uploaded exists nowhere else; what came from git can be fetched again.
            var sources = c.Store.Services.All.Select(s => s.ActiveDeployment is { } d ? c.Store.Deployments.Find(d)?.UploadBlob : null).OfType<string>().Where(b => File.Exists(c.Blobs.PathOf(b))).ToHashSet();
            var there = (await s3.List($"{prefix}/uploads/", ct)).Select(x => x.Key[(prefix.Length + 9)..]).ToHashSet();
            foreach (var b in sources.Except(there)) await s3.Put($"{prefix}/uploads/{b}", c.Blobs.PathOf(b), ct);
            foreach (var b in there.Except(sources)) await s3.Delete($"{prefix}/uploads/{b}", ct);
        }
        finally { foreach (var f in new[] { file, file + ".gz", sealedIdentity }) File.Delete(f); }
    }

    private static async Task<List<(string Key, long Size)>> Copies(S3 s3, string prefix, CancellationToken ct) =>
        [.. (await s3.List($"{prefix}/state/", ct)).Where(x => x.Key.EndsWith(".db.gz", StringComparison.Ordinal)).OrderByDescending(x => x.Key, StringComparer.Ordinal)];

    // ── adj recover ─────────────────────────────────────────────────────────

    public static async Task Fetch(string dataDir, string recoveryKey, S3Settings target, string secretKey, bool replace, CancellationToken ct = default)
    {
        byte[] key;
        try { key = Convert.FromBase64String(recoveryKey.Trim()); } catch (FormatException) { key = []; }
        if (key.Length != 32) throw new Refusal("That is not a recovery key. `sudo adj recovery-key` printed it on the old server.");
        var statePath = Path.Combine(dataDir, "state.db");
        if (File.Exists(statePath) && !replace)
        {
            using var old = new Store(statePath);
            if (old.Services.Count > 0) throw new Refusal($"This control plane already manages {Text.Plural(old.Services.Count, "service")}. Add --replace to put the backup in its place.");
        }

        var s3 = new S3(target, secretKey);
        var newest = (await Copies(s3, target.Prefix, ct)).FirstOrDefault().Key ?? throw new Refusal($"There is no copy of a control plane under {target.Prefix}/state/ in {target.Bucket}.", 404);
        var work = Path.Combine(dataDir, "recovering");
        if (Directory.Exists(work)) Directory.Delete(work, true);
        Directory.CreateDirectory(work, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        string InWork(string f) => Path.Combine(work, f);
        await s3.Get(newest, InWork("state.gz"), ct);
        await using (var from = new GZipStream(File.OpenRead(InWork("state.gz")), CompressionMode.Decompress)) await using (var to = File.Create(InWork("state.db"))) await from.CopyToAsync(to, ct);
        await s3.Get($"{target.Prefix}/state/identity", InWork("identity"), ct);
        byte[] identity;
        try { identity = Convert.FromBase64String(new Vault(key).Unseal(File.ReadAllText(InWork("identity")))); }
        catch (System.Security.Cryptography.CryptographicException) { throw new Refusal("This recovery key belongs to a different control plane."); }

        List<string> uploads;
        string oldIp;
        using (var store = new Store(InWork("state.db")))
        {
            oldIp = store.Nodes.Find(Planner.LocalNode)?.Ip ?? "";
            uploads = [.. store.Services.All.Select(s => s.ActiveDeployment is { } d ? store.Deployments.Find(d)?.UploadBlob : null).OfType<string>().Distinct()];
        }
        var blobs = new BlobStore(Path.Combine(dataDir, "blobs"));
        var kept = (await s3.List($"{target.Prefix}/uploads/", ct)).Select(x => x.Key).ToHashSet();
        foreach (var b in uploads.Where(b => kept.Contains($"{target.Prefix}/uploads/{b}"))) await s3.Get($"{target.Prefix}/uploads/{b}", blobs.PathOf(b), ct);

        // Nothing was touched until here. What was there is moved aside, not deleted.
        var aside = Path.Combine(dataDir, $"before-recovery-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}");
        foreach (var f in StateFiles.Where(f => File.Exists(Path.Combine(dataDir, f)))) { Directory.CreateDirectory(aside, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); File.Move(Path.Combine(dataDir, f), Path.Combine(aside, f)); }
        File.Move(InWork("state.db"), statePath);
        Files.WritePrivate(Path.Combine(dataDir, "master.key"), Convert.ToBase64String(key));
        Files.WritePrivate(Path.Combine(dataDir, "panel.pfx"), identity);
        Files.WritePrivate(Path.Combine(dataDir, Marker), oldIp);
        Directory.Delete(work, true);
    }

    // ── The first start on the new server ───────────────────────────────────

    /// <summary>Must run before anything is planned: gives services addresses that lead here instead of to the lost server.</summary>
    public static bool Begin(Control c, string newIp)
    {
        var marker = Path.Combine(c.DataDir, Marker);
        if (!File.Exists(marker)) return false;
        var oldIp = File.ReadAllText(marker).Trim();
        string Suffix(string ip) => $".{ip.Replace('.', '-')}.sslip.io";
        if (oldIp.Length > 0 && newIp.Length > 0 && oldIp != newIp)
            foreach (var s in c.Store.Services.All.Where(s => s.Domains.Any(d => d.Host.EndsWith(Suffix(oldIp), StringComparison.Ordinal))).ToList())
                c.Store.Services.Edit(s.Id, x => x with { Domains = [.. x.Domains.Select(d => d.Host.EndsWith(Suffix(oldIp), StringComparison.Ordinal) ? d with { Host = d.Host[..^Suffix(oldIp).Length] + Suffix(newIp) } : d)] });
        return true;
    }

    /// <summary>Images and data of the lost server are gone: build the ones again, restore the others.</summary>
    public static async Task Finish(Control c, CancellationToken ct)
    {
        foreach (var s in c.Store.Services.All.Where(s => s.OldCopy?.Node == Planner.LocalNode).ToList()) c.Store.Services.Edit(s.Id, x => x with { OldCopy = null }); // same name, new machine
        var here = c.Store.Services.All.Where(s => s.Placement.Contains(Planner.LocalNode) && !s.Stopped && s.PreviewOf is null).ToList();
        c.Say(Actor.System, "recovered", null, $"This control plane was rebuilt from its backup. Bringing back {Text.Plural(here.Count, "service")} of the lost server.");
        foreach (var s in here.Where(s => s.Source.Type is SourceType.Git or SourceType.Upload)) c.Deployer.Start(s, Actor.System, "Its image was lost with the old server", upload: c.Store.Deployments.Find(s.ActiveDeployment ?? "")?.UploadBlob);

        var lost = new List<string>();
        foreach (var s in here.Where(s => s.KeepsData).OrderBy(s => s.Engine is null))
        {
            var from = c.Store.Backups.All.Where(b => b.ServiceId == s.Id && b.Ok && b.Location?.StartsWith("s3:", StringComparison.Ordinal) == true).MaxBy(b => b.At);
            if (from is null) { lost.Add($"{s.Project}/{s.Name}"); continue; }
            try
            {
                for (var i = 0; i < 300 && !c.Hub.StatusOf(s.Id).Any(x => x.Status.State == RunState.Running); i++) await Task.Delay(2000, ct);
                c.Say(Actor.System, "restored", $"{s.Project}/{s.Name}", (await c.Restore(s, from.Id, true, ct)).Text);
            }
            catch (Refusal e) { c.Watch.Open("restore", s.Id, Severity.Critical, $"{s.Project}/{s.Name} is back, but without its data", $"Restoring backup {from.Id} failed: {e.Message}", null); }
        }
        if (lost.Count > 0) c.Watch.Open("restore", "fleet", Severity.Warning, $"{Text.Plural(lost.Count, "service")} had no backup elsewhere", $"{string.Join(", ", lost)} started with empty storage, because the only copy was on the lost server.", null);
        File.Delete(Path.Combine(c.DataDir, Marker));
    }
}
