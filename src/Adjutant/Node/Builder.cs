using System.Collections.Concurrent;

namespace Adjutant.Node;

/// <summary>Builds one release at a time per node, below normal priority, so a build never starves live traffic.</summary>
public sealed class Builder(Docker docker, string dataDir, Func<string, string, CancellationToken, Task> fetchBlob, Func<string, string, CancellationToken, Task> putBlob)
{
    private readonly SemaphoreSlim _one = new(1, 1);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _active = new();

    public void Cancel(string deploymentId) { if (_active.TryGetValue(deploymentId, out var c)) c.Cancel(); }

    /// <summary>
    /// A tag such as "latest" moves. Each release notes the exact image it stood for, so that deploying again brings the
    /// new one, rolling back brings the old one, and every server runs the same.
    /// </summary>
    private async Task<BuildDone> Fetch(BuildRequest r, Action<string> log, CancellationToken ct)
    {
        var image = r.Image!;
        try
        {
            log($"Fetching {image}");
            var last = "";
            await docker.Pull(image, r.Registries.FirstOrDefault(l => l.Host == Docker.RegistryOf(image)), line => { if (line.StartsWith("Status:", StringComparison.Ordinal)) last = line[8..]; }, ct);
            if (last.Length > 0) log(last);
        }
        catch (Exception e) when (e is DockerException or HttpRequestException)
        {
            // A registry that is down is no reason to refuse what is already here.
            if (!await docker.HasImage(image, ct)) return new BuildDone(r.DeploymentId, false, null, null, null, null, e.Message, null, null, null);
            log($"The registry could not be asked for a newer version ({e.Message}). Using the copy on this server.");
        }
        var pinned = await docker.PinnedName(image, ct);
        if (pinned is not null) Remember(pinned);
        return new BuildDone(r.DeploymentId, true, pinned ?? image, null, null, null, null, null, null, null);
    }

    private string PulledFile => Path.Combine(dataDir, "pulled-images");
    private readonly Lock _pulled = new();
    /// <summary>Only images Adjutant itself fetched are ever removed again.</summary>
    private void Remember(string pinned) { lock (_pulled) { var known = File.Exists(PulledFile) ? File.ReadAllLines(PulledFile) : []; File.WriteAllLines(PulledFile, known.Where(k => k != pinned).Append(pinned)); } }

