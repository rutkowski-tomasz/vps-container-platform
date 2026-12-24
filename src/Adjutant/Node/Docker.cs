using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Adjutant.Node;

// Only the fields we use, in Docker's own PascalCase.
public sealed record DkContainer
{
    public string Id { get; set; } = "";
    public string[] Names { get; set; } = [];
    public string Image { get; set; } = "";
    public string State { get; set; } = "";
    public string Status { get; set; } = "";
    public long Created { get; init; }
    public Dictionary<string, string> Labels { get; set; } = [];
    public DkNetSettings? NetworkSettings { get; init; }
    public DkPort[] Ports { get; set; } = [];
    public DkMount[] Mounts { get; init; } = [];
    public string? Address => NetworkSettings?.Networks?.Values.Select(n => n.IPAddress).FirstOrDefault(ip => !string.IsNullOrEmpty(ip));
}
public sealed record DkMount { public string? Type { get; init; } public string? Name { get; init; } public string Source { get; init; } = ""; public string Destination { get; init; } = ""; public bool RW { get; init; } }
public sealed record DkPort { public int PrivatePort { get; init; } public string? Type { get; init; } }
public sealed record DkNetSettings { public Dictionary<string, DkEndpoint>? Networks { get; init; } }
public sealed record DkEndpoint { public string? IPAddress { get; init; } public string? Gateway { get; init; } public string[]? Aliases { get; init; } }
public sealed record DkInspect
{
    public string Id { get; set; } = "";
    public DkState State { get; set; } = new();
    public int RestartCount { get; init; }
    public DkNetSettings? NetworkSettings { get; init; }
    public DkInspectConfig? Config { get; init; }
    public DkInspectHost? HostConfig { get; init; }
}
public sealed record DkInspectHost { public DkRestart? RestartPolicy { get; init; } }
public sealed record DkInspectConfig { public Dictionary<string, JsonElement>? ExposedPorts { get; init; } public Dictionary<string, string>? Labels { get; init; } public string? User { get; init; } public string[]? Env { get; init; } }
public sealed record DkState
{
    public string Status { get; set; } = "";
    public bool Running { get; init; }
    public bool OOMKilled { get; init; }
    public int ExitCode { get; init; }
    public int Pid { get; init; }
    public string? Error { get; init; }
    public DateTimeOffset? StartedAt { get; init; }
    public DkHealth? Health { get; init; }
}
public sealed record DkHealth { public string Status { get; set; } = ""; }
public sealed record DkCreated { public string Id { get; set; } = ""; }
public sealed record DkMessage { [JsonPropertyName("message")] public string Message { get; set; } = ""; }
public sealed record DkExecInspect { public int? ExitCode { get; init; } public bool Running { get; init; } }
public sealed record DkInfo { public string Name { get; set; } = ""; public string ServerVersion { get; init; } = ""; public string OperatingSystem { get; init; } = ""; public string Architecture { get; init; } = ""; public string KernelVersion { get; init; } = ""; public int NCPU { get; init; } public long MemTotal { get; init; } public string CgroupVersion { get; init; } = ""; public string CgroupDriver { get; init; } = ""; public string DockerRootDir { get; init; } = ""; }
public sealed record DkVolume { public string Name { get; init; } = ""; public Dictionary<string, string>? Labels { get; init; } }
public sealed record DkVolumes { public DkVolume[]? Volumes { get; init; } }
public sealed record DkNetwork { public string Name { get; set; } = ""; public string Id { get; init; } = ""; public DkIpam? IPAM { get; init; } public Dictionary<string, string>? Labels { get; init; } }
public sealed record DkIpam { public DkIpamConfig[]? Config { get; init; } }
public sealed record DkIpamConfig { public string? Subnet { get; init; } public string? Gateway { get; init; } }
public sealed record DkEvent { public string? Type { get; init; } public string? Action { get; init; } public DkActor? Actor { get; init; } [JsonPropertyName("time")] public long Time { get; init; } }
public sealed record DkActor { public string? ID { get; init; } public Dictionary<string, string>? Attributes { get; init; } }
public sealed record DkProgress { [JsonPropertyName("status")] public string? Status { get; init; } [JsonPropertyName("error")] public string? Error { get; init; } [JsonPropertyName("stream")] public string? Stream { get; init; } [JsonPropertyName("id")] public string? Id { get; init; } }

