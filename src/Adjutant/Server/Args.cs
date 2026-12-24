using System.ComponentModel;
using System.Text.Json.Serialization;

namespace Adjutant.Server;

// Arguments of every action. The descriptions become the JSON schema that people, CLIs and models read.

public sealed record NoArgs;
public sealed record ServiceArgs([property: Description("Service as 'project/name', a unique name, or its id")] string Service);
public sealed record NodeArgs([property: Description("Node name or id")] string Node);
public sealed record IdArgs([property: Description("Id")] string Id);
public sealed record ListServicesArgs([property: Description("Only this project")] string? Project = null, [property: Description("Filter: running, asleep, failed, degraded, stopped")] string? State = null);

public record ServiceFields
{
    [Description("Container image, for example ghcr.io/acme/api:1.4")] public string? Image { get; init; }
    [Description("https:// git repository to build from")] public string? Repo { get; init; }
    [Description("Branch, default: the repository's default")] public string? Branch { get; init; }
    [Description("Sub-folder that holds the app, for monorepos")] public string? Path { get; init; }
    [Description("Name of a stored secret with a token for a private repository")] public string? Credential { get; init; }
    [Description("Port the app listens on. Detected from the image when omitted. It also receives PORT")] public int? Port { get; init; }
    [Description("Memory limit in MB")] public int? MemoryMb { get; init; }
    [Description("CPU limit in cores, for example 0.5")] public double? Cpu { get; init; }
    [Description("Number of replicas")] public int? Replicas { get; init; }
    [Description("Environment variables. Merged with existing ones; null removes a key. Use ${{db.URL}} to reference a neighbour")] public Dictionary<string, string?>? Env { get; init; }
    [Description("Persistent volumes as {name: mountPath}")] public Dictionary<string, string>? Volumes { get; init; }
    [Description("Extra raw ports published on the server as {hostPort: containerPort}, for non-HTTP services")] public Dictionary<string, int>? PublishPorts { get; init; }
    [Description("HTTP path that must answer below 400 before a release goes live")] public string? HealthPath { get; init; }
    [Description("Seconds a release may take to become healthy")] public int? GraceSeconds { get; init; }
    [Description("Put it to sleep after this many idle minutes; the next request wakes it. 0 keeps it on")] public double? SleepAfterMinutes { get; init; }
    [Description("Command to run instead of the image default")] public string? Command { get; init; }
    [Description("Dockerfile path when not ./Dockerfile")] public string? Dockerfile { get; init; }
    [Description("Install command override")] public string? InstallCommand { get; init; }
    [Description("Build command override")] public string? BuildCommand { get; init; }
    [Description("Start command override for built apps")] public string? StartCommand { get; init; }
    [Description("Folder with built static files. Setting it serves them from the edge without a container")] public string? OutputDir { get; init; }
    [Description("Deploy on push to the branch")] public bool? AutoDeploy { get; init; }
    [Description("Create a preview environment for each pull request")] public bool? Previews { get; init; }
    [Description("Pin to a node by name; empty string unpins")] public string? Node { get; init; }
}
public sealed record CreateArgs : ServiceFields
{
    [Description("Service name: lowercase letters, digits and dashes")] public required string Name { get; init; }
    [Description("Project it belongs to; created when missing")] public string Project { get; set; } = "main";
    [Description("Public hostname. Omit for a generated one, 'none' for no public address")] public string? Domain { get; init; }
    [Description("True when the source will be uploaded with `adj up`")] public bool Upload { get; init; }
    [Description("Deploy right away")] public bool Deploy { get; set; } = true;
    [Description("Return only when the release is live or failed")] public bool Wait { get; set; } = true;
}
public sealed record UpdateArgs : ServiceFields
{
    [Description("Service as 'project/name', a unique name, or its id")] public required string Service { get; init; }
    [Description("Roll the change out now")] public bool Apply { get; set; } = true;
    [Description("Return only when the change is live or failed")] public bool Wait { get; set; } = true;
}
public sealed record DeployArgs(
    [property: Description("Service as 'project/name', a unique name, or its id")] string Service,
    [property: Description("Branch or tag instead of the configured one")] string? Ref = null,
    [property: Description("New image tag or full image reference, for image services")] string? Image = null,
    [property: Description("Upload id returned by PUT /api/upload")] string? Upload = null,
    [property: Description("Return only when it is live or failed")] bool Wait = true);