    public async Task<BuildDone> Build(BuildRequest r, Action<string> log, CancellationToken outer)
    {
        if (r.Image is not null) return await Fetch(r, log, outer);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(outer);
        _active[r.DeploymentId] = cts;
        cts.CancelAfter(TimeSpan.FromMinutes(45));
        var work = Path.Combine(dataDir, "build", r.DeploymentId);
        string? commit = null, message = null;
        try
        {
            if (_one.CurrentCount == 0) log("Waiting for another build on this node to finish");
            await _one.WaitAsync(cts.Token);
            try
            {
                Files.DeleteTree(work);
                Directory.CreateDirectory(work);
                var src = Path.Combine(work, "src");
                if (r.UploadBlob is { } blob)
                {
                    log("Unpacking the upload");
                    var tar = Path.Combine(work, "upload.tar.gz");
                    await fetchBlob(blob, tar, cts.Token);
                    Directory.CreateDirectory(src);
                    await Archive.Unpack(tar, src, cts.Token);
                    File.Delete(tar);
                }
                else (commit, message) = await Clone(r, src, log, cts.Token);

                var root = r.Path is { Length: > 0 } sub ? Files.Within(src, sub) : src;
                // Docker only copies links, but we would read through them.
                foreach (var x in Directory.Exists(root) ? new DirectoryInfo(root).GetFileSystemInfos() : []) if (x.LinkTarget is not null) Files.Within(src, Path.GetRelativePath(src, x.FullName));
                if (!Directory.Exists(root)) throw new Refusal($"There is no folder '{r.Path}' in the source.");
                var plan = Detect.Inspect(root, r.Build);
                log($"Detected {plan.Name}");

                if (plan is { Dockerfile: null, OutputDir: { } plain } && r.Build.Dockerfile is null && plan.Name == "Static files")
                {
                    // Nothing to build, so no need to bother Docker.
                    var files = Files.Within(root, plain);
                    foreach (var hidden in Directory.EnumerateFileSystemEntries(files, ".*").Where(f => Path.GetFileName(f) != ".well-known").ToList())
                        if (Directory.Exists(hidden)) Files.DeleteTree(hidden); else File.Delete(hidden);
                    return await Bundle(files);
                }

                var dockerfile = Path.Combine(work, "Dockerfile");
                if (plan.Dockerfile is not null) File.WriteAllText(dockerfile, plan.Dockerfile);
                else dockerfile = Files.Within(root, r.Build.Dockerfile ?? "Dockerfile");
                if (!File.Exists(Path.Combine(root, ".dockerignore"))) File.WriteAllText(Path.Combine(root, ".dockerignore"), "node_modules\n.git\n.next\ndist\nbin\nobj\ntarget\n.env\n.env.*\n");

                var isStatic = plan.OutputDir is not null;
                var tag = $"adj/{r.Project}-{r.ServiceName}:{r.DeploymentId}";
                var args = new List<string> { "buildx", "build", "--progress=plain", "-f", dockerfile, "--label", $"adj.image={r.ServiceId}" };
                foreach (var e in r.Env) { args.Add("--build-arg"); args.Add(e.Split('=', 2)[0]); } // values travel by environment, not argv
                var dist = Path.Combine(work, "dist");
                if (isStatic) args.AddRange(["--output", $"type=local,dest={dist}"]); else args.AddRange(["-t", tag]);
                if (Directory.Exists("/sys/fs/cgroup/adj.slice")) args.AddRange(["--cgroup-parent", "adj-build.slice"]);
                args.Add(root);

                var env = new Dictionary<string, string> { ["DOCKER_BUILDKIT"] = "1", ["BUILDKIT_PROGRESS"] = "plain" };
                foreach (var e in r.Env) if (e.Split('=', 2) is [var k, var v] && !Reserved(k)) env[k] = v;
                await Login(r.Registries, work, env, cts.Token);
                var res = await Hiccup.Run(() => Proc.Run("docker", args, TimeSpan.FromMinutes(40), work, env, log, cts.Token), log, cts.Token);
                if (!res.Ok) throw new Refusal(Diagnose(res.Err + res.Out));

                if (isStatic)
                {
                    var from = plan.OutputDir == "/" ? dist : Files.Within(dist, plan.OutputDir!);
                    if (!Directory.Exists(from) || !Directory.EnumerateFileSystemEntries(from).Any()) throw new Refusal("The build finished but produced no files. Check build.outputDir.");
                    return await Bundle(from);
                }

                async Task<BuildDone> Bundle(string from)
                {
                    var bundle = Path.Combine(work, "site.tar.gz");
                    if (Files.CutLinks(from) is > 0 and var cut) log($"Left out {Text.Plural(cut, "link")} to files outside the site");
                    await Archive.Pack(from, bundle, cts.Token);
                    log($"Site bundle is {Text.Bytes(new FileInfo(bundle).Length)}. The edge serves it without a container");
                    var id = $"site-{r.DeploymentId}";
                    await putBlob(id, bundle, cts.Token);
                    return new BuildDone(r.DeploymentId, true, null, id, commit, message, null, plan.Name, null, null);
                }
                string? export = null;
                if (r.Export)
                {
                    log("Copying the image to the control plane, so other nodes can run it");
                    export = $"image-{r.DeploymentId}";
                    if (await ExportImage(tag, export, cts.Token) is { } failed) throw new Refusal(failed);
                }
                return new BuildDone(r.DeploymentId, true, tag, null, commit, message, null, plan.Name, plan.Port, export);
            }
            finally { _one.Release(); }
        }
        catch (OperationCanceledException) { return new BuildDone(r.DeploymentId, false, null, null, commit, message, outer.IsCancellationRequested ? "The node is shutting down." : "Cancelled.", null, null, null); }
        catch (Exception e)
        {
            if (e is not Refusal) Log.Error("build", r.DeploymentId, e);
            return new BuildDone(r.DeploymentId, false, null, null, commit, message, e.Message, null, null, null);
        }
        finally { _active.TryRemove(r.DeploymentId, out _); Files.DeleteTree(work); }
    }