public sealed record DkCreate
{
    public required string Image { get; init; }
    public string? Hostname { get; init; }
    public string[]? Cmd { get; init; }
    public string[]? Entrypoint { get; init; }
    public IReadOnlyList<string>? Env { get; init; }
    public Dictionary<string, string>? Labels { get; init; }
    public Dictionary<string, JsonElement>? ExposedPorts { get; init; }
    public DkHostConfig? HostConfig { get; init; }
    public DkNetworkingConfig? NetworkingConfig { get; init; }
    public int? StopTimeout { get; init; }
}
public sealed record DkNetworkingConfig { public required Dictionary<string, DkEndpointConfig> EndpointsConfig { get; init; } }
public sealed record DkEndpointConfig { public string[]? Aliases { get; init; } }
public sealed record DkHostConfig
{
    public string[]? Binds { get; init; }
    public string? NetworkMode { get; init; }
    public Dictionary<string, DkBinding[]>? PortBindings { get; init; }
    public DkRestart? RestartPolicy { get; init; }
    public long Memory { get; init; }
    public long MemorySwap { get; init; }
    public long NanoCpus { get; init; }
    public long PidsLimit { get; init; }
    public string[]? SecurityOpt { get; init; }
    public string[]? CapDrop { get; init; }
    public string[]? ExtraHosts { get; init; }
    public DkLogConfig? LogConfig { get; init; }
    public bool Init { get; init; }
    public bool AutoRemove { get; init; }
    public long ShmSize { get; init; }
}
public sealed record DkBinding { public string HostIp { get; set; } = ""; public string HostPort { get; init; } = ""; }
public sealed record DkRestart { public string Name { get; set; } = "unless-stopped"; public int MaximumRetryCount { get; init; } }
public sealed record DkLogConfig { public string Type { get; set; } = "local"; public Dictionary<string, string>? Config { get; init; } }
public sealed record DkNetCreate { public required string Name { get; init; } public Dictionary<string, string>? Labels { get; init; } }
public sealed record DkExecCreate { public bool AttachStdin { get; init; } public bool AttachStdout { get; set; } = true; public bool AttachStderr { get; init; } = true; public bool Tty { get; init; } public string[] Cmd { get; init; } = []; public string[]? Env { get; init; } }
public sealed record DkExecStart { public bool Detach { get; init; } public bool Tty { get; init; } }

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(DkContainer[]))]
[JsonSerializable(typeof(DkInspect))]
[JsonSerializable(typeof(DkCreated))]
[JsonSerializable(typeof(DkMessage))]
[JsonSerializable(typeof(DkInfo))]
[JsonSerializable(typeof(DkNetwork[]))]
[JsonSerializable(typeof(DkVolumes))]
[JsonSerializable(typeof(DkEvent))]
[JsonSerializable(typeof(DkProgress))]
[JsonSerializable(typeof(DkCreate))]
[JsonSerializable(typeof(DkNetCreate))]
[JsonSerializable(typeof(DkExecCreate))]
[JsonSerializable(typeof(DkExecStart))]
[JsonSerializable(typeof(DkExecInspect))]
[JsonSerializable(typeof(Dictionary<string, string>))]
internal sealed partial class DkJson : JsonSerializerContext;

public sealed class DockerException(string message, HttpStatusCode code) : Exception(message) { public HttpStatusCode Code { get; } = code; }

