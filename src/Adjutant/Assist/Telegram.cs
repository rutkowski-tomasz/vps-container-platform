using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Adjutant.Server;

namespace Adjutant.Assist;

/// <summary>
/// The assistant in a Telegram chat, so that a phone is enough to ask, to order and to answer an agent's request. Adjutant
/// asks Telegram for messages and keeps one request open, which needs no public address and next to no work. It obeys one
/// person per bot: whoever opened the chat with the code that a signed-in person was shown.
/// </summary>
public sealed partial class Telegram(Control c) : IDisposable
{
    /// <summary>Marks actions that came through a chat, in <see cref="Actor.TokenId"/>.</summary>
    public const string Via = "telegram";

    /// <summary>Their answer is a credential, and a chat keeps everything on somebody else's servers.</summary>
    public static readonly HashSet<string> Secretive = ["node.join", "database.url", "token.create"];

    public static readonly string Api = (Environment.GetEnvironmentVariable("ADJ_TELEGRAM_URL") ?? "https://api.telegram.org").TrimEnd('/');
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(75) };
    private static readonly TimeSpan TooOld = TimeSpan.FromMinutes(5), ButtonLife = TimeSpan.FromMinutes(30);
    /// <summary>A long backup must not keep the button that refuses an agent from working.</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    [GeneratedRegex(@"^\d{5,20}:[A-Za-z0-9_-]{30,64}$")] private static partial Regex BotToken();
    public static bool IsBotToken(string s) => BotToken().IsMatch(s);

    private readonly Lock _gate = new();
    private readonly Dictionary<string, CancellationTokenSource> _listening = [];
    private CancellationTokenSource? _pairing;

    private sealed class Failed(int status, string why) : Exception(why) { public int Status => status; }

    // ── Pairing ─────────────────────────────────────────────────────────────

    public async Task<Reply> Pair(string token, NotifyChannel wish, string owner, CancellationToken ct)
    {
        if (c.Store.Settings.Channels.Any(x => x.Listen && c.Vault.Unseal(x.Target).StartsWith(token + "/", StringComparison.Ordinal))) throw new Refusal("This bot is already connected. Remove it first to connect it to somebody else.", 409);
        string bot;
        try { bot = (await Call(token, "getMe", [], ct))!["username"]!.GetValue<string>(); await Updates(token, 0, ct, 0); }
        catch (Failed e) when (e.Status is 401 or 404) { throw new Refusal("Telegram does not know this bot token."); }
        catch (Failed e) when (e.Status == 409) { throw new Refusal("Something else already answers for this bot. Make a new one with /newbot, just for Adjutant.", 409); }
        catch (Exception e) when (e is Failed or HttpRequestException) { throw new Refusal($"Telegram could not be asked: {e.Message}", 502); }
        var code = Secrets.Token(12);
        var stop = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        lock (_gate) { _pairing?.Cancel(); _pairing = stop; }
        _ = Task.Run(() => Await(token, code, wish, owner, stop));
        var link = $"https://t.me/{bot}?start={code}";
        return new Reply($"Open {link} and press Start. The code works once, for ten minutes, and whoever uses it can give orders.", new JsonObject { ["link"] = link, ["bot"] = bot }, $"Started connecting the Telegram bot {bot}.");
    }

    private async Task Await(string token, string code, NotifyChannel wish, string owner, CancellationTokenSource stop)
    {
        long offset = 0;
        try
        {
            while (true)
            {
                foreach (var u in await Updates(token, offset, stop.Token))
                {
                    offset = u!["update_id"]!.GetValue<long>() + 1;
                    if (u["message"] is not { } m || m["chat"]?["type"]?.ToString() != "private" || m["text"]?.ToString().Trim() != "/start " + code) continue;
                    var chat = m["chat"]!["id"]!.GetValue<long>();
                    var ch = wish with { Target = c.Vault.Seal($"{token}/{chat}"), Listen = true, Owner = owner };
                    c.Store.SetValue("telegram:" + ch.Id, offset.ToString());
                    c.Store.Save(c.Store.Settings with { Channels = [.. c.Store.Settings.Channels, ch] });
                    c.Say(new Actor(ActorKind.Human, owner), "channel.add", null, "Connected a Telegram chat. It can give orders.");
                    Sync();
                    await Send(token, chat, "I'm listening. Tell me what you want in plain words, for example <i>status</i>, <i>restart api</i> or <i>why did the last release fail</i>.", null, CancellationToken.None);
                    return;
                }
            }
        }
        catch (OperationCanceledException) { /* ten minutes passed, or somebody started again */ }
        catch (Exception e) { Log.Warn("telegram", $"pairing: {e.Message}"); }
        finally { lock (_gate) if (_pairing == stop) _pairing = null; stop.Dispose(); }
    }

    // ── Listening ───────────────────────────────────────────────────────────

    /// <summary>Listens to exactly the chats that are in the settings.</summary>
    public void Sync()
    {
        lock (_gate)
        {
            var wanted = c.Store.Settings.Channels.Where(x => x is { Type: "telegram", Listen: true }).ToDictionary(x => x.Id);
            foreach (var (id, stop) in _listening.Where(x => !wanted.ContainsKey(x.Key)).ToList()) { stop.Cancel(); _listening.Remove(id); }
            foreach (var ch in wanted.Values.Where(x => !_listening.ContainsKey(x.Id))) { var stop = _listening[ch.Id] = new CancellationTokenSource(); _ = Task.Run(() => Listen(ch, stop.Token)); }
        }
    }

    private async Task Listen(NotifyChannel ch, CancellationToken ct)
    {
        var target = c.Vault.Unseal(ch.Target).Split('/', 2);
        var chat = new Chat(ch, target[0], long.Parse(target[1]));
        var offset = long.TryParse(c.Store.GetValue("telegram:" + ch.Id), out var o) ? o : 0;
        var wait = TimeSpan.Zero;
        // One at a time and in order: "set A=1 on api" and then "restart api" must not overtake each other.
        var inbox = Channel.CreateUnbounded<JsonNode>();
        _ = Task.Run(async () => { try { await foreach (var u in inbox.Reader.ReadAllAsync(ct)) await Task.WhenAny(Handle(chat, u, ct), Task.Delay(Patience, ct)); } catch (OperationCanceledException) { } }, CancellationToken.None);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var updates = await Updates(chat.Token, offset, ct);
                wait = TimeSpan.Zero;
                foreach (var u in updates)
                {
                    offset = u!["update_id"]!.GetValue<long>() + 1;
                    // Remembered before acting: an order may get lost in a crash, but it never runs twice.
                    c.Store.SetValue("telegram:" + ch.Id, offset.ToString());
                    inbox.Writer.TryWrite(u);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception e)
            {
                if (wait == TimeSpan.Zero) Log.Warn("telegram", e.Message);
                wait = wait == TimeSpan.Zero ? TimeSpan.FromSeconds(2) : wait * 2 > TimeSpan.FromMinutes(5) ? TimeSpan.FromMinutes(5) : wait * 2;
                try { await Task.Delay(wait, ct); } catch (OperationCanceledException) { return; }
            }
        }
    }

    private sealed class Chat(NotifyChannel channel, string token, long id)
    {
        public NotifyChannel Channel => channel;
        public string Token => token;
        public long Id => id;
        /// <summary>What the buttons under the last answer mean. Older buttons are dead, so a late tap cannot do something forgotten.</summary>
        public ConcurrentDictionary<string, JsonNode> Buttons = [];
        public DateTimeOffset Asked;
        public Actor Actor => new(ActorKind.Human, channel.Owner ?? "owner", Via);
    }

    private async Task Handle(Chat chat, JsonNode update, CancellationToken ct)
    {
        var press = update["callback_query"];
        var from = (press ?? update["message"])?["from"]?["id"]?.GetValue<long>();
        var place = (press?["message"] ?? update["message"])?["chat"]?["id"]?.GetValue<long>();
        if (from != chat.Id || place != chat.Id) return; // anybody can write to a bot
        try
        {
            if (press is not null) { await Pressed(chat, press, ct); return; }
            var m = update["message"]!;
            if (m["forward_origin"] is not null) { await Send(chat.Token, chat.Id, "Somebody else wrote that, so I don't act on it. Tell me in your own words.", null, ct); return; }
            if (m["text"]?.ToString().Trim() is not { Length: > 0 } text) { await Send(chat.Token, chat.Id, "I can only read text here.", null, ct); return; }
            if (DateTimeOffset.FromUnixTimeSeconds(m["date"]!.GetValue<long>()) < DateTimeOffset.UtcNow - TooOld) { await Send(chat.Token, chat.Id, $"I was away when you wrote “{Escape(Text.Clip(text, 80))}”. Say it again if you still want it.", null, ct); return; }
            await Ask(chat, Order(text), ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Refusal e) { await Try(chat, Escape(e.Message)); }
        catch (Exception e) { Log.Error("telegram", "message", e); await Try(chat, "Something broke on my side. The log in the control room says more."); }
    }

    /// <summary>Telegram's commands cannot hold a dash or a space, so /restart_api is how one says "restart api". Anything else is taken literally.</summary>
    public static string Order(string text)
    {
        if (!text.StartsWith('/')) return text;
        var end = text.IndexOf(' ');
        var command = (end < 0 ? text : text[..end]).TrimStart('/').Split('@')[0].Replace('_', ' ');
        return command == "start" ? "status" : command + (end < 0 ? "" : text[end..]); // a start may carry an old pairing code
    }

    private async Task Try(Chat chat, string html) { try { await Send(chat.Token, chat.Id, html, null, CancellationToken.None); } catch (Exception e) { Log.Warn("telegram", e.Message); } }

    private async Task Ask(Chat chat, string text, CancellationToken ct)
    {
        chat.Buttons = [];
        try { await Call(chat.Token, "sendChatAction", new JsonObject { ["chat_id"] = chat.Id, ["action"] = "typing" }, ct); } catch (Failed) { /* only a courtesy */ }
        var a = (await Do(chat, "ask", new JsonObject { ["text"] = text, ["conversation"] = chat.Channel.Id }, ct)).Data!;
        var rows = new JsonArray();
        void Row(string label, string kind, JsonNode means) { var key = Secrets.Token(6); chat.Buttons[key] = means; rows.Add((JsonNode)new JsonArray(Button(label, $"{kind}:{key}"))); }
        if (a["proposal"] is { } p) { Row(p["summary"]!.ToString(), "do", p.DeepClone()); Row("Leave it", "no", new JsonObject()); }
        foreach (var choice in a["choices"] as JsonArray ?? []) Row(choice!.ToString(), "say", choice.DeepClone());
        if (a["go"]?.ToString() is { Length: > 0 } go && c.TrustedUrl() is { } url) rows.Add((JsonNode)new JsonArray(new JsonObject { ["text"] = "Open in the control room", ["url"] = $"{url}/#/{(go == "bridge" ? "" : go)}" }));
        chat.Asked = DateTimeOffset.UtcNow;
        await Send(chat.Token, chat.Id, Page(a["speech"]!.ToString(), a["detail"]?.ToString()), rows, ct);
    }

    private async Task Pressed(Chat chat, JsonNode press, CancellationToken ct)
    {
        var data = (press["data"]?.ToString() ?? "").Split(':', 2);
        var means = data.Length == 2 && chat.Asked > DateTimeOffset.UtcNow - ButtonLife ? chat.Buttons.GetValueOrDefault(data[1]) : null;
        try { await Call(chat.Token, "answerCallbackQuery", new JsonObject { ["callback_query_id"] = press["id"]!.DeepClone() }, ct); } catch (Failed) { /* it only stops the spinner */ }
        // One tap, one answer: the buttons go away before anything runs.
        try { await Call(chat.Token, "editMessageReplyMarkup", new JsonObject { ["chat_id"] = chat.Id, ["message_id"] = press["message"]!["message_id"]!.DeepClone() }, ct); } catch (Failed) { }
        switch (data[0])
        {
            case "allow" or "refuse" when data.Length == 2:
                await Answer(await Do(chat, "approval.decide", new JsonObject { ["id"] = data[1], ["approve"] = data[0] == "allow" }, ct)); break;
            case "seen" when data.Length == 2: await Answer(await Do(chat, "incident.acknowledge", new JsonObject { ["id"] = data[1] }, ct)); break;
            case "why" when data.Length == 2 && c.Store.Incidents.Find(data[1]) is { } i && c.Store.Services.Find(i.Subject) is { } s: await Ask(chat, $"what's wrong with {s.Project}/{s.Name}", ct); break;
            case "do" when means is not null:
                chat.Buttons = [];
                c.Assistant.Forget(chat.Actor, chat.Channel.Id);
                var args = (JsonObject)means["args"]!.DeepClone();
                if (c.Actions.All[means["action"]!.ToString()].Schema["properties"]?["wait"] is not null) args["wait"] = false;
                await Answer(await Do(chat, means["action"]!.ToString(), args, ct)); break;
            case "no" when means is not null: chat.Buttons = []; c.Assistant.Forget(chat.Actor, chat.Channel.Id); await Send(chat.Token, chat.Id, "All right, I left it as it is.", null, ct); break;
            case "say" when means is not null: await Ask(chat, means.ToString(), ct); break;
            default: await Send(chat.Token, chat.Id, "That was a while ago. Ask me again.", null, ct); break;
        }
        Task Answer(Reply r) { var lines = r.Text.Split('\n', 2); return Send(chat.Token, chat.Id, Page(lines[0], lines.Length > 1 ? lines[1] : null), null, ct); }
    }

    private async Task<Reply> Do(Chat chat, string action, JsonObject args, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(args.ToJsonString());
        var work = c.Actions.Invoke(action, doc.RootElement, chat.Actor, null, ct);
        if (await Task.WhenAny(work, Task.Delay(TimeSpan.FromSeconds(4), ct)) != work) await Try(chat, "I'm on it.");
        return await work;
    }

    // ── Messages ────────────────────────────────────────────────────────────

    public static JsonNode Button(string label, string data) => new JsonObject { ["text"] = Text.Clip(label, 60), ["callback_data"] = data };

    /// <summary>An agent's request in full, because nobody should allow what they cannot see. If it does not fit, only refusing is offered.</summary>
    public static (string Text, JsonArray Buttons) For(Approval a, string? panel)
    {
        var exact = JsonNode.Parse(a.Args)!.ToJsonString(new JsonSerializerOptions(J.Wire.Options) { WriteIndented = true });
        var fits = exact.Length <= 2500;
        var row = new JsonArray();
        if (fits) row.Add(Button("Allow", "allow:" + a.Id));
        else if (panel is not null) row.Add((JsonNode)new JsonObject { ["text"] = "Read it in the control room", ["url"] = panel });
        row.Add(Button("Refuse", "refuse:" + a.Id));
        return ($"{Text.Clip(a.Summary, 400)}\n\n{a.Action} {(fits ? exact : "is too long to show here, so allow it only in the control room.")}{(a.Why is null ? "" : $"\n\n{a.By.Name} says: {a.Why}")}", new(row));
    }

    public static JsonArray For(Incident i, bool service)
    {
        var row = new JsonArray();
        if (service) row.Add(Button("Find out why", "why:" + i.Id));
        row.Add(Button("I know", "seen:" + i.Id));
        return new(row);
    }

    public static string Escape(string s) => s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

    /// <summary>A message holds 4096 characters. Of a log, the end matters.</summary>
    public static string Page(string speech, string? detail)
    {
        speech = Text.Clip(speech, 900);
        if (detail is null || detail.Trim().Length == 0) return Escape(speech);
        detail = detail.TrimEnd();
        return $"{Escape(speech)}\n<pre>{Escape(detail.Length > 2800 ? "…" + detail[^2800..] : detail)}</pre>";
    }

    private static async Task Send(string token, long chat, string html, JsonArray? buttons, CancellationToken ct)
    {
        var body = new JsonObject { ["chat_id"] = chat, ["text"] = html, ["parse_mode"] = "HTML", ["link_preview_options"] = new JsonObject { ["is_disabled"] = true } };
        if (buttons is { Count: > 0 }) body["reply_markup"] = new JsonObject { ["inline_keyboard"] = buttons };
        await Call(token, "sendMessage", body, ct);
    }

    private static async Task<JsonArray> Updates(string token, long offset, CancellationToken ct, int seconds = 50) =>
        await Call(token, "getUpdates", new JsonObject { ["offset"] = offset, ["timeout"] = seconds, ["allowed_updates"] = new JsonArray("message", "callback_query") }, ct) as JsonArray ?? [];

    private static async Task<JsonNode?> Call(string token, string method, JsonObject body, CancellationToken ct)
    {
        using var content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var res = await Http.PostAsync($"{Api}/bot{token}/{method}", content, ct);
        JsonNode? o = null;
        try { o = JsonNode.Parse(await res.Content.ReadAsStringAsync(ct)); } catch (JsonException) { /* not Telegram that answered */ }
        if (res.StatusCode == HttpStatusCode.OK && o?["ok"]?.GetValue<bool>() == true) return o["result"];
        throw new Failed((int)res.StatusCode, $"{method} answered {(int)res.StatusCode}{(o?["description"] is { } d ? $": {d}" : "")}");
    }

    public void Dispose()
    {
        lock (_gate) { _pairing?.Cancel(); foreach (var s in _listening.Values) s.Cancel(); _listening.Clear(); }
    }
}