    /// <summary>Stores a compressed copy of a local image. Returns what went wrong, or null.</summary>
    public async Task<string?> ExportImage(string image, string blob, CancellationToken ct)
    {
        var file = Path.Combine(dataDir, "tmp", blob);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        try
        {
            await using (var f = File.Create(file))
            await using (var gz = new System.IO.Compression.GZipStream(f, System.IO.Compression.CompressionLevel.Fastest)) await docker.Save(image, gz, ct);
            await putBlob(blob, file, ct);
            return null;
        }
        catch (DockerException e) { return e.Message; }
        finally { File.Delete(file); }
    }

    /// <summary>App variables must not be able to redirect the build tooling itself.</summary>
    private static bool Reserved(string k) => k is "PATH" or "HOME" or "LD_PRELOAD" or "LD_LIBRARY_PATH" || k.StartsWith("DOCKER_", StringComparison.Ordinal) || k.StartsWith("BUILDKIT_", StringComparison.Ordinal) || k.StartsWith("BUILDX_", StringComparison.Ordinal);

    private static async Task<(string Commit, string Message)> Clone(BuildRequest r, string into, Action<string> log, CancellationToken ct)
    {
        if (r.Repo is null) throw new Refusal("This service has no repository or upload to build from.");
        if (!Uri.TryCreate(r.Repo, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http")) throw new Refusal("Use an https:// repository address.");
        log($"Cloning {uri.Host}{uri.AbsolutePath}{(r.Ref is null ? "" : $" at {r.Ref}")}");
        var env = new Dictionary<string, string> { ["GIT_TERMINAL_PROMPT"] = "0" };
        if (r.RepoToken is { Length: > 0 } token)
        {
            // Through the environment: a token in the URL or argv would show up in process lists and .git/config.
            env["GIT_CONFIG_COUNT"] = "1";
            env["GIT_CONFIG_KEY_0"] = $"http.{uri.GetLeftPart(UriPartial.Authority)}/.extraHeader";
            env["GIT_CONFIG_VALUE_0"] = "Authorization: Basic " + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("x-access-token:" + token));
        }
        var args = new List<string> { "clone", "--quiet", "--depth", "1", "--recurse-submodules", "--shallow-submodules" };
        var branch = r.Ref;
        if (branch is not null && !branch.StartsWith("refs/", StringComparison.Ordinal)) args.AddRange(["--branch", branch]);
        args.AddRange(["--", r.Repo, into]);
        var res = await Hiccup.Run(() => Proc.Run("git", args, TimeSpan.FromMinutes(10), env: env, ct: ct), log, ct);
        if (!res.Ok) throw new Refusal($"Clone failed: {Text.Clip(res.Err.Trim(), 400)}{(r.RepoToken is null ? " If the repository is private, set source.credential." : "")}");
        var fetch = r.Commit ?? (branch?.StartsWith("refs/", StringComparison.Ordinal) == true ? branch : null);
        if (fetch is not null)
        {
            var f = await Hiccup.Run(() => Proc.Run("git", ["fetch", "--quiet", "--depth", "1", "--", "origin", fetch], TimeSpan.FromMinutes(5), into, env, ct: ct), log, ct);
            if (f.Ok) f = await Proc.Run("git", ["checkout", "--quiet", "FETCH_HEAD"], TimeSpan.FromMinutes(1), into, env, ct: ct);
            if (!f.Ok) throw new Refusal($"Could not check out {fetch}: {Text.Clip(f.Err.Trim(), 300)}");
        }
        var info = await Proc.Run("git", ["log", "-1", "--format=%H%n%s"], cwd: into, ct: ct);
        var parts = info.Out.Split('\n', 2);
        log($"At {parts[0][..Math.Min(9, parts[0].Length)]} {parts.ElementAtOrDefault(1)?.Trim()}");
        return (parts[0], parts.ElementAtOrDefault(1)?.Trim() ?? "");
    }

    private static async Task Login(IReadOnlyList<RegistryLogin> logins, string work, Dictionary<string, string> env, CancellationToken ct)
    {
        if (logins.Count == 0) return;
        var auths = new System.Text.Json.Nodes.JsonObject();
        foreach (var l in logins) auths[l.Host == "docker.io" ? "https://index.docker.io/v1/" : l.Host] = new System.Text.Json.Nodes.JsonObject { ["auth"] = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"{l.Username}:{l.Password}")) };
        var dir = Path.Combine(work, "docker-config");
        Files.WritePrivate(Path.Combine(dir, "config.json"), new System.Text.Json.Nodes.JsonObject { ["auths"] = auths }.ToJsonString());
        env["DOCKER_CONFIG"] = dir;
        // Plugins are looked up under DOCKER_CONFIG first; buildx stays found through the system path.
        await Task.CompletedTask;
    }

    /// <summary>Pulls the line a person needs out of a long build log.</summary>
    private static string Diagnose(string log)
    {
        var lines = log.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var error = lines.LastOrDefault(l => l.StartsWith("ERROR:", StringComparison.Ordinal)) ?? lines.LastOrDefault() ?? "unknown error";
        var hint = lines.Reverse().Take(200).FirstOrDefault(l => !l.StartsWith("ERROR: failed", StringComparison.Ordinal) && (l.Contains("rror TS") || l.Contains("npm error") || l.Contains(" error ") || l.Contains("Error:") || l.Contains("error CS") || l.Contains("cannot find", StringComparison.OrdinalIgnoreCase)));
        return Text.Clip(hint is null ? error : $"{hint.Trim()}\n{error}", 900);
    }

    /// <summary>Keeps three releases per service for instant rollback and caps the build cache.</summary>
    public async Task Prune(IReadOnlyCollection<string> inUse, bool hard, CancellationToken ct)
    {
        var list = await Proc.Run("docker", ["images", "--filter", "label=adj.image", "--format", "{{.Repository}}:{{.Tag}}\t{{.CreatedAt}}"], ct: ct);
        foreach (var repo in list.Out.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split('\t')).Where(p => p.Length == 2).GroupBy(p => Docker.SplitImage(p[0]).Name))
            foreach (var stale in repo.OrderByDescending(p => p[1], StringComparer.Ordinal).Skip(hard ? 1 : 3).Where(p => !inUse.Contains(p[0]))) await docker.RemoveImage(stale[0], ct);
        string[] pulled;
        lock (_pulled) pulled = File.Exists(PulledFile) ? File.ReadAllLines(PulledFile) : [];
        var old = pulled.Reverse().GroupBy(p => Docker.SplitImage(p).Name).SelectMany(g => g.Skip(hard ? 1 : 3)).Where(p => !inUse.Contains(p)).ToHashSet();
        foreach (var p in old) await docker.RemoveImage(p, ct);
        if (old.Count > 0) lock (_pulled) File.WriteAllLines(PulledFile, File.ReadAllLines(PulledFile).Where(p => !old.Contains(p)));
        await Proc.Run("docker", ["image", "prune", "-f"], ct: ct);
        await Proc.Run("docker", ["builder", "prune", "-f", "--max-used-space", hard ? "500MB" : "4GB"], TimeSpan.FromMinutes(5), ct: ct);
    }
}
