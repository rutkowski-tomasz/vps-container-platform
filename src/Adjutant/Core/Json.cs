using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Adjutant;

/// <summary>Enums travel as camelCase strings. Closed generics keep this AOT-safe.</summary>
public sealed class Camel<T>() : JsonStringEnumConverter<T>(JsonNamingPolicy.CamelCase) where T : struct, Enum;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    PropertyNameCaseInsensitive = true,
    AllowOutOfOrderMetadataProperties = true,
    Converters = [
        typeof(Camel<ServiceKind>), typeof(Camel<SourceType>), typeof(Camel<BuildMode>), typeof(Camel<DeployStatus>),
        typeof(Camel<RunState>), typeof(Camel<NodeStatus>), typeof(Camel<Risk>), typeof(Camel<Severity>),
        typeof(Camel<ApprovalStatus>), typeof(Camel<ActorKind>)])]
[JsonSerializable(typeof(Project))]
[JsonSerializable(typeof(Service))]
[JsonSerializable(typeof(Deployment))]
[JsonSerializable(typeof(FleetNode))]
[JsonSerializable(typeof(Incident))]
[JsonSerializable(typeof(Approval))]
[JsonSerializable(typeof(Activity))]
[JsonSerializable(typeof(BackupRun))]
[JsonSerializable(typeof(User))]
[JsonSerializable(typeof(ApiToken))]
[JsonSerializable(typeof(Settings))]
[JsonSerializable(typeof(Certificate))]
[JsonSerializable(typeof(NodeSpec))]
[JsonSerializable(typeof(Workload))]
[JsonSerializable(typeof(LinkMessage))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(float[]))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(JsonObject))]
[JsonSerializable(typeof(JsonArray))]
[JsonSerializable(typeof(JsonNode))]
[JsonSerializable(typeof(JsonElement))]
public sealed partial class J : JsonSerializerContext
{
    private static J? _wire;

    /// <summary>The context every caller uses: compact and without needless \u escapes (payloads never land in HTML unescaped).</summary>
    public static J Wire => _wire ??= new J(new JsonSerializerOptions(Default.GeneratedSerializerOptions!) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

    public static string Write<T>(T value, JsonTypeInfo<T> info) => JsonSerializer.Serialize(value, info);
    public static JsonNode? Node<T>(T value, JsonTypeInfo<T> info) => JsonSerializer.SerializeToNode(value, info);
    public static JsonArray Array<T>(IEnumerable<T> values, JsonTypeInfo<T> info)
    {
        var a = new JsonArray();
        foreach (var v in values) a.Add(Node(v, info));
        return a;
    }
}