public sealed record RollbackArgs([property: Description("Service")] string Service, [property: Description("Release number to return to; default: the one before the current")] int? Release = null, bool Wait = true);
public sealed record ScaleArgs([property: Description("Service")] string Service, [property: Description("Replicas, 1 to 20")] int Replicas);
public sealed record MoveArgs([property: Description("Service")] string Service, [property: Description("Target node name")] string Node, [property: Description("Return when it runs there. Only matters for services that keep data")] bool Wait = true, [property: Description("Go back to the data an earlier move left on that node, and leave behind what was written since. For when the new place turned out bad")] bool OldCopy = false);
public sealed record DrainArgs([property: Description("Node name or id")] string Node, [property: Description("Also move databases, volumes and stacks. Each stands still while its files travel")] bool WithData = false);
public sealed record DeleteServiceArgs([property: Description("Service")] string Service, [property: Description("Also delete its volumes. Cannot be undone")] bool DeleteData = false);
public sealed record LogsArgs(
    [property: Description("Service")] string Service,
    [property: Description("Lines from the end, up to 2000")] int Tail = 100,
    [property: Description("Only lines containing this text")] string? Grep = null,
    [property: Description("Only since, for example 10m, 2h or an ISO time")] string? Since = null);
public sealed record TrafficArgs([property: Description("Service")] string Service, [property: Description("Only status 400 and above")] bool ErrorsOnly = false);
public sealed record MetricsArgs([property: Description("Service or node name")] string Subject, [property: Description("Window: 15m, 1h, 6h, 24h, 7d, 30d")] string Window = "1h");
public sealed record ExecArgs([property: Description("Service")] string Service, [property: Description("Shell command to run inside the container")] string Command, [property: Description("Container inside a compose stack")] string? Container = null, [property: Description("Timeout in seconds, up to 600")] int TimeoutSeconds = 60);
public sealed record DomainArgs(
    [property: Description("Service")] string Service, [property: Description("Hostname")] string Host, [property: Description("Path prefix")] string Path = "/",
    [property: Description("Container port, when not the main one")] int? Port = null, [property: Description("Container inside a compose stack")] string? Container = null,
    [property: Description("Redirect to this hostname or URL instead of serving")] string? RedirectTo = null, [property: Description("Protect with 'user:password'")] string? BasicAuth = null,
    [property: Description("Requests one client may make per minute, for example 60 for a login page; 0 = no limit")] int? RateLimit = null);
