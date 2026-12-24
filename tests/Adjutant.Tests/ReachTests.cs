namespace Adjutant.Tests;

public class ReachTests
{
    private static List<string> Of(string service, string rest = "", params (string, string)[] env) =>
        Reach.Of((System.Text.Json.Nodes.JsonObject)Yaml.ToJson($"services:\n  app:\n    image: nginx\n    {service.Replace("\n", "\n    ")}\n{rest}")!, env.ToDictionary(e => e.Item1, e => e.Item2));

    [Theory]
    [InlineData("privileged: true")]
    [InlineData("privileged: ${P}")]
    [InlineData("privileged: \"true\"")]
    [InlineData("volumes: ['/:/host']")]
    [InlineData("volumes: ['/:/host:ro']")]
    [InlineData("volumes: ['/etc/localtime:/etc/localtime']")]
    [InlineData("volumes: ['~/.ssh:/x']")]
    [InlineData("volumes: ['$HOME:/x']")]
    [InlineData("volumes: ['${HOME}:/x']")]
    [InlineData("volumes: ['${HOME}/:/x']")]
    [InlineData("volumes: ['${NOPE:-/}:/x']")]
    [InlineData("volumes: ['${NOPE:+/}:/x']")]
    [InlineData("volumes: ['${NOPE:-${ROOT}}:/x']")]
    [InlineData("volumes: ['${ALL}']")]
    [InlineData("volumes: ['${FROM}:/x']")]
    [InlineData("volumes: ['/var/run/docker.sock:/var/run/docker.sock:ro']")]
    [InlineData("volumes:\n  - type: bind\n    source: /etc\n    target: /x")]
    [InlineData("volumes: ['data/../../x:/x']")]
    [InlineData("volumes_from: ['container:adj-other']")]
    [InlineData("network_mode: host")]
    [InlineData("network_mode: ${N}")]
    [InlineData("network_mode: container:adj-other")]
    [InlineData("pid: host")]
    [InlineData("ipc: host")]
    [InlineData("uts: host")]
    [InlineData("userns_mode: host")]
    [InlineData("cgroup: host")]
    [InlineData("cgroup_parent: /")]
    [InlineData("cap_add: [SYS_ADMIN]")]
    [InlineData("cap_add: [ALL]")]
    [InlineData("cap_add: [cap_sys_module]")]
    [InlineData("security_opt: ['seccomp:unconfined']")]
    [InlineData("devices: ['/dev/sda:/dev/sda']")]
    [InlineData("device_cgroup_rules: ['a *:* rwm']")]
    [InlineData("build: /etc")]
    [InlineData("env_file: /var/lib/adjutant/master.key")]
    [InlineData("extends: { file: /etc/x.yml, service: y }")]
    [InlineData("runtime: runc")]
    [InlineData("gpus: all")]
    [InlineData("use_api_socket: true")]
    [InlineData("provider: { type: anything }")]
    [InlineData("post_start: [{ command: id, privileged: true }]")]
    [InlineData("something_new: 1")]
    public void Settings_that_leave_the_container_are_named(string service) => Assert.NotEmpty(Of(service, "", ("FROM", "/etc"), ("ALL", "/:/x")));

    [Theory]
    [InlineData("volumes: { data: { external: true } }")]
    [InlineData("volumes: { data: { name: svc-other-data } }")]
    [InlineData("volumes: { data: { driver_opts: { type: none, o: bind, device: / } } }")]
    [InlineData("networks: { other: { external: true } }")]
    [InlineData("networks: { other: { name: adj-shop } }")]
    [InlineData("networks: { other: { driver: host } }")]
    [InlineData("networks: { other: { driver: macvlan } }")]
    [InlineData("secrets: { key: { file: /var/lib/adjutant/master.key } }")]
    [InlineData("secrets: { key: { file: ../../master.key } }")]
    [InlineData("secrets: { key: { environment: HOME } }")]
    [InlineData("configs: { c: { file: ~/x } }")]
    [InlineData("include: [/etc/x.yml]")]
    [InlineData("models: { m: { model: x } }")]
    public void So_are_declarations_that_leave_the_stack(string rest) => Assert.NotEmpty(Of("restart: always", rest));

    [Theory]
    [InlineData("volumes: ['data:/data', './conf:/conf:ro', '/anonymous', '/etc/localtime:/etc/localtime:ro']", "volumes: { data: {} }")]
    [InlineData("volumes: ['${WHERE:-./here}:/x', '${NAME}:/y']", "")]
    [InlineData("network_mode: service:vpn", "networks: { inner: { driver: bridge, internal: true } }")]
    [InlineData("privileged: false\ncap_add: [NET_BIND_SERVICE, CAP_CHOWN]\nsecurity_opt: ['no-new-privileges:true']\nipc: private", "configs: { c: { content: hello } }")]
    [InlineData("post_start: [{ command: id }]\nports: ['8080:80']\ndeploy: { resources: { limits: { memory: 1g } } }", "x-anything: { a: 1 }")]
    public void Ordinary_stacks_pass(string service, string rest) => Assert.Empty(Of(service, rest, ("NAME", "data")));

    [Fact]
    public void Images_built_for_somebody_else_are_named()
    {
        Assert.Contains("adj/shop-api", Assert.Single(Reach.Of((System.Text.Json.Nodes.JsonObject)Yaml.ToJson("services: { a: { image: '${I}' } }")!, new Dictionary<string, string> { ["I"] = "adj/shop-api:dep_1" })));
        Assert.Throws<Refusal>(() => Of("volumes: ['./a/../../etc:/x']"));
    }

    [Fact]
    public void Most_of_the_catalogue_stays_in_its_containers()
    {
        var vault = new Vault(new byte[32]);
        var reaching = Templates.All.Values.Select(t => (t.Id, Reach: ComposeRenderer.ReachOf(new Service { Id = "svc_t", Project = "main", Name = t.Id, Kind = ServiceKind.Compose,
            Source = new Source { Type = SourceType.Compose, Compose = t.Compose }, Env = ComposeImporter.Import(t.Compose, t.Id, "example.test", t.Port, vault).Env }, vault))).Where(x => x.Reach.Count > 0).ToDictionary(x => x.Id, x => x.Reach);
        if (Environment.GetEnvironmentVariable("SHOW") is { } f) File.WriteAllLines(f, reaching.Select(r => $"{r.Key}: {string.Join("; ", r.Value)}"));
        Assert.InRange(reaching.Count, 25, 50);
        Assert.Contains("portainer", reaching.Keys);
        Assert.DoesNotContain("wordpress-with-mariadb", reaching.Keys);
    }
}
