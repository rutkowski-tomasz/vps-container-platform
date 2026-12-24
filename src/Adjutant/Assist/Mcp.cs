using System.Text.Json;
using System.Text.Json.Nodes;
using Adjutant.Server;

namespace Adjutant.Assist;

/// <summary>
/// Model Context Protocol, both eras: stateless 2026-07-28 (version in _meta) and the initialize handshake of earlier
/// revisions. No sessions in either, so any request can be answered by any process and nothing is kept per client.
/// </summary>
public sealed class Mcp(Func<Toolbox> tools)
{
    private const string Modern = "2026-07-28";
    private static readonly string[] Legacy = ["2025-11-25", "2025-06-18", "2025-03-26"];
    private const string VersionKey = "io.modelcontextprotocol/protocolVersion";

    public sealed record Outcome(int Status, JsonObject? Body);

    public static JsonObject Error(JsonNode? id, int code, string message, JsonNode? data = null)
    {
        var e = new JsonObject { ["code"] = code, ["message"] = message };
        if (data is not null) e["data"] = data;
        return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(), ["error"] = e };
    }

    /// <param name="header">Reads a request header on HTTP; null on stdio.</param>
    public async Task<Outcome> Handle(JsonNode? message, Func<string, string?>? header, Actor actor, ApiToken? token, CancellationToken ct)
    {
        if (message is not JsonObject m || m["method"]?.GetValueKind() != JsonValueKind.String) return new(400, Error(null, -32600, "Send one JSON-RPC request per POST."));
        var id = m["id"];
        var method = m["method"]!.GetValue<string>();
        var p = m["params"] as JsonObject;
        if (id is null) return new(202, null); // notifications need no answer

        var asked = p?["_meta"]?[VersionKey]?.GetValue<string>();
        var modern = asked is not null;
        if (modern)
        {
            if (asked != Modern) return new(400, Error(id, -32022, "Unsupported protocol version", new JsonObject { ["supported"] = new JsonArray([Modern, .. Legacy.Select(v => (JsonNode?)v)]), ["requested"] = asked }));
            if (header is not null && Mismatch(header, method, p!) is { } wrong) return new(400, Error(id, -32020, "Header mismatch: " + wrong));
        }

        JsonObject Ok(JsonObject result, bool cacheable = false)
        {
            if (modern)
            {
                result["resultType"] = "complete";
                if (cacheable) { result["ttlMs"] = 3_600_000; result["cacheScope"] = "private"; }
            }
            return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["result"] = result };
        }

        switch (method)
        {
            case "server/discover":
                return new(200, Ok(new JsonObject { ["supportedVersions"] = new JsonArray([Modern, .. Legacy.Select(v => (JsonNode?)v)]), ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() }, ["_meta"] = new JsonObject { ["io.modelcontextprotocol/serverInfo"] = Info() }, ["instructions"] = Toolbox.Guide }, true));
            case "initialize":
                var want = p?["protocolVersion"]?.GetValue<string>();
                return new(200, Ok(new JsonObject { ["protocolVersion"] = Legacy.Contains(want) ? want : Legacy[0], ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() }, ["serverInfo"] = Info(), ["instructions"] = Toolbox.Guide }));
            case "ping": return new(200, Ok([]));
            case "tools/list": return new(200, Ok(new JsonObject { ["tools"] = tools().Tools("inputSchema") }, true));
            case "tools/call":
                if (p?["name"]?.GetValueKind() != JsonValueKind.String) return new(modern ? 400 : 200, Error(id, -32602, "params.name must be the name of a tool"));
                var name = p["name"]!.GetValue<string>();
                using (var args = JsonDocument.Parse(p?["arguments"]?.ToJsonString() ?? "{}"))
                {
                    JsonObject result;
                    try
                    {
                        // Wait a little for a human: most approvals happen while the agent is still on the line.
                        var r = await tools().Run(name, args.RootElement, actor, token, ct, TimeSpan.FromSeconds(45));
                        result = new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = Text.Clip(r.Text, 60_000) }) };
                        if (r.Failed) result["isError"] = true;
                    }
                    catch (Exception e) when (e is not (Refusal or OperationCanceledException)) { Log.Error("mcp", name, e); result = new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "Something broke inside Adjutant. Its log has the details." }), ["isError"] = true }; }
                    catch (Refusal e) { result = new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = e.Message }), ["isError"] = true }; }
                    return new(200, Ok(result));
                }
            default: return new(modern ? 404 : 200, Error(id, -32601, $"Method not found: {method}"));
        }
    }

    private static JsonObject Info() => new() { ["name"] = "adjutant", ["title"] = "Adjutant", ["version"] = App.Version };

    /// <summary>Headers and body must tell the same story, or a proxy in between could be authorising a different call than we run.</summary>
    private static string? Mismatch(Func<string, string?> header, string method, JsonObject p)
    {
        static string? Decode(string? v)
        {
            if (v is null || !v.StartsWith("=?base64?", StringComparison.Ordinal) || !v.EndsWith("?=", StringComparison.Ordinal)) return v;
            try { return System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(v[9..^2])); } catch (FormatException) { return null; }
        }
        if (header("MCP-Protocol-Version") != Modern) return "MCP-Protocol-Version does not match the body.";
        if (header("Mcp-Method") != method) return "Mcp-Method does not match the body.";
        if (method == "tools/call" && Decode(header("Mcp-Name")) != p["name"]?.GetValue<string>()) return "Mcp-Name does not match the body.";
        return null;
    }
}
