using System.Text.Json.Serialization;
// Properties with a default use `set`: the JSON source generator assigns every `init` property on construction,
// which would replace a default with null whenever the field is missing. Treat all of these as immutable anyway.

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
    /// <summary>What this stack may do to the server itself, in words, as agreed to by a person or by somebody who may do anything.</summary>
    public IReadOnlyList<string>? Reach { get; init; }
    /// <summary>The volumes and folders this stack keeps its data in.</summary>
    public IReadOnlyList<string>? Keeps { get; init; }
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
    public int GraceSeconds { get; set; } = 90;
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
    public string PathPrefix { get; set; } = "/";
    public int? Port { get; init; }
    public string? ComposeService { get; init; }
    public string? RedirectTo { get; init; }
    /// <summary>"user:sha256" for quick protection of previews and internal tools.</summary>
    public string? BasicAuth { get; init; }
    /// <summary>Requests one client may make per minute. 0 = no limit.</summary>
    public int RateLimit { get; init; }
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
    /// <summary>For whole folders, which are often bigger than a dump and change less.</summary>
    public static BackupPolicy Files => new() { Keep = 3 };
    public string Schedule { get; set; } = "15 3 * * *";
    public int Keep { get; set; } = 7;
    public bool Enabled { get; set; } = true;
}

public sealed record PreviewPolicy
{
    public bool Enabled { get; init; }
    public int TtlHours { get; set; } = 72;
}

/// <param name="Retiring">No longer routed to; about to be stopped.</param>
public sealed record Stay(string Node, string Deployment, int Replicas, bool Retiring = false);

public sealed record Service
{
    public required string Id { get; init; }
    public required string Project { get; init; }
    public required string Name { get; init; }
    public ServiceKind Kind { get; init; }
    public required Source Source { get; init; }
    public BuildSpec Build { get; set; } = new();
    /// <summary>Database engine id (postgres, mysql, ...) when Kind is Database.</summary>
    public string? Engine { get; init; }

    public int? Port { get; init; }
    public string? Command { get; init; }
    public int Replicas { get; set; } = 1;
    public int MemoryMb { get; set; } = 512;
    public double Cpu { get; set; } = 1;
    public IReadOnlyList<EnvVar> Env { get; set; } = [];
    public IReadOnlyList<Volume> Volumes { get; set; } = [];
    public IReadOnlyList<PublishedPort> Ports { get; set; } = [];
    public HealthCheck Health { get; set; } = new();
    public IReadOnlyList<Domain> Domains { get; set; } = [];
    public IReadOnlyList<CronJob> Jobs { get; set; } = [];
    public BackupPolicy? Backup { get; init; }
    [JsonIgnore] public bool KeepsData => Engine is not null || Volumes.Count > 0 || Source.Keeps is { Count: > 0 };
    public PreviewPolicy Previews { get; set; } = new();

    /// <summary>Stop the containers after this many idle seconds; the edge wakes them on the next request. 0 = always on.</summary>
    public int SleepAfterSeconds { get; init; }
    public bool AutoDeploy { get; set; } = true;
    public bool Stopped { get; init; }
    /// <summary>Pin to one node. Services with volumes are pinned automatically once placed.</summary>
    public string? Node { get; init; }
    /// <summary>Nodes currently holding replicas, chosen by the scheduler.</summary>
    public IReadOnlyList<string> Placement { get; set; } = [];
    /// <summary>Copies on nodes the service is moving away from. They serve until the new ones do.</summary>
    public IReadOnlyList<Stay> Leaving { get; set; } = [];
    /// <summary>Set while its data travels to another server. It counts as placed on the old one until that is done.</summary>
    public Move? Moving { get; init; }
    /// <summary>Its data as it was on the server it moved away from, for going back if the new place turns out bad.</summary>
    public OldCopy? OldCopy { get; init; }

    public string? ActiveDeployment { get; init; }
    public string? PreviewOf { get; init; }
    public int? PreviewNumber { get; init; }
    public DateTimeOffset? ExpiresAt { get; init; }
    /// <summary>Mesh-wide TCP port other nodes use to reach this service.</summary>
    public int LinkPort { get; init; }
    public string WebhookSecret { get; set; } = "";
    public DateTimeOffset CreatedAt { get; init; }
}

public sealed record Deployment
{
    public required string Id { get; init; }
    public required string ServiceId { get; init; }
    public int Number { get; init; }
    public DeployStatus Status { get; init; }
    public required Actor By { get; init; }
    public string Reason { get; set; } = "";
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
    public string Hostname { get; set; } = "";
    public string Os { get; set; } = "";
    public string Arch { get; set; } = "";
    public string Kernel { get; set; } = "";
    public string Docker { get; set; } = "";
    public string Version { get; set; } = "";
    public int Cpus { get; init; }
    public long MemoryMb { get; init; }
    public long DiskGb { get; init; }
    public string PublicIp { get; set; } = "";
    /// <summary>Somebody set this address by hand, so nobody should guess a better one.</summary>
    public bool IpGiven { get; set; }
    /// <summary>SHA-256 of the node's link certificate; peers pin it.</summary>
    public string LinkFingerprint { get; set; } = "";
    public int LinkPort { get; init; }
    public int HttpPort { get; init; }
    public int HttpsPort { get; init; }
}

