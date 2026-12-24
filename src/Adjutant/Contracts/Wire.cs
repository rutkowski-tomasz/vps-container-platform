using System.Text.Json.Serialization;

namespace Adjutant;

// ── What a node is told to be ───────────────────────────────────────────────
// The control plane sends a complete NodeSpec; the node reconciles towards it and keeps doing so
// from its on-disk copy when the control plane is unreachable.

public sealed record NodeSpec
{
    public long Revision { get; init; }
    public string NodeId { get; set; } = "";
    public IReadOnlyList<Workload> Workloads { get; set; } = [];
    /// <summary>Services the control plane could not describe this time. The node leaves what it has of them alone.</summary>
    public IReadOnlyList<string> Keep { get; set; } = [];
    public IReadOnlyList<Route> Routes { get; set; } = [];
    public IReadOnlyList<Peer> Peers { get; set; } = [];
    public IReadOnlyList<TcpGate> Gates { get; set; } = [];
    public IReadOnlyList<CertBundle> Certs { get; set; } = [];
    public IReadOnlyDictionary<string, string> AcmeTokens { get; set; } = new Dictionary<string, string>();
    public IReadOnlyList<RegistryLogin> Registries { get; set; } = [];
}

public sealed record Workload
{
    public required string ServiceId { get; init; }
    public required string Name { get; init; }
    public required string Project { get; init; }
    public ServiceKind Kind { get; init; }
    public required string DeploymentId { get; init; }
    public string Image { get; set; } = "";
    /// <summary>Where to fetch the image when it was built on another node.</summary>
    public string? ImageBlob { get; init; }
    public string? Site { get; init; }
    public string? Compose { get; init; }
    public int? Port { get; init; }
    public IReadOnlyList<string> Command { get; set; } = [];
    public int Replicas { get; set; } = 1;
    public int MemoryMb { get; init; }
    public double Cpu { get; init; }
    public IReadOnlyList<string> Env { get; set; } = [];
    public IReadOnlyList<Volume> Volumes { get; set; } = [];
    public IReadOnlyList<PublishedPort> Ports { get; set; } = [];
    public HealthCheck Health { get; set; } = new();
    public string? HealthCommand { get; init; }
    public int SleepAfterSeconds { get; init; }
    public bool Stopped { get; init; }
    /// <summary>With <see cref="Stopped"/>: get images, networks and volumes ready, because it is about to move here.</summary>
    public bool Prepare { get; init; }
}

public sealed record Route
{
    public required string Host { get; init; }
    public string PathPrefix { get; set; } = "/";
    public string? ServiceId { get; init; }
    public int? Port { get; init; }
    public string? ComposeService { get; init; }
    public string? RedirectTo { get; init; }
    public string? BasicAuth { get; init; }
    /// <summary>Requests one client may make per minute. 0 = no limit.</summary>
    public int RateLimit { get; init; }
    [JsonIgnore] public string LimitKey => field ??= Host + PathPrefix;
    /// <summary>Nodes holding replicas; the edge prefers itself and forwards to peers otherwise.</summary>
    public IReadOnlyList<string> Nodes { get; set; } = [];
    public bool Panel { get; init; }
}

public sealed record Peer(string NodeId, string Address, int Port, string Fingerprint);

/// <summary>
/// A port on this node's container gateway that leads to a service wherever it runs, waking it if needed.
/// Containers use it when their neighbour lives on another node or may be asleep.
/// </summary>
public sealed record TcpGate(string ServiceId, string NodeId, int ListenPort, int TargetPort);

public sealed record CertBundle(string Host, string Pfx, DateTimeOffset NotAfter);

public sealed record WorkloadStatus
{
    public required string ServiceId { get; init; }
    public required string DeploymentId { get; init; }
    public RunState State { get; init; }
    public int Running { get; init; }
    public int Restarts { get; init; }
    public string? Error { get; init; }
    public string? Logs { get; init; }
    /// <summary>The release actually receiving traffic; differs from DeploymentId when a rollout failed.</summary>
    public string? Serving { get; init; }
}

// ── Messages on the node link ───────────────────────────────────────────────