public sealed record ProjectArgs([property: Description("Project name")] string Name, [property: Description("What it is for")] string? Description = null);
public sealed record DatabaseArgs([property: Description("postgres, mysql, mariadb, redis or mongodb")] string Engine, [property: Description("Name, for example db")] string Name = "db", [property: Description("Project")] string Project = "main", [property: Description("Image version tag, for example 16-alpine")] string? Version = null, [property: Description("Memory limit in MB")] int? MemoryMb = null, [property: Description("Daily backups")] bool Backup = true, [property: Description("Pin to a node")] string? Node = null, bool Wait = true);
public sealed record TemplateSearchArgs([property: Description("Words to search for")] string? Query = null, [property: Description("Category, for example analytics")] string? Category = null, int Limit = 20);
public sealed record TemplateDeployArgs([property: Description("Template id from template.search")] string Template, [property: Description("Name; default: the template id")] string? Name = null, [property: Description("Project")] string Project = "main", [property: Description("Values for variables the template asks for")] Dictionary<string, string?>? Env = null, [property: Description("Hostname for the main service")] string? Domain = null, [property: Description("Put it on this node; default: where there is most room")] string? Node = null, bool Wait = true);
public sealed record ComposeArgs([property: Description("Name of the stack")] string Name, [property: Description("docker-compose YAML")] string Yaml, [property: Description("Project")] string Project = "main", [property: Description("Values for variables")] Dictionary<string, string?>? Env = null, [property: Description("Hostname for the main service")] string? Domain = null, [property: Description("Put it on this node; default: where there is most room")] string? Node = null, bool Wait = true);
public sealed record JobArgs([property: Description("Service")] string Service, [property: Description("Job name")] string Name, [property: Description("Five-field cron in UTC, for example '0 4 * * *'")] string Schedule, [property: Description("Shell command, run inside the service's container")] string Command, bool Paused = false);
public sealed record JobRefArgs([property: Description("Service")] string Service, [property: Description("Job name")] string Name);
public sealed record BackupPolicyArgs([property: Description("Service")] string Service, [property: Description("Cron in UTC")] string? Schedule = null, [property: Description("How many to keep")] int? Keep = null, bool Enabled = true);
public sealed record RestoreArgs([property: Description("Service")] string Service, [property: Description("Backup id from backup.list; default: the latest good one")] string? Backup = null, [property: Description("Go on although the data that is there now cannot be copied first")] bool SkipCopy = false);
public sealed record OffersArgs([property: Description("hetzner")] string Provider = "hetzner", [property: Description("Minimum memory in GB")] double MinMemoryGb = 0, [property: Description("x64 or arm64")] string? Arch = null);
public sealed record ProvisionArgs([property: Description("Server type, for example cax11")] string Type, [property: Description("Region, for example nbg1")] string Region = "nbg1", [property: Description("Node name")] string? Name = null, [property: Description("Provider")] string Provider = "hetzner");
public sealed record JoinArgs([property: Description("Name for the node; default: its hostname")] string? Name = null, [property: Description("What you pay for it per month, for cost reports")] decimal? MonthlyCost = null);
public sealed record NodeUpdateArgs([property: Description("Node")] string Node, string? Name = null, decimal? MonthlyCost = null, [property: Description("Keep new services away")] bool? Cordoned = null);
public sealed record RemoveNodeArgs([property: Description("Node")] string Node, [property: Description("Remove even if services with data live there")] bool Force = false);
public sealed record ActivityArgs(int Limit = 30, [property: Description("Only this service or node")] string? Subject = null);
public sealed record IncidentArgs([property: Description("Include resolved ones")] bool All = false);
public sealed record DecideArgs([property: Description("Approval id")] string Id, bool Approve);
public sealed record TokenArgs([property: Description("Who will use it, for example 'claude-code'")] string Name, [property: Description("Highest risk it may run alone: read, write or destructive")] Risk Scope = Risk.Write, [property: Description("Riskier calls wait for a human instead of failing")] bool AskAbove = true, [property: Description("Limit to one project")] string? Project = null, [property: Description("Days until it expires; 0 = never")] int Days = 0);
public sealed record SettingsArgs
{
    [Description("Wildcard domain for generated hostnames, for example apps.example.com")] public string? BaseDomain { get; init; }
    [Description("Hostname of this control plane")] public string? PanelHost { get; init; }
    public string? AcmeEmail { get; init; }
    [Description("Issue HTTPS certificates automatically")] public bool? AcmeEnabled { get; init; }
    public string? AcmeDirectory { get; init; }
    [Description("Refuse to order servers beyond this monthly total")] public decimal? MonthlyBudget { get; init; }
    [Description("How the assistant addresses you")] public string? OwnerName { get; init; }
    [Description("Let the assistant use Claude for requests the built-in grammar does not understand")] public bool? LlmEnabled { get; init; }
    [Description("Model id")] public string? LlmModel { get; init; }
    [Description("Address of the Messages API, when a gateway stands in between. Empty goes back to Anthropic")] public string? LlmEndpoint { get; init; }
    public long? LlmMonthlyTokenCap { get; init; }
    public bool? Autoscale { get; init; }
    public int? AutoscaleMin { get; init; }
    public int? AutoscaleMax { get; init; }
    public string? AutoscaleType { get; init; }
    public string? AutoscaleRegion { get; init; }
    [Description("Cloudflare zone id, to manage DNS records automatically")] public string? DnsZoneId { get; init; }
}
public sealed record SecretArgs([property: Description("Name: hetzner, cloudflare, anthropic, github, or your own")] string Name, [property: Description("Value; empty removes it")] string Value, [property: Description("For git credentials: the only host it is sent to. Known for github, gitlab, bitbucket and codeberg")] string? Host = null);
public sealed record StorageArgs([property: Description("S3 endpoint; empty goes back to the control plane's disk")] string Endpoint, string Bucket = "", string AccessKey = "", string SecretKey = "", string Region = "auto", string Prefix = "adjutant");
public sealed record ChannelArgs([property: Description("email, discord, slack, telegram, ntfy or webhook")] string Type, [property: Description("Webhook URL. For email smtp://user:password@host:587?from=…&to=…,… (percent-encoded). For telegram a bot token, to connect a chat that can also give orders, or 'token/chatId' for alerts only")] string Target, Severity MinSeverity = Severity.Warning, bool Deployments = false);
public sealed record RegistryArgs([property: Description("Registry host, for example ghcr.io")] string Host, string Username, [property: Description("Empty removes the login")] string Password);
public sealed record ManifestArgs([property: Description("Manifest: {project, services: {name: {...fields}}, databases: {name: {engine}}}")] System.Text.Json.Nodes.JsonObject Manifest, [property: Description("Hash returned by manifest.plan; apply refuses if the plan changed since")] string? PlanHash = null, [property: Description("Delete services of the project that are not in the manifest")] bool Prune = false);
public sealed record ExportArgs([property: Description("Project")] string Project);
public sealed record AskArgs([property: Description("What you want, in plain words")] string Text, [property: Description("Conversation id for follow-ups")] string? Conversation = null);
public sealed record AdviceArgs([property: Description("Advice id from advice.list")] string Id);
public sealed record FindActionArgs([property: Description("What you want to do, for example 'cron' or 'restore a backup'")] string Query);
public sealed record RunActionArgs([property: Description("Action name from find_action")] string Action, [property: Description("Its arguments")] System.Text.Json.Nodes.JsonObject? Args = null);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, AllowDuplicateProperties = false, NumberHandling = JsonNumberHandling.AllowReadingFromString, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true,
    Converters = [typeof(Camel<Risk>), typeof(Camel<Severity>)])]
