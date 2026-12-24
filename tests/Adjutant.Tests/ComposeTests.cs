using System.Text.Json.Nodes;

namespace Adjutant.Tests;

public class ComposeTests
{
    private static readonly Vault Vault = new(new byte[32]);

    private static JsonObject Render(string yaml, string stack = "stack", int? port = null)
    {
        var import = ComposeImporter.Import(yaml, stack, "example.test", port, Vault);
        return (JsonObject)JsonNode.Parse(ComposeRenderer.Render(new Service { Id = "svc_t", Project = "main", Name = stack, Kind = ServiceKind.Compose, Source = new Source { Type = SourceType.Compose, Compose = yaml }, Env = import.Env }, "dep_t", Vault))!;
    }

    [Fact]
    public void Every_template_of_the_catalogue_renders()
    {
        Assert.True(Templates.All.Count >= 340, $"only {Templates.All.Count}");
        var bad = new List<string>();
        foreach (var t in Templates.All.Values)
        {
            try
            {
                var import = ComposeImporter.Import(t.Compose, t.Id, "example.test", t.Port, Vault);
                var root = Render(t.Compose, t.Id, t.Port);
                var compose = (JsonObject)root["compose"]!;
                var services = (JsonObject)compose["services"]!;
                if (services.Count == 0) bad.Add($"{t.Id}: no services");
                foreach (var (name, svc) in services)
                {
                    if (svc!["labels"]?["adj.svc"]?.ToString() != "svc_t") bad.Add($"{t.Id}/{name}: not labelled");
                    if (svc["container_name"] is not null) bad.Add($"{t.Id}/{name}: fixed container name");
                    if (svc["image"] is null && svc["build"] is null) bad.Add($"{t.Id}/{name}: no image");
                }
                foreach (var kind in new[] { "volumes", "networks" })
                    foreach (var (_, svc) in services)
                        foreach (var v in svc![kind] as JsonArray ?? [])
                        {
                            var n = v is JsonObject o ? (o["type"]?.ToString() is null or "volume" ? o["source"]?.ToString() : null) : kind == "networks" ? v!.ToString() : v!.ToString().Split(':') is { Length: > 1 } p && char.IsAsciiLetterOrDigit(p[0][0]) ? p[0] : null;
                            if (n is not null and not "default" && !n.Contains('$') && (compose[kind] as JsonObject)?.ContainsKey(n) != true) bad.Add($"{t.Id}: {kind} {n} is not declared");
                        }
                foreach (var e in import.Env) if (Vault.Unseal(e.Value).Contains("SERVICE_PASSWORD")) bad.Add($"{t.Id}: {e.Key} was left unfilled");
                if (import.Domains.Any(d => d.ComposeService is null || !services.ContainsKey(d.ComposeService))) bad.Add($"{t.Id}: a domain without a service");
            }
            catch (Exception e) { bad.Add($"{t.Id}: {e.GetType().Name} {e.Message}"); }
        }
        Assert.Empty(bad);
    }

    [Fact]
    public void Generated_passwords_are_shared_sealed_and_stable()
    {
        const string yaml = "services:\n  app:\n    image: app\n    environment:\n      - DB=postgres://u:${SERVICE_PASSWORD_DB}@db\n      - SERVICE_URL_APP_3000\n  db:\n    image: postgres\n    environment:\n      POSTGRES_PASSWORD: $SERVICE_PASSWORD_DB\n";
        var a = ComposeImporter.Import(yaml, "shop", "example.test", null, Vault);
        var pw = a.Env.Single(e => e.Key == "SERVICE_PASSWORD_DB");
        Assert.True(pw.Secret); Assert.True(Vault.IsSealed(pw.Value));
        var again = ComposeImporter.Import(yaml, "shop", "example.test", null, Vault, a.Env);
        Assert.Equal(pw.Value, again.Env.Single(e => e.Key == "SERVICE_PASSWORD_DB").Value);
        var d = Assert.Single(a.Domains);
        Assert.Equal(("app-shop.example.test", 3000, "app"), (d.Host, d.Port, d.ComposeService));
    }

    [Fact]
    public void Side_files_and_folders_live_inside_the_stack()
    {
        var r = Render("services:\n  a:\n    image: a\n    volumes:\n      - ./conf:/etc/conf\n      - type: bind\n        source: ./x/config.yml\n        target: /c.yml\n        content: |\n          hello: 1\n      - data:/data\n");
        Assert.Equal("hello: 1\n", r["files"]!["files/x~config.yml"]!.ToString());
        Assert.Contains("files/conf", ((JsonObject)r["files"]!).Select(f => f.Key));
        Assert.True(((JsonObject)r["compose"]!["volumes"]!).ContainsKey("data"));
    }

    [Theory]
    [InlineData("")] [InlineData("just text")] [InlineData("services:\n")] [InlineData("services:\n  a: 5\n")] [InlineData("services: [\n")]
    public void Nonsense_is_refused_in_words(string yaml) => Assert.Throws<Refusal>(() => ComposeImporter.Import(yaml, "s", "example.test", null, Vault));

    [Theory]
    [InlineData("services: { web: { image: a, ports: ['8080:80'] }, db: { image: b } }", "web", 80)]
    [InlineData("services: { web: { image: a, ports: ['127.0.0.1:8080:3000/tcp'] }, db: { image: b, expose: [5432] } }", "web", 3000)]
    [InlineData("services: { db: { image: b }, api: { image: a, expose: ['4000'] } }", "api", 4000)]
    public void An_address_goes_to_the_container_with_a_port(string yaml, string container, int port) => Assert.Equal((container, port), ComposeImporter.Front(yaml, "x.test"));

    [Theory]
    [InlineData("services: { web: { image: a } }", "names a port")]
    [InlineData("services: { a: { image: a, ports: ['80'] }, b: { image: b, ports: ['81'] } }", "a (80), b (81)")]
    public void An_address_that_could_mean_anything_is_asked_about(string yaml, string says) => Assert.Contains(says, Assert.Throws<Refusal>(() => ComposeImporter.Front(yaml, "x.test")).Message);

    [Fact]
    public void It_knows_what_a_stack_keeps()
    {
        var s = new Service { Id = "svc_1", Project = "p", Name = "s", Kind = ServiceKind.Compose, WebhookSecret = "", Source = new Source { Type = SourceType.Compose, Compose = """
            services:
              app:
                image: a
                volumes: [ "data:/data", "./uploads/big:/up", "/etc/localtime:/etc/localtime:ro", { type: bind, source: ./app.conf, target: /app.conf, content: "x = 1" }, theirs:/theirs ]
            volumes: { theirs: { external: true } }
            """ } };
        Assert.Equal(["./uploads/big", "data"], ComposeRenderer.KeepsOf(s, Vault).Order());
        Assert.False(s.KeepsData);
        Assert.True((s with { Source = s.Source with { Keeps = ["data"] } }).KeepsData);
    }
}
