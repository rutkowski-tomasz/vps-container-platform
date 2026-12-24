using System.Text.Json.Nodes;
using Adjutant.Assist;

namespace Adjutant.Tests;

public class FuzzyTests
{
    private static string Find(string text, params string[] names) => string.Join(',', Fuzzy.Find(text, names.Select(n => (n, n, (string?)("main/" + n)))));

    [Theory]
    [InlineData("restart the api gateway", "api-gateway")]
    [InlineData("api gate way", "api-gateway")]
    [InlineData("api-gatway please", "api-gateway")]
    [InlineData("restart main/api", "api")]
    [InlineData("the api", "api")]
    [InlineData("shop api", "shop-api")]
    [InlineData("nothing here", "")]
    [InlineData("the app", "")] // three letters are too few to guess from
    public void Finds_names_in_speech(string text, string name) => Assert.Equal(name, Find(text, "api", "shop-api", "api-gateway", "web"));
}

/// <summary>What people say, and exactly which call it becomes.</summary>
public class AssistantTests : IAsyncLifetime
{
    private readonly TestFleet _f = new("atlas", "borealis");

    public ValueTask InitializeAsync()
    {
        foreach (var n in new[] { "whoami", "api-gateway", "checkout" }) _f.Running(n, "atlas");
        _f.Running("db", s => s with { Kind = ServiceKind.Database, Engine = "postgres", Volumes = [new Volume("data", "/var/lib/postgresql/data")] }, "borealis");
        var s = _f.C.Store.Services.Get("svc_maincheckout");
        _f.C.Store.Deployments.Put(_f.C.Store.Deployments.Get("dep_checkout") with { Id = "dep_checkout2", Number = 2, Image = "checkout:2" });
        _f.C.Store.Services.Edit(s.Id, x => x with { ActiveDeployment = "dep_checkout2" });
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync() => _f.DisposeAsync();

    private Task<Answer> Ask(string text, string? talk = null) => _f.C.Assistant.Ask(new Call(_f.C, TestFleet.Ada, null, CancellationToken.None), text, talk);

    [Theory]
    // Releasing
    [InlineData("deploy checkout", "service.deploy", "service=main/checkout")]
    [InlineData("Hey Adjutant, please redeploy the api gateway.", "service.deploy", "service=main/api-gateway")]
    [InlineData("could you ship checkout from branch feature/x", "service.deploy", "service=main/checkout ref=feature/x")]
    [InlineData("deploy the develop branch of checkout", "service.deploy", "service=main/checkout ref=develop")]
    [InlineData("roll back checkout", "service.rollback", "service=main/checkout")]
    [InlineData("revert checkout to release 1", "service.rollback", "service=main/checkout release=1")]
    [InlineData("rollback checkout to #1", "service.rollback", "service=main/checkout release=1")]
    [InlineData("deploy https://github.com/acme/Shop.git", "service.create", "name=shop repo=https://github.com/acme/Shop.git")]
    [InlineData("deploy https://github.com/acme/shop as storefront", "service.create", "name=storefront repo=https://github.com/acme/shop")]
    [InlineData("run the image nginx:alpine as front", "service.create", "name=front image=nginx:alpine")]
    [InlineData("run docker image ghcr.io/acme/tool:2", "service.create", "name=tool image=ghcr.io/acme/tool:2")]
    // Running
    [InlineData("restart whoami", "service.restart", "service=main/whoami")]
    [InlineData("bounce the api gatway", "service.restart", "service=main/api-gateway")]
    [InlineData("stop whoami now", "service.stop", "service=main/whoami")]
    [InlineData("turn off checkout", "service.stop", "service=main/checkout")]
    [InlineData("start whoami", "service.start", "service=main/whoami")]
    [InlineData("wake up checkout", "service.start", "service=main/checkout")]
    // Sizing
    [InlineData("scale checkout to 3", "service.scale", "service=main/checkout replicas=3")]
    [InlineData("run two copies of whoami", "service.scale", "service=main/whoami replicas=2")]
    [InlineData("give checkout 1 gb", "service.update", "service=main/checkout memoryMb=1024")]
    [InlineData("checkout needs 1.5 gb of memory", "service.update", "service=main/checkout memoryMb=1536")]
    [InlineData("set checkout to 768 mb", "service.update", "service=main/checkout memoryMb=768")]
    [InlineData("let whoami sleep after 30 minutes", "service.update", "service=main/whoami sleepAfterMinutes=30")]
    [InlineData("put whoami to sleep when idle", "service.update", "service=main/whoami sleepAfterMinutes=15")]
    [InlineData("keep whoami awake", "service.update", "service=main/whoami sleepAfterMinutes=0")]
    [InlineData("never let checkout sleep", "service.update", "service=main/checkout sleepAfterMinutes=0")]
    [InlineData("set LOG_LEVEL=Debug on checkout", "service.update", "service=main/checkout env={\"LOG_LEVEL\":\"Debug\"}")]
    [InlineData("set log_level to debug for checkout", "service.update", "service=main/checkout env={\"LOG_LEVEL\":\"debug\"}")]
    // Data
    [InlineData("I need a postgres database", "database.create", "engine=postgres name=db2 project=main")]
    [InlineData("add a redis cache to the project shop", "database.create", "engine=redis name=cache project=shop")]
    [InlineData("create a mongo called events", "database.create", "engine=mongodb name=events project=main")]
    [InlineData("spin up mysql", "database.create", "engine=mysql name=db2 project=main")]
    [InlineData("back up db", "backup.run", "service=main/db")]
    // Addresses, servers, apps
    [InlineData("point shop.example.com at checkout", "domain.add", "service=main/checkout host=shop.example.com")]
    [InlineData("connect *.example.com to the api gateway", "domain.add", "service=main/api-gateway host=*.example.com")]
    [InlineData("move whoami to borealis", "service.move", "service=main/whoami node=borealis")]
    [InlineData("install uptime kuma", "template.deploy", "template=uptime-kuma project=main")]
    [InlineData("set up vaultwarden in the project family", "template.deploy", "template=vaultwarden project=family")]
    [InlineData("i want you to install n8n", "template.deploy", "template=n8n project=main")]
    public async Task Does(string said, string action, string args)
    {
        var a = await Ask(said);
        Assert.Null(a.Proposal);
        Assert.True(a.Did.Count == 1, a.Speech);
        var did = a.Did[0];
        Assert.Equal(action, did[..did.IndexOf(' ')]);
        Assert.Equal(args, Plain((JsonObject)JsonNode.Parse(did[did.IndexOf(' ')..])!));
    }

    [Theory]
    [InlineData("delete whoami", "service.delete", "service=main/whoami", "Delete whoami")]
    [InlineData("remove the api gateway", "service.delete", "service=main/api-gateway", "Delete api-gateway")]
    [InlineData("run `ls -la /App` in whoami", "service.exec", "service=main/whoami command=ls -la /App", "Run “ls -la /App” inside whoami")]
    [InlineData("restore db", "backup.restore", "service=main/db", "Restore the latest backup of db")]
    [InlineData("drain atlas", "node.drain", "node=atlas", "Move everything off atlas")]
    [InlineData("remove the server borealis", "node.remove", "node=borealis", "Remove borealis from the fleet")]
    [InlineData("order a cax11 in fsn1", "node.provision", "type=cax11 region=fsn1", "Order a cax11 in fsn1")]
    public async Task Asks_first(string said, string action, string args, string label)
    {
        var a = await Ask(said);
        Assert.NotNull(a.Proposal);
        Assert.Empty(a.Did);
        Assert.Equal((action, args, label), (a.Proposal!.Action, Plain(a.Proposal.Args), a.Proposal.Summary));
        Assert.EndsWith("?", a.Speech.Split(' ', 200).First(w => w.EndsWith('?')));
    }

    [Theory]
    [InlineData("status", "bridge")] [InlineData("what's up", "bridge")] [InlineData("is everything ok?", "bridge")]
    [InlineData("show me the costs", "costs")] [InlineData("what does this cost", "costs")] [InlineData("how can I save money", "costs")]
    [InlineData("open settings", "settings")] [InlineData("show the activity", "activity")] [InlineData("open the catalogue", "new")]
    [InlineData("show checkout", "service/svc_maincheckout")] [InlineData("open borealis", "node/node_borealis")]
    [InlineData("checkout", "service/svc_maincheckout")] [InlineData("what's wrong with checkout", "service/svc_maincheckout")] [InlineData("how is the api gateway", "service/svc_mainapi-gateway")]
    [InlineData("add a server", "bridge")]
    public async Task Goes(string said, string go) { var a = await Ask(said); Assert.StartsWith(go, a.Go ?? "(nowhere) " + a.Speech); Assert.DoesNotContain(a.Did, d => !d.StartsWith("node.join")); }

    [Theory]
    [InlineData("make me a sandwich")] [InlineData("delete")] [InlineData("restart the flux capacitor")] [InlineData("move whoami to the moon")] [InlineData("🙂")]
    public async Task Does_nothing_it_did_not_understand(string said) { var a = await Ask(said); Assert.Empty(a.Did); Assert.Null(a.Proposal); Assert.NotEmpty(a.Speech); }

    [Fact]
    public async Task Yes_carries_out_the_question_once_and_no_drops_it()
    {
        var a = await Ask("delete whoami");
        Assert.NotNull(_f.C.Store.Services.Find("svc_mainwhoami"));
        await Ask("no", a.Conversation);
        Assert.DoesNotContain("Deleted", (await Ask("yes", a.Conversation)).Speech);
        Assert.NotNull(_f.C.Store.Services.Find("svc_mainwhoami"));
        await Ask("delete whoami", a.Conversation);
        Assert.StartsWith("service.delete", Assert.Single((await Ask("yes", a.Conversation)).Did));
        Assert.Null(_f.C.Store.Services.Find("svc_mainwhoami"));
    }

    [Fact]
    public async Task A_yes_in_another_conversation_means_nothing()
    {
        await Ask("delete whoami", "one");
        await Ask("yes", "two");
        Assert.NotNull(_f.C.Store.Services.Find("svc_mainwhoami"));
    }

    [Fact]
    public async Task It_refers_to_the_last_service()
    {
        var a = await Ask("show checkout");
        Assert.Contains("main/checkout", Assert.Single((await Ask("restart it", a.Conversation)).Did));
        Assert.Contains("main/checkout", Assert.Single((await Ask("scale it to 2", a.Conversation)).Did));
    }

    [Fact]
    public async Task An_agent_limited_to_a_project_cannot_reach_others_by_talking()
    {
        var token = _f.C.Store.Tokens.Put(new ApiToken { Id = "tok_1", Name = "bot", Hash = "x", Scope = Risk.Destructive, Project = "other", CreatedAt = DateTimeOffset.UtcNow });
        var a = await _f.C.Assistant.Ask(new Call(_f.C, new Actor(ActorKind.Agent, "bot", token.Id), token, CancellationToken.None), "restart whoami", null);
        Assert.Empty(a.Did);
    }

    private static string Plain(JsonObject o) => string.Join(' ', o.Where(k => k.Key != "wait").Select(k => $"{k.Key}={k.Value}")).Replace("\r", "").Replace("\n", "").Replace("  ", "").Replace(": ", ":");
}

public class McpTests
{
    private const string V = "2026-07-28";
    private static readonly ApiToken Reader = new() { Id = "tok_r", Name = "bot", Hash = "x", Scope = Risk.Read, CreatedAt = DateTimeOffset.UtcNow };