[JsonSerializable(typeof(NoArgs))] [JsonSerializable(typeof(ServiceArgs))] [JsonSerializable(typeof(NodeArgs))] [JsonSerializable(typeof(IdArgs))]
[JsonSerializable(typeof(ListServicesArgs))] [JsonSerializable(typeof(CreateArgs))] [JsonSerializable(typeof(UpdateArgs))] [JsonSerializable(typeof(DeployArgs))]
[JsonSerializable(typeof(RollbackArgs))] [JsonSerializable(typeof(ScaleArgs))] [JsonSerializable(typeof(MoveArgs))] [JsonSerializable(typeof(DrainArgs))] [JsonSerializable(typeof(DeleteServiceArgs))]
[JsonSerializable(typeof(LogsArgs))] [JsonSerializable(typeof(TrafficArgs))] [JsonSerializable(typeof(MetricsArgs))] [JsonSerializable(typeof(ExecArgs))]
[JsonSerializable(typeof(DomainArgs))] [JsonSerializable(typeof(ProjectArgs))] [JsonSerializable(typeof(DatabaseArgs))] [JsonSerializable(typeof(TemplateSearchArgs))]
[JsonSerializable(typeof(TemplateDeployArgs))] [JsonSerializable(typeof(ComposeArgs))] [JsonSerializable(typeof(JobArgs))] [JsonSerializable(typeof(JobRefArgs))]
[JsonSerializable(typeof(BackupPolicyArgs))] [JsonSerializable(typeof(RestoreArgs))] [JsonSerializable(typeof(OffersArgs))] [JsonSerializable(typeof(ProvisionArgs))]
[JsonSerializable(typeof(JoinArgs))] [JsonSerializable(typeof(NodeUpdateArgs))] [JsonSerializable(typeof(RemoveNodeArgs))] [JsonSerializable(typeof(ActivityArgs))]
[JsonSerializable(typeof(IncidentArgs))] [JsonSerializable(typeof(DecideArgs))] [JsonSerializable(typeof(TokenArgs))] [JsonSerializable(typeof(SettingsArgs))]
[JsonSerializable(typeof(SecretArgs))] [JsonSerializable(typeof(StorageArgs))] [JsonSerializable(typeof(ChannelArgs))] [JsonSerializable(typeof(RegistryArgs))]
[JsonSerializable(typeof(ManifestArgs))] [JsonSerializable(typeof(ExportArgs))] [JsonSerializable(typeof(AskArgs))] [JsonSerializable(typeof(AdviceArgs))]
[JsonSerializable(typeof(FindActionArgs))] [JsonSerializable(typeof(RunActionArgs))]
internal sealed partial class ArgsJson : JsonSerializerContext;