/// <summary>Thin client for the Docker Engine API over its unix socket.</summary>
public sealed class Docker : IDisposable
{
    private readonly HttpClient _http;
    private static readonly DkJson Json = DkJson.Default;

    public Docker(string? socket = null)
    {
        var path = socket ?? Environment.GetEnvironmentVariable("ADJ_DOCKER_SOCKET") ?? "/var/run/docker.sock";
        _http = new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false,
            UseCookies = false,
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
            ConnectCallback = async (_, ct) =>
            {
                var s = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                try { await s.ConnectAsync(new UnixDomainSocketEndPoint(path), ct); return new NetworkStream(s, ownsSocket: true); }
                catch { s.Dispose(); throw; }
            },
        }) { BaseAddress = new Uri("http://docker"), Timeout = Timeout.InfiniteTimeSpan };
    }

    // ── Requests ────────────────────────────────────────────────────────────

    private async Task<HttpResponseMessage> Send(HttpMethod method, string path, HttpContent? body = null, CancellationToken ct = default, params HttpStatusCode[] tolerate)
    {
        using var req = new HttpRequestMessage(method, path) { Content = body };
        var res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (res.IsSuccessStatusCode || res.StatusCode is HttpStatusCode.NotModified or HttpStatusCode.SwitchingProtocols || tolerate.Contains(res.StatusCode)) return res;
        var text = await res.Content.ReadAsStringAsync(ct);
        res.Dispose();
        string message;
        try { message = JsonSerializer.Deserialize(text, Json.DkMessage)?.Message ?? text; } catch (JsonException) { message = text; }
        throw new DockerException(message.Trim(), res.StatusCode);
    }

    private static HttpContent Body<T>(T value, JsonTypeInfo<T> info)
    {
        // Docker rejects chunked bodies on some endpoints, so send a sized buffer.
        var c = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(value, info));
        c.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return c;
    }

    private async Task<T> Get<T>(string path, JsonTypeInfo<T> info, CancellationToken ct)
    {
        using var res = await Send(HttpMethod.Get, path, null, ct);
        await using var s = await res.Content.ReadAsStreamAsync(ct);
        return (await JsonSerializer.DeserializeAsync(s, info, ct))!;
    }

    private static string Filters(params (string Key, string Value)[] f)
    {
        var sb = new StringBuilder("{");
        foreach (var g in f.GroupBy(x => x.Key))
        {
            if (sb.Length > 1) sb.Append(',');
            sb.Append('"').Append(g.Key).Append("\":[").AppendJoin(',', g.Select(x => $"\"{JsonEncodedText.Encode(x.Value)}\"")).Append(']');
        }
        return Uri.EscapeDataString(sb.Append('}').ToString());
    }

    // ── Containers ──────────────────────────────────────────────────────────

    public Task<DkInfo> Info(CancellationToken ct = default) => Get("/info", Json.DkInfo, ct);
    public Task<DkContainer[]> List(string label, CancellationToken ct = default) => Get($"/containers/json?all=1&filters={Filters(("label", label))}", Json.DkContainerArray, ct);
    public Task<DkInspect> Inspect(string id, CancellationToken ct = default) => Get($"/containers/{id}/json", Json.DkInspect, ct);

    public async Task<string> Create(string name, DkCreate spec, CancellationToken ct = default)
    {
        using var res = await Send(HttpMethod.Post, $"/containers/create?name={Uri.EscapeDataString(name)}", Body(spec, Json.DkCreate), ct);
        return JsonSerializer.Deserialize(await res.Content.ReadAsStringAsync(ct), Json.DkCreated)!.Id;
    }

    public async Task Start(string id, CancellationToken ct = default) => (await Send(HttpMethod.Post, $"/containers/{id}/start", null, ct)).Dispose();
    public async Task Stop(string id, int seconds, CancellationToken ct = default) => (await Send(HttpMethod.Post, $"/containers/{id}/stop?t={seconds}", null, ct, HttpStatusCode.NotFound)).Dispose();
    /// <summary>Freezes every process of a container where it stands. One that ended meanwhile is as still as can be.</summary>
    public async Task Pause(string id, CancellationToken ct = default) => (await Send(HttpMethod.Post, $"/containers/{id}/pause", null, ct, HttpStatusCode.NotFound, HttpStatusCode.Conflict)).Dispose();
    public async Task Unpause(string id, CancellationToken ct = default) => (await Send(HttpMethod.Post, $"/containers/{id}/unpause", null, ct, HttpStatusCode.NotFound, HttpStatusCode.Conflict)).Dispose();
    public async Task Remove(string id, CancellationToken ct = default) => (await Send(HttpMethod.Delete, $"/containers/{id}?force=1", null, ct, HttpStatusCode.NotFound, HttpStatusCode.Conflict)).Dispose();

    public async Task Rename(string id, string name, CancellationToken ct = default) => (await Send(HttpMethod.Post, $"/containers/{id}/rename?name={Uri.EscapeDataString(name)}", null, ct)).Dispose();

    /// <summary>Yields demultiplexed log text. The caller decides about line framing.</summary>
    public async IAsyncEnumerable<string> Logs(string id, int tail, bool follow, bool timestamps, string? since = null, [EnumeratorCancellation] CancellationToken ct = default)
    {
        using var res = await Send(HttpMethod.Get, $"/containers/{id}/logs?stdout=1&stderr=1&tail={(tail < 0 ? "all" : tail)}&follow={(follow ? 1 : 0)}&timestamps={(timestamps ? 1 : 0)}{(since is null ? "" : "&since=" + Uri.EscapeDataString(since))}", null, ct);
        await using var s = await res.Content.ReadAsStreamAsync(ct);
        await foreach (var chunk in Demux(s, ct)) yield return chunk;
    }

    /// <summary>Docker frames stdout/stderr with an 8-byte header; TTY streams are raw and never go through here.</summary>
    private static async IAsyncEnumerable<string> Demux(Stream s, [EnumeratorCancellation] CancellationToken ct)
    {
        var head = new byte[8];
        var buf = new byte[16 * 1024];
        var decoder = Encoding.UTF8.GetDecoder();
        var chars = new char[Encoding.UTF8.GetMaxCharCount(buf.Length)];
        while (true)
        {
            if (await s.ReadAtLeastAsync(head, 8, throwOnEndOfStream: false, ct) < 8) yield break;
            var left = (int)BinaryPrimitives.ReadUInt32BigEndian(head.AsSpan(4));
            while (left > 0)
            {
                var n = await s.ReadAsync(buf.AsMemory(0, Math.Min(left, buf.Length)), ct);
                if (n == 0) yield break;
                left -= n;
                var c = decoder.GetChars(buf, 0, n, chars, 0);
                if (c > 0) yield return new string(chars, 0, c);
            }
        }
    }

    public async Task<string> TailLogs(string id, int lines, CancellationToken ct = default)
    {
        var sb = new StringBuilder();
        try { await foreach (var c in Logs(id, lines, false, false, null, ct)) sb.Append(c); }
        catch (DockerException) { /* container already removed */ }
        return sb.ToString();
    }

    // ── Exec ────────────────────────────────────────────────────────────────

    private async Task<string> ExecCreate(string id, DkExecCreate spec, CancellationToken ct)
    {
        using var res = await Send(HttpMethod.Post, $"/containers/{id}/exec", Body(spec, Json.DkExecCreate), ct);
        return JsonSerializer.Deserialize(await res.Content.ReadAsStringAsync(ct), Json.DkCreated)!.Id;
    }

    /// <summary>Runs a command to completion. Output goes to <paramref name="sink"/> raw when given, otherwise it is captured.</summary>
    public async Task<(int Code, string Output)> Exec(string id, string[] cmd, Stream? sink = null, Stream? stdin = null, string[]? env = null, CancellationToken ct = default)
    {
        var exec = await ExecCreate(id, new DkExecCreate { Cmd = cmd, Env = env, AttachStdin = stdin is not null }, ct);
        var output = new StringBuilder();
        await using (var duplex = await Hijack(exec, tty: false, ct))
        {
            var writer = stdin is null ? Task.CompletedTask : Task.Run(async () =>
            {
                await stdin.CopyToAsync(duplex.Stream, ct);
                duplex.CloseWrite();
            }, ct);
            var head = new byte[8];
            var buf = new byte[64 * 1024];
            while (await duplex.Stream.ReadAtLeastAsync(head, 8, false, ct) == 8)
            {
                var left = (int)BinaryPrimitives.ReadUInt32BigEndian(head.AsSpan(4));
                while (left > 0)
                {
                    var n = await duplex.Stream.ReadAsync(buf.AsMemory(0, Math.Min(left, buf.Length)), ct);
                    if (n == 0) break;
                    left -= n;
                    if (sink is not null && head[0] == 1) await sink.WriteAsync(buf.AsMemory(0, n), ct);
                    else if (output.Length < 256 * 1024) output.Append(Encoding.UTF8.GetString(buf, 0, n));
                }
            }
            await writer;
        }
        for (var i = 0; i < 50; i++)
        {
            var info = await Get($"/exec/{exec}/json", Json.DkExecInspect, ct);
            if (!info.Running) return (info.ExitCode ?? -1, output.ToString());
            await Task.Delay(100, ct);
        }
        return (-1, output.ToString());
    }

    public sealed class Duplex(Socket socket, NetworkStream stream) : IAsyncDisposable
    {
        public string ExecId { get; set; } = "";
        public Stream Stream => stream;
        public void CloseWrite() { try { socket.Shutdown(SocketShutdown.Send); } catch (SocketException) { /* peer finished first */ } }
        public ValueTask DisposeAsync() { stream.Dispose(); return ValueTask.CompletedTask; }
    }

    public async Task<Duplex> Shell(string id, int cols, int rows, CancellationToken ct)
    {
        var exec = await ExecCreate(id, new DkExecCreate { AttachStdin = true, Tty = true, Env = ["TERM=xterm-256color"], Cmd = ["/bin/sh", "-c", "exec $(command -v bash || command -v ash || echo sh)"] }, ct);
        var d = await Hijack(exec, tty: true, ct);
        await Resize(exec, cols, rows, ct);
        return d;
    }

    public async Task Resize(string exec, int cols, int rows, CancellationToken ct = default) =>
        (await Send(HttpMethod.Post, $"/exec/{exec}/resize?h={rows}&w={cols}", null, ct, HttpStatusCode.NotFound, HttpStatusCode.Conflict)).Dispose();

    /// <summary>Exec streams take over the connection, and stdin needs a real half-close, so this speaks HTTP by hand.</summary>
    private async Task<Duplex> Hijack(string exec, bool tty, CancellationToken ct)
    {
        var path = Environment.GetEnvironmentVariable("ADJ_DOCKER_SOCKET") ?? "/var/run/docker.sock";
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), ct);
            var stream = new NetworkStream(socket, ownsSocket: true);
            var body = JsonSerializer.SerializeToUtf8Bytes(new DkExecStart { Tty = tty }, Json.DkExecStart);
            var head = $"POST /exec/{exec}/start HTTP/1.1\r\nHost: docker\r\nContent-Type: application/json\r\nConnection: Upgrade\r\nUpgrade: tcp\r\nContent-Length: {body.Length}\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(head), ct);
            await stream.WriteAsync(body, ct);
            // Read the response head byte by byte: anything after it already belongs to the session.
            var resp = new StringBuilder();
            var one = new byte[1];
            while (!resp.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
            {
                if (await stream.ReadAsync(one, ct) == 0 || resp.Length > 8192) throw new DockerException("exec stream closed early", HttpStatusCode.BadGateway);
                resp.Append((char)one[0]);
            }
            var status = resp.ToString().Split(' ')[1];
            if (status is not ("101" or "200")) throw new DockerException($"exec refused: HTTP {status}", (HttpStatusCode)int.Parse(status));
            return new Duplex(socket, stream) { ExecId = exec };
        }
        catch { socket.Dispose(); throw; }
    }

    // ── Images ──────────────────────────────────────────────────────────────

    public async Task<bool> HasImage(string image, CancellationToken ct = default)
    {
        using var res = await Send(HttpMethod.Get, $"/images/{Uri.EscapeDataString(image)}/json", null, ct, HttpStatusCode.NotFound);
        return res.IsSuccessStatusCode;
    }

    /// <summary>The name that will always mean this exact image, such as nginx@sha256:…, or null for one that never came from a registry.</summary>
    public async Task<string?> PinnedName(string image, CancellationToken ct = default)
    {
        using var res = await Send(HttpMethod.Get, $"/images/{Uri.EscapeDataString(image)}/json", null, ct, HttpStatusCode.NotFound);
        if (!res.IsSuccessStatusCode) return null;
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStreamAsync(ct));
        if (!doc.RootElement.TryGetProperty("RepoDigests", out var list) || list.ValueKind != JsonValueKind.Array) return null;
        static string Short(string name) => name.Replace("docker.io/", "", StringComparison.Ordinal).Replace("library/", "", StringComparison.Ordinal);
        var name = SplitImage(image).Name;
        return list.EnumerateArray().Select(d => d.GetString()!).FirstOrDefault(d => Short(SplitImage(d).Name) == Short(name)) is { } known ? $"{name}@{SplitImage(known).Tag}" : null;
    }

    public Task Pull(string image, RegistryLogin? login, Action<string>? progress, CancellationToken ct = default) => Hiccup.Run(() => PullOnce(image, login, progress, ct), ct);

    private async Task PullOnce(string image, RegistryLogin? login, Action<string>? progress, CancellationToken ct)
    {
        var (name, tag) = SplitImage(image);
        using var req = new HttpRequestMessage(HttpMethod.Post, $"/images/create?fromImage={Uri.EscapeDataString(name)}&tag={Uri.EscapeDataString(tag)}");
        if (login is not null)
        {
            var auth = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, string> { ["username"] = login.Username, ["password"] = login.Password, ["serveraddress"] = login.Host }, Json.DictionaryStringString);
            req.Headers.Add("X-Registry-Auth", Convert.ToBase64String(auth).Replace('+', '-').Replace('/', '_'));
        }
        using var res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        await ReadProgress(res, image, progress, ct);
    }

    public async Task Load(Stream tar, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "/images/load?quiet=1") { Content = new StreamContent(tar) };
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/x-tar");
        using var res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        await ReadProgress(res, "image archive", null, ct);
    }

    private static async Task ReadProgress(HttpResponseMessage res, string what, Action<string>? progress, CancellationToken ct)
    {
        using var r = new StreamReader(await res.Content.ReadAsStreamAsync(ct));
        while (await r.ReadLineAsync(ct) is { } line)
        {
            if (line.Length == 0) continue;
            DkProgress? p;
            try { p = JsonSerializer.Deserialize(line, Json.DkProgress); } catch (JsonException) { continue; }
            if (p?.Error is { } err) throw new DockerException($"{what}: {err}", HttpStatusCode.BadGateway);
            if (p?.Status is { } st && st is not ("Downloading" or "Extracting" or "Waiting" or "Verifying Checksum")) progress?.Invoke(p.Id is null ? st : $"{p.Id}: {st}");
        }
        if (!res.IsSuccessStatusCode) throw new DockerException($"{what}: registry answered {(int)res.StatusCode}", res.StatusCode);
    }

    public async Task Save(string image, Stream to, CancellationToken ct = default)
    {
        using var res = await Send(HttpMethod.Get, $"/images/{Uri.EscapeDataString(image)}/get", null, ct);
        await res.Content.CopyToAsync(to, ct);
    }

    public async Task RemoveImage(string image, CancellationToken ct = default) => (await Send(HttpMethod.Delete, $"/images/{Uri.EscapeDataString(image)}", null, ct, HttpStatusCode.NotFound, HttpStatusCode.Conflict)).Dispose();

    public static (string Name, string Tag) SplitImage(string image)
    {
        var at = image.IndexOf('@');
        if (at > 0) return (image[..at], image[(at + 1)..]);
        var colon = image.LastIndexOf(':');
        return colon > image.LastIndexOf('/') ? (image[..colon], image[(colon + 1)..]) : (image, "latest");
    }

    public static string RegistryOf(string image)
    {
        var first = image.Split('/')[0];
        return image.Contains('/') && (first.Contains('.') || first.Contains(':') || first == "localhost") ? first : "docker.io";
    }

    // ── Networks and events ─────────────────────────────────────────────────

    /// <summary>Creates the bridge if needed and returns its gateway address on this host.</summary>
    public async Task<string> EnsureNetwork(string name, CancellationToken ct = default)
    {
        for (var attempt = 0; ; attempt++)
        {
            var nets = await Get($"/networks?filters={Filters(("name", name))}", Json.DkNetworkArray, ct);
            if (nets.FirstOrDefault(n => n.Name == name) is { } found) return found.IPAM?.Config?.FirstOrDefault(c => c.Gateway is not null)?.Gateway?.Split('/')[0] ?? "";
            if (attempt > 2) throw new DockerException($"network {name} did not appear", HttpStatusCode.InternalServerError);
            (await Send(HttpMethod.Post, "/networks/create", Body(new DkNetCreate { Name = name, Labels = new() { ["adj.managed"] = "1" } }, Json.DkNetCreate), ct, HttpStatusCode.Conflict)).Dispose();
        }
    }

    public Task<DkNetwork[]> ManagedNetworks(CancellationToken ct = default) => Get($"/networks?filters={Filters(("label", "adj.managed=1"))}", Json.DkNetworkArray, ct);
    public async Task RemoveNetwork(string id, CancellationToken ct = default) => (await Send(HttpMethod.Delete, $"/networks/{id}", null, ct, HttpStatusCode.NotFound, HttpStatusCode.Forbidden, HttpStatusCode.Conflict)).Dispose();
    public async Task<DkVolume[]> Volumes(string label, CancellationToken ct = default) => (await Get($"/volumes?filters={Filters(("label", label))}", Json.DkVolumes, ct)).Volumes ?? [];
    public async Task<bool> HasVolume(string name, CancellationToken ct = default) => (await Get($"/volumes?filters={Filters(("name", name))}", Json.DkVolumes, ct)).Volumes?.Any(v => v.Name == name) == true; // the filter also finds longer names
    public async Task RemoveVolume(string name, CancellationToken ct = default) => (await Send(HttpMethod.Delete, $"/volumes/{Uri.EscapeDataString(name)}", null, ct, HttpStatusCode.NotFound, HttpStatusCode.Conflict)).Dispose();

    public async IAsyncEnumerable<DkEvent> Events([EnumeratorCancellation] CancellationToken ct)
    {
        using var res = await Send(HttpMethod.Get, $"/events?filters={Filters(("type", "container"), ("event", "die"), ("event", "oom"), ("event", "start"), ("event", "health_status"))}", null, ct);
        using var r = new StreamReader(await res.Content.ReadAsStreamAsync(ct));
        while (await r.ReadLineAsync(ct) is { } line)
            if (line.Length > 0 && JsonSerializer.Deserialize(line, Json.DkEvent) is { } e) yield return e;
    }

    public void Dispose() => _http.Dispose();
}