    private static async Task<Mcp.Outcome> Send(string body, Dictionary<string, string>? headers)
    {
        await using var f = new TestFleet("a");
        return await new Mcp(() => f.C.Assistant.Tools).Handle(JsonNode.Parse(body), headers is null ? null : h => headers.GetValueOrDefault(h), new Actor(ActorKind.Agent, "bot", Reader.Id), Reader, CancellationToken.None);
    }

    private static string Modern(string method, string extra = "") => $$$"""{"jsonrpc":"2.0","id":1,"method":"{{{method}}}","params":{"_meta":{"io.modelcontextprotocol/protocolVersion":"{{{V}}}"}{{{extra}}}}}""";

    [Theory]
    [InlineData(V, "tools/call", "service_list", 200)]
    [InlineData(V, "tools/call", "=?base64?c2VydmljZV9saXN0?=", 200)]
    [InlineData(V, "tools/call", "service_delete", 400)]
    [InlineData(V, "tools/list", "service_list", 400)]
    [InlineData("2025-06-18", "tools/call", "service_list", 400)]
    [InlineData(null, "tools/call", "service_list", 400)]
    [InlineData(V, null, "service_list", 400)]
    [InlineData(V, "tools/call", null, 400)]
    [InlineData(V, "tools/call", "=?base64?!!?=", 400)]
    public async Task Headers_must_say_what_the_body_says(string? version, string? method, string? name, int status)
    {
        var h = new Dictionary<string, string>();
        if (version is not null) h["MCP-Protocol-Version"] = version;
        if (method is not null) h["Mcp-Method"] = method;
        if (name is not null) h["Mcp-Name"] = name;
        var r = await Send(Modern("tools/call", ",\"name\":\"service_list\",\"arguments\":{}"), h);
        Assert.Equal(status, r.Status);
        if (status == 400) Assert.Equal(-32020, r.Body!["error"]!["code"]!.GetValue<int>());
    }

