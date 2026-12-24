namespace Adjutant;

// The control plane's entities. All immutable: mutate with `with`, persist through Store.

public enum ServiceKind { App, Static, Database, Compose }
public enum SourceType { Image, Git, Upload, Compose }
public enum BuildMode { Auto, Dockerfile, Static }
public enum DeployStatus { Queued, Building, Shipping, Rolling, Live, Failed, Superseded, Cancelled }
public enum RunState { Pending, Starting, Running, Asleep, Degraded, Failed, Stopped }
public enum NodeStatus { Provisioning, Online, Offline, Draining, Deleting }
public enum Risk { Read, Write, Destructive }
public enum Severity { Info, Warning, Critical }
public enum ApprovalStatus { Pending, Approved, Denied, Expired }
public enum ActorKind { Human, Agent, Assistant, Webhook, System }

public sealed record Actor(ActorKind Kind, string Name, string? TokenId = null)
{
    public static readonly Actor System = new(ActorKind.System, "adjutant");
}

public sealed record Project
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public string? Description { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
}

public sealed record Source
{
    public SourceType Type { get; init; }
    public string? Image { get; init; }
    public string? Repo { get; init; }
    public string? Branch { get; init; }
    /// <summary>Sub-directory holding the app, for monorepos.</summary>
    public string? Path { get; init; }
    /// <summary>Secret name (see Settings.Secrets) with a token for private repositories.</summary>
    public string? Credential { get; init; }
    public string? Compose { get; init; }
    public string? Template { get; init; }
}

public sealed record BuildSpec
{
    public BuildMode Mode { get; init; }
    public string? Dockerfile { get; init; }
    public string? InstallCommand { get; init; }
    public string? BuildCommand { get; init; }
    public string? StartCommand { get; init; }
    /// <summary>Folder with built static files. Setting it makes the edge serve them with no container at all.</summary>
    public string? OutputDir { get; init; }
}

public sealed record HealthCheck
{
    public string? Path { get; init; }
    /// <summary>How long a new release may take to answer before it is judged failed.</summary>
    public int GraceSeconds { get; init; } = 90;
}

public sealed record Volume(string Name, string MountPath);
public sealed record PublishedPort(int Host, int Container, string Protocol = "tcp");

public sealed record EnvVar
{
    public required string Key { get; init; }
    /// <summary>Plain value, or sealed ciphertext when <see cref="Secret"/> is set.</summary>
    public required string Value { get; init; }
    public bool Secret { get; init; }
}

public sealed record Domain
{
    public required string Host { get; init; }
    public string PathPrefix { get; init; } = "/";
    public int? Port { get; init; }
    public string? ComposeService { get; init; }
    public string? RedirectTo { get; init; }
    /// <summary>"user:sha256" for quick protection of previews and internal tools.</summary>
    public string? BasicAuth { get; init; }
    public bool Generated { get; init; }
}

public sealed record CronJob
{
    public required string Name { get; init; }
    public required string Schedule { get; init; }
    public required string Command { get; init; }
    public bool Paused { get; init; }
    public DateTimeOffset? LastRun { get; init; }
    public int? LastExit { get; init; }
}

public sealed record BackupPolicy
{
    public string Schedule { get; init; } = "15 3 * * *";
    public int Keep { get; init; } = 7;
    public bool Enabled { get; init; } = true;
}

public sealed record PreviewPolicy
{
    public bool Enabled { get; init; }
    public int TtlHours { get; init; } = 72;
}

public sealed record Service
{
    public required string Id { get; init; }
    public required string Project { get; init; }
    public required string Name { get; init; }
    public ServiceKind Kind { get; init; }
    public required Source Source { get; init; }
    public BuildSpec Build { get; init; } = new();
    /// <summary>Database engine id (postgres, mysql, ...) when Kind is Database.</summary>
    public string? Engine { get; init; }

    public int? Port { get; init; }
    public string? Command { get; init; }
    public int Replicas { get; init; } = 1;
    public int MemoryMb { get; init; } = 512;
    public double Cpu { get; init; } = 1;
    public IReadOnlyList<EnvVar> Env { get; init; } = [];
    public IReadOnlyList<Volume> Volumes { get; init; } = [];
    public IReadOnlyList<PublishedPort> Ports { get; init; } = [];
    public HealthCheck Health { get; init; } = new();
    public IReadOnlyList<Domain> Domains { get; init; } = [];
    public IReadOnlyList<CronJob> Jobs { get; init; } = [];
    public BackupPolicy? Backup { get; init; }
    public PreviewPolicy Previews { get; init; } = new();