public sealed record FleetNode
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public NodeStatus Status { get; init; }
    public string Provider { get; set; } = "manual";
    public string? ProviderId { get; init; }
    public string? ServerType { get; init; }
    public string? Region { get; init; }
    public string Ip { get; set; } = "";
    public decimal MonthlyCost { get; init; }
    public bool Cordoned { get; init; }
    public bool Local { get; init; }
    public IReadOnlyList<string> Labels { get; set; } = [];
    public string SecretHash { get; set; } = "";
    public NodeFacts Facts { get; set; } = new();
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
    public string Detail { get; set; } = "";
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

/// <param name="WasStopped">What <see cref="Service.Stopped"/> goes back to; it is set while the files are copied.</param>
/// <param name="HandedOver">Its data has arrived and it starts in the new place. The old one keeps its stopped containers until that is certain.</param>
public sealed record Move(string To, bool WasStopped, string From = "", bool HandedOver = false);
/// <param name="Roots">The volumes and folders it consists of, to see before going back that they are all still there.</param>
/// <param name="Keeps">What the service kept then. If it keeps more now, the old copy is not enough for it.</param>
public sealed record OldCopy(string Node, DateTimeOffset At, IReadOnlyList<string> Roots, IReadOnlyList<string> Keeps);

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
    /// <summary>For how long the service stood still while its files were copied.</summary>
    public double Still { get; init; }
    /// <summary>Asked for rather than scheduled. These have their own count, so that asking often cannot push the nightly ones out.</summary>
    public bool Extra { get; init; }
}

public sealed record User
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string PasswordHash { get; init; }
    public string Role { get; set; } = "owner";
    /// <summary>Encrypted. Set once the owner has proved that their authenticator app knows it.</summary>
    public string? TotpSecret { get; init; }
    /// <summary>Hashes of single-use codes for the day the phone is lost.</summary>
    public IReadOnlyList<string> RecoveryCodes { get; init; } = [];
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
    public bool AskAbove { get; set; } = true;
    /// <summary>Limits the token to one project.</summary>
    public string? Project { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? LastUsed { get; init; }
    public DateTimeOffset? ExpiresAt { get; init; }
}

public sealed record Settings
{
    public string Id { get; set; } = "settings";
    /// <summary>Generated service hostnames hang off this. Empty = {ip}.sslip.io.</summary>
    public string BaseDomain { get; set; } = "";
    /// <summary>Hostname of the control plane UI itself.</summary>
    public string PanelHost { get; set; } = "";
    public string AcmeEmail { get; set; } = "";
    public string AcmeDirectory { get; set; } = "https://acme-v02.api.letsencrypt.org/directory";
    public bool AcmeEnabled { get; init; }
    public decimal MonthlyBudget { get; init; }
    public string Currency { get; set; } = "EUR";
    public string OwnerName { get; set; } = "";
    public AssistantSettings Assistant { get; set; } = new();
    public AutoscaleSettings Autoscale { get; set; } = new();
    public S3Settings? BackupTarget { get; init; }
    public IReadOnlyList<NotifyChannel> Channels { get; set; } = [];
    /// <summary>Sealed credentials by name: hetzner, cloudflare, github, anthropic, registry...</summary>
    public IReadOnlyDictionary<string, string> Secrets { get; set; } = new Dictionary<string, string>();
    /// <summary>The one git host each stored credential may be sent to.</summary>
    public IReadOnlyDictionary<string, string> SecretHosts { get; set; } = new Dictionary<string, string>();
    public IReadOnlyList<RegistryLogin> Registries { get; set; } = [];
    public string? DnsZoneId { get; init; }
}

public sealed record AssistantSettings
{
    public bool LlmEnabled { get; init; }
    public string Model { get; set; } = "claude-opus-5-6";
    public string Endpoint { get; set; } = "https://api.anthropic.com";
    /// <summary>Hard stop for monthly model spend, in tokens (input + output).</summary>
    public long MonthlyTokenCap { get; set; } = 2_000_000;
}

public sealed record AutoscaleSettings
{
    public bool Enabled { get; init; }
    public int MinNodes { get; set; } = 1;
    public int MaxNodes { get; set; } = 3;
    public string Provider { get; set; } = "hetzner";
    public string ServerType { get; set; } = "cax11";
    public string Region { get; set; } = "nbg1";
}

public sealed record S3Settings
{
    public required string Endpoint { get; init; }
    public required string Bucket { get; init; }
    public string Region { get; set; } = "auto";
    public required string AccessKey { get; init; }
    public string Prefix { get; set; } = "adjutant";
}

public sealed record NotifyChannel
{
    public required string Id { get; init; }
    public required string Type { get; init; }
    /// <summary>Sealed: webhook URLs and bot tokens are credentials.</summary>
    public required string Target { get; init; }
    public Severity MinSeverity { get; set; } = Severity.Warning;
    public bool Deployments { get; init; }
    /// <summary>The chat also gives orders and answers requests, in the name of <see cref="Owner"/>.</summary>
    public bool Listen { get; init; }
    public string? Owner { get; init; }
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