    [Fact]
    public async Task Speaks_both_eras()
    {
        var old = await Send("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18"}}""", []);
        Assert.Equal("2025-06-18", old.Body!["result"]!["protocolVersion"]!.ToString());
        var unknown = await Send("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"1999-01-01"}}""", []);
        Assert.Equal("2025-11-25", unknown.Body!["result"]!["protocolVersion"]!.ToString());
        var now = await Send(Modern("tools/list"), new() { ["MCP-Protocol-Version"] = V, ["Mcp-Method"] = "tools/list" });
        Assert.Equal("complete", now.Body!["result"]!["resultType"]!.ToString());
        Assert.NotEmpty((JsonArray)now.Body!["result"]!["tools"]!);
        var future = await Send(Modern("tools/list").Replace(V, "2031-01-01"), []);
        Assert.Equal((400, -32022), (future.Status, future.Body!["error"]!["code"]!.GetValue<int>()));
    }

    [Theory]
    [InlineData("[]", 400)] [InlineData("""{"jsonrpc":"2.0","id":1}""", 400)] [InlineData("""{"jsonrpc":"2.0","id":1,"method":5}""", 400)]
    [InlineData("""{"jsonrpc":"2.0","method":"notifications/initialized"}""", 202)] [InlineData("""{"jsonrpc":"2.0","id":1,"method":"nope"}""", 200)]
    public async Task Odd_messages(string body, int status) => Assert.Equal(status, (await Send(body, null)).Status);
}