    /// <summary>Stop the containers after this many idle seconds; the edge wakes them on the next request. 0 = always on.</summary>
    public int SleepAfterSeconds { get; init; }
    public bool AutoDeploy { get; init; } = true;
    public bool Stopped { get; init; }
    /// <summary>Pin to one node. Services with volumes are pinned automatically once placed.</summary>
    public string? Node { get; init; }
    /// <summary>Nodes currently holding replicas, chosen by the scheduler.</summary>
    public IReadOnlyList<string> Placement { get; init; } = [];

    public string? ActiveDeployment { get; init; }
    public string? PreviewOf { get; init; }
    public int? PreviewNumber { get; init; }
    public DateTimeOffset? ExpiresAt { get; init; }
    /// <summary>Mesh-wide TCP port other nodes use to reach this service.</summary>
    public int LinkPort { get; init; }
    public string WebhookSecret { get; init; } = "";
    public DateTimeOffset CreatedAt { get; init; }
}

public sealed record Deployment
{
    public required string Id { get; init; }
    public required string ServiceId { get; init; }
    public int Number { get; init; }
    public DeployStatus Status { get; init; }
    public required Actor By { get; init; }
    public string Reason { get; init; } = "";
    public string? Commit { get; init; }
    public string? CommitMessage { get; init; }
    /// <summary>Overrides the service's branch (previews, redeploy of a tag).</summary>
    public string? Ref { get; init; }
    public string? Image { get; init; }
    /// <summary>Set for static releases: the edge serves this site bundle directly.</summary>
    public string? Site { get; init; }
    public string? UploadBlob { get; init; }
    public string? BuiltOn { get; init; }
    public string? Error { get; init; }
    public string? Detected { get; init; }
    public int? DetectedPort { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? StartedAt { get; init; }
    public DateTimeOffset? BuiltAt { get; init; }
    public DateTimeOffset? FinishedAt { get; init; }
}

public sealed record NodeFacts
{
    public string Hostname { get; init; } = "";
    public string Os { get; init; } = "";
    public string Arch { get; init; } = "";
    public string Kernel { get; init; } = "";
    public string Docker { get; init; } = "";
    public string Version { get; init; } = "";
    public int Cpus { get; init; }
    public long MemoryMb { get; init; }
    public long DiskGb { get; init; }
    public string PublicIp { get; init; } = "";
    /// <summary>SHA-256 of the node's link certificate; peers pin it.</summary>
    public string LinkFingerprint { get; init; } = "";
    public int LinkPort { get; init; }
    public int HttpPort { get; init; }
    public int HttpsPort { get; init; }
}

public sealed record FleetNode
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public NodeStatus Status { get; init; }
    public string Provider { get; init; } = "manual";
    public string? ProviderId { get; init; }
    public string? ServerType { get; init; }
    public string? Region { get; init; }
    public string Ip { get; init; } = "";
    public decimal MonthlyCost { get; init; }
    public bool Cordoned { get; init; }
    public bool Local { get; init; }
    public IReadOnlyList<string> Labels { get; init; } = [];
    public string SecretHash { get; init; } = "";
    public NodeFacts Facts { get; init; } = new();
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? LastSeen { get; init; }
}

public sealed record Incident
{
    public required string Id { get; init; }
    public required string Kind { get; init; }
    public Severity Severity { get; init; }
    public required string Subject { get; init; }
    public required string Title { get; init; }
    public string Detail { get; init; } = "";
    public string? Evidence { get; init; }
    public DateTimeOffset OpenedAt { get; init; }
    public DateTimeOffset? ResolvedAt { get; init; }
    public bool Acknowledged { get; init; }
}

