using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Adjutant.Assist;
using Adjutant.Server;
using Microsoft.AspNetCore.Http.Features;

namespace Adjutant;

/// <summary>Everything the control plane answers over HTTP. One switch instead of a router: small, and there is nothing to discover at startup.</summary>
public sealed class Panel(Control c)
{
    private readonly Auth _auth = new(c);
    private readonly Hooks _hooks = new(c);
    private readonly NodeLink _nodes = new(c);
    private readonly Mcp _mcp = new(() => c.Assistant.Tools);

    public Auth Auth => _auth;

    public async Task Handle(HttpContext ctx)
    {
        var path = ctx.Request.Path.Value ?? "/";
        try
        {
            if (path.StartsWith("/api", StringComparison.Ordinal)) await Api(ctx, path);
            else if (path.StartsWith("/agent/", StringComparison.Ordinal)) await Agent(ctx, path);
            else if (path.StartsWith("/hooks/", StringComparison.Ordinal)) await Hook(ctx, path[7..]);
            else if (path.StartsWith("/join/", StringComparison.Ordinal)) await Join(ctx, path[6..]);
            else if (path == "/mcp") await ModelContext(ctx);
            else if (path == "/healthz") await ctx.Response.WriteAsync("ok");
            else if (path == "/llms.txt") { ctx.Response.ContentType = "text/plain; charset=utf-8"; await ctx.Response.WriteAsync(LlmsText()); }
            else if (path == "/openapi.json") await Json(ctx, OpenApi());
            else if (HttpMethods.IsGet(ctx.Request.Method) || HttpMethods.IsHead(ctx.Request.Method)) await Assets.Serve(ctx);
            else throw new Refusal("Nothing here.", 404);
        }
        catch (Refusal e) { await Fail(ctx, e.Status, e.Message); }
        catch (BadHttpRequestException e) { await Fail(ctx, e.StatusCode, e.Message); }
        catch (JsonException) { await Fail(ctx, 400, "The body is not valid JSON."); }
        catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested) { }
        catch (Exception e) { Log.Error("http", path.StartsWith("/join/", StringComparison.Ordinal) || path.StartsWith("/hooks/", StringComparison.Ordinal) ? path[..6] + "…" : path, e); /* the rest of those opens doors */ await Fail(ctx, 500, "Something broke inside Adjutant. Its log has the details."); }
    }

    private static async Task Fail(HttpContext ctx, int status, string message)
    {
        if (ctx.Response.HasStarted) return;
        ctx.Response.StatusCode = status;
        if (WantsText(ctx)) { ctx.Response.ContentType = "text/plain; charset=utf-8"; await ctx.Response.WriteAsync(message); }
        else await Json(ctx, new JsonObject { ["error"] = message }, status);
    }

    private static bool WantsText(HttpContext ctx) => ctx.Request.Headers.Accept.ToString().StartsWith("text/plain", StringComparison.Ordinal);

    private static async Task Json(HttpContext ctx, JsonNode node, int status = 200)
    {
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/json";
        ctx.Response.Headers.CacheControl = "no-store";
        ctx.Response.Headers.XContentTypeOptions = "nosniff";
        await using var w = new Utf8JsonWriter(ctx.Response.BodyWriter, new JsonWriterOptions { Encoder = J.Wire.Options.Encoder });
        node.WriteTo(w, J.Wire.Options);
    }

    private static void Limit(HttpContext ctx, long bytes) { if (ctx.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } f) f.MaxRequestBodySize = bytes; }

    private static async Task<JsonObject> Body(HttpContext ctx, long max = 1 << 20)
    {
        Limit(ctx, max);
        // Forms on other sites can post text/plain but not JSON.
        if (ctx.Request.ContentType?.StartsWith("application/json", StringComparison.OrdinalIgnoreCase) != true) throw new Refusal("Send JSON with Content-Type: application/json.", 415);
        return await JsonNode.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted) as JsonObject ?? [];
    }

    private Call Who(HttpContext ctx) => _auth.Identify(ctx) ?? throw new Refusal(_auth.NeedsSetup ? "Finish the setup first." : "Sign in, or send Authorization: Bearer <token>.", 401);

    // ── /api ────────────────────────────────────────────────────────────────

    private async Task Api(HttpContext ctx, string path)
    {
        var get = HttpMethods.IsGet(ctx.Request.Method);
        switch (path)
        {
            case "/api" when get: Who(ctx); await Json(ctx, Catalogue()); return;
            case "/api/auth/state" when get: await Json(ctx, _auth.State(ctx)); return;
            case "/api/auth/setup": await Json(ctx, _auth.Setup(ctx, await Body(ctx))); return;
            case "/api/auth/login": await Json(ctx, _auth.Login(ctx, await Body(ctx))); return;
            case "/api/auth/password": await Json(ctx, _auth.ChangePassword(ctx, await Body(ctx))); return;
            case "/api/auth/two-step": await Json(ctx, _auth.TwoStep(ctx, await Body(ctx))); return;
            case "/api/auth/logout": await Body(ctx); _auth.Logout(ctx); await Json(ctx, new JsonObject()); return;
            case "/api/auth/reset": await Json(ctx, Reset(Who(ctx), await Body(ctx))); return;
            case "/api/upload": await Upload(ctx); return;
            case "/api/live":
                var call = Who(ctx);
                if (!ctx.WebSockets.IsWebSocketRequest) throw new Refusal("Open this address as a WebSocket.", 426);
                using (var ws = await ctx.WebSockets.AcceptWebSocketAsync()) await c.Live.Serve(ws, call);
                return;
        }
        if (get || !path.StartsWith("/api/", StringComparison.Ordinal)) throw new Refusal("Actions are called with POST /api/{action}. GET /api lists them.", 405);
        var who = Who(ctx);
        var args = await Body(ctx, 8 << 20);
        using var doc = JsonDocument.Parse(args.ToJsonString());
        var patience = double.TryParse(ctx.Request.Query["patience"], System.Globalization.CultureInfo.InvariantCulture, out var s) ? TimeSpan.FromSeconds(Math.Clamp(s, 0, 600)) : TimeSpan.Zero;
        var reply = await c.Actions.Invoke(path[5..], doc.RootElement, who.Actor, who.Token, ctx.RequestAborted, patience, ctx.Request.Query["why"]);
        var status = reply.Failed ? 422 : reply.Data is JsonObject d && d["pending"]?.GetValueKind() == JsonValueKind.True ? 202 : 200;
        if (WantsText(ctx)) { ctx.Response.StatusCode = status; ctx.Response.ContentType = "text/plain; charset=utf-8"; await ctx.Response.WriteAsync(reply.Text); return; }
        var o = new JsonObject { [reply.Failed ? "error" : "text"] = reply.Text };
        if (reply.Data is not null) o["data"] = reply.Data.Parent is null ? reply.Data : reply.Data.DeepClone();
        await Json(ctx, o, status);
    }

    /// <summary>Forgot the password? Root on the server can always set a new one.</summary>
    private JsonObject Reset(Call who, JsonObject body)
    {
        if (who.Token?.Id != "tok_local") throw new Refusal("Only root on the server can do this: sudo adj reset-password", 403);
        var password = body["password"]?.GetValue<string>() ?? "";
        if (password.Length < 10) throw new Refusal("Use at least 10 characters.");
        var user = c.Store.Users.All.FirstOrDefault() ?? throw new Refusal("There is no owner yet. Run: sudo adj setup-link", 409);
        c.Store.Users.Put(user with { PasswordHash = Secrets.HashPassword(password), TotpSecret = null, RecoveryCodes = [] }); // whoever lost the phone comes this way too
        c.Store.DropSessionsOf(user.Id);
        return new JsonObject { ["user"] = user.Name };
    }

    private async Task Upload(HttpContext ctx)
    {
        var who = Who(ctx);
        if (who.Token is { Scope: Risk.Read }) throw new Refusal("This token may only read.", 403);
        if (!HttpMethods.IsPut(ctx.Request.Method)) throw new Refusal("PUT a .tar.gz here.", 405);
        Limit(ctx, 1L << 30);
        var id = Ids.New("upload", 16).Replace('_', '-');
        var file = c.Blobs.PathOf(id);
        try { await using var f = File.Create(file); await ctx.Request.Body.CopyToAsync(f, ctx.RequestAborted); }
        catch { File.Delete(file); throw; }
        await Json(ctx, new JsonObject { ["upload"] = id, ["bytes"] = new FileInfo(file).Length });
    }

    private JsonObject Catalogue() => new()
    {
        ["version"] = App.Version, ["guide"] = Toolbox.Guide,
        ["actions"] = new JsonArray([.. c.Actions.All.Values.OrderBy(a => a.Name, StringComparer.Ordinal).Select(a => (JsonNode?)new JsonObject { ["name"] = a.Name, ["risk"] = Text.Enum(a.Risk), ["description"] = a.Description, ["schema"] = a.Schema.DeepClone() })]),
    };

    private JsonObject OpenApi()
    {
        var paths = new JsonObject();
        foreach (var a in c.Actions.All.Values.OrderBy(a => a.Name, StringComparer.Ordinal))
            paths[$"/api/{a.Name}"] = new JsonObject { ["post"] = new JsonObject
            {
                ["operationId"] = a.Name.Replace('.', '_'), ["summary"] = a.Description, ["x-risk"] = Text.Enum(a.Risk),
                ["requestBody"] = new JsonObject { ["required"] = true, ["content"] = new JsonObject { ["application/json"] = new JsonObject { ["schema"] = a.Schema.DeepClone() } } },
                ["responses"] = new JsonObject { ["200"] = new JsonObject { ["description"] = "text for reading, data for programs", ["content"] = new JsonObject { ["application/json"] = new JsonObject { ["schema"] = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject { ["text"] = new JsonObject { ["type"] = "string" }, ["data"] = new JsonObject() } } }, ["text/plain"] = new JsonObject() } }, ["202"] = new JsonObject { ["description"] = "Waiting for a human to approve" } },
            } };
        return new JsonObject
        {
            ["openapi"] = "3.1.0", ["info"] = new JsonObject { ["title"] = "Adjutant", ["version"] = App.Version }, ["servers"] = new JsonArray(new JsonObject { ["url"] = "/" }), ["paths"] = paths,
            ["components"] = new JsonObject { ["securitySchemes"] = new JsonObject { ["token"] = new JsonObject { ["type"] = "http", ["scheme"] = "bearer" } } }, ["security"] = new JsonArray(new JsonObject { ["token"] = new JsonArray() }),
        };
    }

    private string LlmsText()
    {
        var sb = new StringBuilder("# Adjutant\n\n").AppendLine(Toolbox.Guide.Trim()).AppendLine().AppendLine("Call an action with POST /api/{name}, a JSON body and Authorization: Bearer <token>. Accept: text/plain returns the short form. MCP clients connect to /mcp with the same token. Schemas: GET /openapi.json\n");
        foreach (var a in c.Actions.All.Values.OrderBy(a => a.Name, StringComparer.Ordinal)) sb.AppendLine($"- {a.Name} [{Text.Enum(a.Risk)}] {a.Description} ({Actions.Usage(a)})");
        return sb.ToString();
    }

    // ── /mcp ────────────────────────────────────────────────────────────────

    private async Task ModelContext(HttpContext ctx)
    {
        // A web page must not be able to drive this through somebody's browser.
        if (ctx.Request.Headers.Origin.ToString() is { Length: > 0 } origin && (!Uri.TryCreate(origin, UriKind.Absolute, out var o) || !string.Equals(o.Authority, ctx.Request.Host.Value, StringComparison.OrdinalIgnoreCase))) throw new Refusal("Requests from other origins are not accepted.", 403);
        if (!HttpMethods.IsPost(ctx.Request.Method)) { ctx.Response.Headers.Allow = "POST"; ctx.Response.StatusCode = 405; return; }
        var header = ctx.Request.Headers.Authorization.ToString();
        var call = header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? _auth.ByToken(header[7..].Trim(), ctx.RequestAborted) : null;
        if (call is null) { ctx.Response.Headers.WWWAuthenticate = "Bearer realm=\"adjutant\""; throw new Refusal("Send Authorization: Bearer <token>. Create one under Access in the web interface, or with token.create.", 401); }
        Limit(ctx, 8 << 20);
        JsonNode? message;
        try { message = await JsonNode.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted); }
        catch (JsonException) { await Json(ctx, Mcp.Error(null, -32700, "Parse error"), 400); return; }
        var r = await _mcp.Handle(message, h => ctx.Request.Headers[h].FirstOrDefault(), call.Actor, call.Token, ctx.RequestAborted);
        if (r.Body is null) ctx.Response.StatusCode = r.Status;
        else await Json(ctx, r.Body, r.Status);
    }

    // ── /hooks ──────────────────────────────────────────────────────────────

    private async Task Hook(HttpContext ctx, string id)
    {
        if (!HttpMethods.IsPost(ctx.Request.Method)) throw new Refusal("Webhooks are sent with POST.", 405);
        // Strangers can reach this. Nothing they send is kept in memory unless the address exists.
        if (!_hooks.Expects(id)) { ctx.Response.StatusCode = 401; await ctx.Response.WriteAsync(Hooks.Mismatch); return; }
        Limit(ctx, 25 << 20);
        var ms = new MemoryStream();
        await ctx.Request.Body.CopyToAsync(ms, ctx.RequestAborted);
        var (status, text) = _hooks.Receive(id, ctx.Request.Headers, ms.ToArray());
        ctx.Response.StatusCode = status;
        await ctx.Response.WriteAsync(text);
    }

    // ── Joining and nodes ───────────────────────────────────────────────────

    private async Task Join(HttpContext ctx, string rest)
    {
        var parts = rest.Split('/', 2);
        if (!c.Fleet.ValidInvite(parts[0]))
        {
            // The reader is a shell, so speak shell.
            ctx.Response.StatusCode = parts.Length == 2 ? 404 : 200;
            await ctx.Response.WriteAsync("echo 'This invite has expired or was already used. Create a new one in Adjutant.' >&2; exit 1\n");
            return;
        }
        if (parts.Length == 2)
        {
            var file = c.BinaryFor(parts[1] is "adj-arm64" ? "arm64" : "x64") ?? throw new Refusal("There is no binary for this architecture on the control plane.", 404);
            ctx.Response.ContentType = "application/octet-stream";
            await ctx.Response.SendFileAsync(file, ctx.RequestAborted);
            return;
        }
        ctx.Response.ContentType = "text/x-shellscript";
        await ctx.Response.WriteAsync(Install.JoinScript(c.PanelUrl(), parts[0], c.Fleet.Pin, App.PanelFingerprint));
    }

    private async Task Agent(HttpContext ctx, string path)
    {
        if (path == "/agent/enroll")
        {
            var b = await Body(ctx);
            var (node, secret) = c.Fleet.Enroll(b["token"]?.GetValue<string>() ?? "", b["hostname"]?.GetValue<string>() ?? "node");
            c.Say(Actor.System, "joined", node.Name, $"{node.Name} joined the fleet.");
            await Json(ctx, new JsonObject { ["node"] = node.Id, ["name"] = node.Name, ["secret"] = secret });
            return;
        }
        var who = _nodes.Identify(ctx) ?? throw new Refusal("Unknown node.", 401);
        if (path == "/agent/link")
        {
            if (!ctx.WebSockets.IsWebSocketRequest) throw new Refusal("WebSocket only.", 426);
            using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
            await _nodes.Serve(ws, who, ctx.Connection.RemoteIpAddress, ctx.RequestAborted);
            return;
        }
        if (!path.StartsWith("/agent/blob/", StringComparison.Ordinal)) throw new Refusal("Nothing here.", 404);
        var id = path[12..];
        if (HttpMethods.IsGet(ctx.Request.Method))
        {
            var file = id.StartsWith("dist-", StringComparison.Ordinal) ? c.BinaryFor(id[5..]) : _nodes.MayRead(who, id) ? c.Blobs.PathOf(id) : throw new Refusal("Not for this node.", 403);
            if (file is null || !File.Exists(file)) throw new Refusal("No longer stored.", 404);
            ctx.Response.ContentType = "application/octet-stream";
            await ctx.Response.SendFileAsync(file, ctx.RequestAborted);
        }
        else if (HttpMethods.IsPut(ctx.Request.Method))
        {
            if (!_nodes.MayWrite(who, id)) throw new Refusal("Not from this node.", 403);
            Limit(ctx, 64L << 30);
            c.Blobs.NeedRoom(ctx.Request.ContentLength ?? 0);
            var target = c.Blobs.PathOf(id);
            var part = target + ".part";
            try { await using (var f = File.Create(part)) await ctx.Request.Body.CopyToAsync(f, ctx.RequestAborted); File.Move(part, target, true); }
            catch { File.Delete(part); throw; }
            ctx.Response.StatusCode = 204;
        }
    }
}