[JsonPolymorphic(TypeDiscriminatorPropertyName = "t")]
[JsonDerivedType(typeof(Hello), "hello")]
[JsonDerivedType(typeof(Observed), "observed")]
[JsonDerivedType(typeof(MetricsFrame), "metrics")]
[JsonDerivedType(typeof(BuildLog), "buildLog")]
[JsonDerivedType(typeof(BuildDone), "buildDone")]
[JsonDerivedType(typeof(StreamData), "data")]
[JsonDerivedType(typeof(StreamEnd), "end")]
[JsonDerivedType(typeof(TaskDone), "taskDone")]
[JsonDerivedType(typeof(NodeEvent), "event")]
[JsonDerivedType(typeof(Desired), "desired")]
[JsonDerivedType(typeof(Cadence), "cadence")]
[JsonDerivedType(typeof(BuildRequest), "build")]
[JsonDerivedType(typeof(CancelBuild), "cancelBuild")]
[JsonDerivedType(typeof(OpenLogs), "logs")]
[JsonDerivedType(typeof(OpenShell), "shell")]
[JsonDerivedType(typeof(RunTask), "task")]
[JsonDerivedType(typeof(ShellResize), "resize")]
public abstract record LinkMessage;

// node → control plane
public sealed record Hello(NodeFacts Facts) : LinkMessage;
public sealed record Observed(long Revision, IReadOnlyList<WorkloadStatus> Workloads) : LinkMessage;
/// <summary>Node = [cpu%, memUsedMb, diskUsedGb, rxKBs, txKBs, load1, memPressure%, ioPressure%]; service = [cpuMilli, memMb, rps, errPct, p50ms, p95ms, running].</summary>
public sealed record MetricsFrame(long At, float[] Node, Dictionary<string, float[]> Services) : LinkMessage;
public sealed record BuildLog(string DeploymentId, string Text) : LinkMessage;
public sealed record BuildDone(string DeploymentId, bool Ok, string? Image, string? Site, string? Commit, string? CommitMessage, string? Error, string? Detected, int? Port, string? ImageBlob) : LinkMessage;
public sealed record StreamData(string Stream, string Data, bool Binary = false) : LinkMessage;
public sealed record StreamEnd(string Stream, string? Error = null) : LinkMessage;
public sealed record TaskDone(string TaskId, bool Ok, string Output, int ExitCode, long Bytes = 0, double Seconds = 0, double Still = 0) : LinkMessage;
public sealed record NodeEvent(string Kind, string? ServiceId, string Text, string? Evidence = null) : LinkMessage;

// control plane → node
public sealed record Desired(NodeSpec Spec) : LinkMessage;
public sealed record Cadence(int Seconds) : LinkMessage;
public sealed record BuildRequest : LinkMessage
{
    public required string DeploymentId { get; init; }
    public required string ServiceId { get; init; }
    public required string ServiceName { get; init; }
    public required string Project { get; init; }
    /// <summary>Nothing to build: find out which exact version this name stands for right now, and fetch it.</summary>
    public string? Image { get; init; }
    public string? Repo { get; init; }
    public string? Ref { get; init; }
    public string? Commit { get; init; }
    public string? RepoToken { get; init; }
    public string? UploadBlob { get; init; }
    public string? Path { get; init; }
    public BuildSpec Build { get; set; } = new();
    public ServiceKind Kind { get; init; }
    public IReadOnlyList<string> Env { get; set; } = [];
    /// <summary>Upload the result so other nodes can run it.</summary>
    public bool Export { get; init; }
    public IReadOnlyList<RegistryLogin> Registries { get; set; } = [];
}
public sealed record CancelBuild(string DeploymentId) : LinkMessage;
public sealed record OpenLogs(string Stream, string ServiceId, int Tail, bool Follow, string? Since = null, string? Grep = null) : LinkMessage;
public sealed record OpenShell(string Stream, string ServiceId, string? ComposeService, int Cols, int Rows) : LinkMessage;
public sealed record ShellResize(string Stream, int Cols, int Rows) : LinkMessage;

/// <summary>One-shot work: exec, backup, restore, prune, restart.</summary>
public sealed record RunTask : LinkMessage
{
    public required string TaskId { get; init; }
    public required string Kind { get; init; }
    public string? ServiceId { get; init; }
    public string? Command { get; init; }
    public string? Engine { get; init; }
    public string? Blob { get; init; }
    public IReadOnlyList<string> Volumes { get; set; } = [];
    /// <summary>For a move: also volumes that nobody gave a name, and in the new place whatever still has a use there.</summary>
    public bool Whole { get; init; }
    public int TimeoutSeconds { get; set; } = 60;
}