public sealed record Approval
{
    public required string Id { get; init; }
    public required string Action { get; init; }
    public required string Args { get; init; }
    public required string Summary { get; init; }
    public required Actor By { get; init; }
    public string? Why { get; init; }
    public ApprovalStatus Status { get; init; }
    public string? DecidedBy { get; init; }
    public string? Result { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? DecidedAt { get; init; }
}

public sealed record Activity
{
    public long Id { get; init; }
    public DateTimeOffset At { get; init; }
    public required Actor By { get; init; }
    public required string Verb { get; init; }
    public string? Subject { get; init; }
    public required string Text { get; init; }
}

public sealed record BackupRun
{
    public required string Id { get; init; }
    public required string ServiceId { get; init; }
    public DateTimeOffset At { get; init; }
    public bool Ok { get; init; }
    public long Bytes { get; init; }
    public string? Location { get; init; }
    public string? Error { get; init; }
    public double Seconds { get; init; }
}

public sealed record User
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string PasswordHash { get; init; }
    public string Role { get; init; } = "owner";
    public string? TotpSecret { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
}

public sealed record ApiToken
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Hash { get; init; }
    /// <summary>Highest risk the token may run on its own.</summary>
    public Risk Scope { get; init; }
    /// <summary>Above-scope calls wait for a human instead of failing.</summary>
    public bool AskAbove { get; init; } = true;
    /// <summary>Limits the token to one project.</summary>
    public string? Project { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? LastUsed { get; init; }
    public DateTimeOffset? ExpiresAt { get; init; }
}

public sealed record Settings
{
    public string Id { get; init; } = "settings";
    /// <summary>Generated service hostnames hang off this. Empty = {ip}.sslip.io.</summary>
    public string BaseDomain { get; init; } = "";
    /// <summary>Hostname of the control plane UI itself.</summary>
    public string PanelHost { get; init; } = "";
    public string AcmeEmail { get; init; } = "";
    public string AcmeDirectory { get; init; } = "https://acme-v02.api.letsencrypt.org/directory";
    public bool AcmeEnabled { get; init; }
    public decimal MonthlyBudget { get; init; }
    public string Currency { get; init; } = "EUR";
    public string OwnerName { get; init; } = "";
    public AssistantSettings Assistant { get; init; } = new();
    public AutoscaleSettings Autoscale { get; init; } = new();
    public S3Settings? BackupTarget { get; init; }
    public IReadOnlyList<NotifyChannel> Channels { get; init; } = [];
    /// <summary>Sealed credentials by name: hetzner, cloudflare, github, anthropic, registry...</summary>
    public IReadOnlyDictionary<string, string> Secrets { get; init; } = new Dictionary<string, string>();
    public IReadOnlyList<RegistryLogin> Registries { get; init; } = [];
    public string? DnsZoneId { get; init; }
}

public sealed record AssistantSettings
{
    public bool LlmEnabled { get; init; }
    public string Model { get; init; } = "claude-opus-5-6";
    public string Endpoint { get; init; } = "https://api.anthropic.com";
    /// <summary>Hard stop for monthly model spend, in tokens (input + output).</summary>
    public long MonthlyTokenCap { get; init; } = 2_000_000;
}

public sealed record AutoscaleSettings
{
    public bool Enabled { get; init; }
    public int MinNodes { get; init; } = 1;
    public int MaxNodes { get; init; } = 3;
    public string Provider { get; init; } = "hetzner";
    public string ServerType { get; init; } = "cax11";
    public string Region { get; init; } = "nbg1";
}

public sealed record S3Settings
{
    public required string Endpoint { get; init; }
    public required string Bucket { get; init; }
    public string Region { get; init; } = "auto";
    public required string AccessKey { get; init; }
    public string Prefix { get; init; } = "adjutant";
}

public sealed record NotifyChannel
{
    public required string Id { get; init; }
    public required string Type { get; init; }
    /// <summary>Sealed: webhook URLs and bot tokens are credentials.</summary>
    public required string Target { get; init; }
    public Severity MinSeverity { get; init; } = Severity.Warning;
    public bool Deployments { get; init; }
}

public sealed record RegistryLogin
{
    public required string Host { get; init; }
    public required string Username { get; init; }
    public required string Password { get; init; }
}

public sealed record Certificate
{
    public required string Id { get; init; }
    public required string PfxSealed { get; init; }
    public DateTimeOffset NotAfter { get; init; }
    public string? LastError { get; init; }
    public DateTimeOffset? RetryAt { get; init; }
}
