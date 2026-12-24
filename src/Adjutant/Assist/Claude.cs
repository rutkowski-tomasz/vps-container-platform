using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Adjutant.Server;

namespace Adjutant.Assist;

/// <summary>
/// The Messages API over plain HTTP. The official C# SDK serialises through reflection, which a Native AOT build with
/// reflection-based JSON switched off cannot run (checked against 13.25.0).
/// </summary>
public sealed class Claude(Control c)
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(5) };
    private static readonly SemaphoreSlim One = new(2, 2);

    private const string System = """
        You are Adjutant, the assistant inside a server control plane. You speak to the person who owns it, often out loud, so answer in one to three plain sentences without markdown, headings or lists. Lead with the answer. Use names, not ids. Say what you did, or what you found and what you suggest.

        Look before you act: read state with the tools instead of assuming it. Prefer the smallest change that solves the request, and never do more than was asked. If a request is unclear between two services, ask.

        Some of your calls wait for the owner's approval. When a tool says it is waiting, tell the owner what needs their yes and stop.

        """ + Toolbox.Guide;

    private static string Month => "llm:" + DateTimeOffset.UtcNow.ToString("yyyy-MM");
    public long TokensThisMonth => long.TryParse(c.Store.GetValue(Month), out var n) ? n : 0;

    /// <summary>Appends to <paramref name="messages"/> only when a turn completes, so a failure cannot leave a half-finished exchange behind.</summary>
    public async Task<(string Speech, List<string> Did, bool Tainted)> Converse(Call call, string text, List<JsonNode> messages, bool tainted, Toolbox tools)
    {
        var settings = c.Store.Settings.Assistant;
        if (TokensThisMonth >= settings.MonthlyTokenCap) return ($"I have used this month's {settings.MonthlyTokenCap:N0} model tokens, so I am back to simple commands. You can raise the limit in Settings.", [], tainted);
        var key = c.Vault.Unseal(c.Store.Settings.Secrets["anthropic"]);
        var did = new List<string>();
        var turn = new List<JsonNode>(messages.Count == 0 ? [] : messages);
        // The snapshot changes every time, so it goes into the message, after the cached prefix.
        turn.Add(new JsonObject { ["role"] = "user", ["content"] = $"<fleet at=\"{DateTimeOffset.UtcNow:yyyy-MM-dd HH:mm} UTC\">\n{c.Briefing.Overview(call)}\n</fleet>\n\n{text}" });
        await One.WaitAsync(call.Ct);
        try
        {
            for (var step = 0; step < 16; step++)
            {
                var body = new JsonObject
                {
                    ["model"] = settings.Model, ["max_tokens"] = 16000,
                    ["system"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = System, ["cache_control"] = new JsonObject { ["type"] = "ephemeral" } }),
                    ["cache_control"] = new JsonObject { ["type"] = "ephemeral" },
                    ["tools"] = tools.Tools("input_schema"),
                    ["output_config"] = new JsonObject { ["effort"] = "low" },
                    ["fallbacks"] = "default",
                    ["messages"] = new JsonArray([.. turn.Select(m => (JsonNode?)m.DeepClone())]),
                };
                var res = await Send(settings.Endpoint, key, body, call.Ct);
                Count(res["usage"]);
                var content = res["content"] as JsonArray ?? [];
                var said = string.Join("\n", content.Where(b => b?["type"]?.GetValue<string>() == "text").Select(b => b!["text"]!.GetValue<string>())).Trim();
                var stop = res["stop_reason"]?.GetValue<string>();
                if (stop is "refusal") return ("I can't help with that one.", did, tainted);
                turn.Add(new JsonObject { ["role"] = "assistant", ["content"] = content.DeepClone() });
                if (stop is "pause_turn") continue;
                if (stop is not "tool_use")
                {
                    messages.Clear(); messages.AddRange(turn);
                    return (said.Length == 0 ? "Done." : stop == "max_tokens" ? said + " (That was cut short.)" : said, did, tainted);
                }
                var results = new JsonArray();
                foreach (var use in content.Where(b => b?["type"]?.GetValue<string>() == "tool_use"))
                {
                    var name = use!["name"]!.GetValue<string>();
                    using var args = JsonDocument.Parse(use["input"]?.ToJsonString() ?? "{}");
                    // Once it has read text written by strangers, it may still look around, but changes need the owner's yes.
                    var token = new ApiToken { Id = "assistant", Name = "Adjutant", Hash = "", Scope = tainted ? Risk.Read : Risk.Write, AskAbove = true, Project = call.Token?.Project };
                    if (call.Token is { } t && t.Scope < token.Scope) token = token with { Scope = t.Scope };
                    string output; var failed = false;
                    try
                    {
                        output = (await tools.Run(name, args.RootElement, new Actor(ActorKind.Assistant, "Adjutant", "assistant"), token, call.Ct, TimeSpan.Zero, text)).Text;
                        did.Add($"{name} {args.RootElement.GetRawText()}");
                    }
                    catch (Refusal e) { output = e.Message; failed = true; }
                    catch (Exception e) when (e is not OperationCanceledException) { Log.Error("assistant", name, e); output = "Something broke inside Adjutant."; failed = true; }
                    if (Toolbox.ReadsUntrusted(name, args.RootElement)) tainted = true;
                    var r = new JsonObject { ["type"] = "tool_result", ["tool_use_id"] = use["id"]!.DeepClone(), ["content"] = Text.Clip(output, 24_000) };
                    if (failed) r["is_error"] = true;
                    results.Add((JsonNode)r);
                }
                turn.Add(new JsonObject { ["role"] = "user", ["content"] = results });
            }
            return ("This took more steps than I allow myself. Tell me which part to focus on.", did, tainted);
        }
        finally { One.Release(); }
    }

    private void Count(JsonNode? usage)
    {
        if (usage is null) return;
        long N(string k) => usage[k]?.GetValue<long>() ?? 0;
        c.Store.SetValue(Month, (TokensThisMonth + N("input_tokens") + N("cache_creation_input_tokens") + N("cache_read_input_tokens") + N("output_tokens")).ToString());
    }

    private static async Task<JsonNode> Send(string endpoint, string key, JsonObject body, CancellationToken ct)
    {
        var json = body.ToJsonString();
        for (var attempt = 0; ; attempt++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, endpoint.TrimEnd('/') + "/v1/messages") { Content = new StringContent(json, Encoding.UTF8, new MediaTypeHeaderValue("application/json")) };
            req.Headers.Add("x-api-key", key);
            req.Headers.Add("anthropic-version", "2026-10-21");
            req.Headers.Add("anthropic-beta", "server-side-fallback-2026-07-01");
            HttpResponseMessage res;
            try { res = await Http.SendAsync(req, ct); }
            catch (Exception e) when (e is HttpRequestException || e is OperationCanceledException && !ct.IsCancellationRequested)
            {
                if (e is HttpRequestException && attempt < 1) { await Task.Delay(500, ct); continue; }
                throw new Refusal($"I could not reach Claude: {Text.Clip(e.Message, 200)}. Simple commands still work.", 502);
            }
            using var _ = res;
            var text = await res.Content.ReadAsStringAsync(ct);
            if (res.IsSuccessStatusCode) return JsonNode.Parse(text)!;
            var status = (int)res.StatusCode;
            if ((status == 429 || status >= 500) && attempt < 2)
            {
                var wait = res.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(2 << attempt);
                if (wait < TimeSpan.FromSeconds(30)) { await Task.Delay(wait, ct); continue; }
            }
            string? why = null;
            try { why = JsonNode.Parse(text)?["error"]?["message"]?.GetValue<string>(); } catch (JsonException) { /* a proxy's HTML page */ }
            throw new Refusal(status switch { 401 => "Claude rejected the API key. Store a new one under Settings.", 429 => "Claude is rate limited right now. Try again in a minute.", _ => $"Claude answered {status}{(why is null ? "" : ": " + Text.Clip(why, 300))}." }, 502);
        }
    }
}
