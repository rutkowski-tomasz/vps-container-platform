using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Adjutant.Server;

public sealed record Template(string Id, string Title, string Slogan, string Category, IReadOnlyList<string> Tags, string Docs, string Compose, int? Port, bool Amd64Only);

/// <summary>One-click catalogue, derived from Coolify's Apache-2.0 templates. Unpacked on first use only.</summary>
public static class Templates
{
    private static WeakReference<IReadOnlyDictionary<string, Template>>? _cache;

    public static IReadOnlyDictionary<string, Template> All
    {
        get
        {
            if (_cache is not null && _cache.TryGetTarget(out var hit)) return hit;
            using var res = typeof(Templates).Assembly.GetManifestResourceStream("assets/templates.json.gz")!;
            using var gz = new GZipStream(res, CompressionMode.Decompress);
            using var doc = JsonDocument.Parse(gz);
            var all = new Dictionary<string, Template>();
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                string? S(string k) => p.Value.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                var port = S("p")?.Split(',')[0].Trim();
                all[p.Name] = new Template(p.Name, Title(p.Name), S("d") ?? "", (S("c") ?? "other").ToLowerInvariant(), [.. p.Value.GetProperty("t").EnumerateArray().Select(t => t.GetString()!)], S("u") ?? "", S("y")!, int.TryParse(port, out var n) ? n : null, p.Value.TryGetProperty("amd", out _));
            }
            _cache = new(all);
            return all;
        }
    }

    private static string Title(string id) => string.Join(' ', id.Split('-').Select(w => w.Length > 0 ? char.ToUpperInvariant(w[0]) + w[1..] : w));

    public static IEnumerable<Template> Search(string? query, string? category)
    {
        var words = (query ?? "").ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return All.Values.Where(t => category is null || t.Category == category)
            .Select(t => (t, score: words.Sum(w => t.Id == w ? 10 : t.Id.Contains(w) ? 5 : t.Tags.Contains(w) ? 3 : t.Slogan.Contains(w, StringComparison.OrdinalIgnoreCase) ? 1 : -100)))
            .Where(x => words.Length == 0 || x.score > 0).OrderByDescending(x => x.score).ThenBy(x => x.t.Id, StringComparer.Ordinal).Select(x => x.t);
    }
}

public static partial class Yaml
{
    /// <summary>YAML to JSON with anchors and merge keys resolved. No reflection, so it survives AOT.</summary>
    public static JsonNode? ToJson(string yaml)
    {
        var stream = new YamlStream();
        try { stream.Load(new StringReader(yaml)); }
        catch (YamlException e) { throw new Refusal($"The YAML does not parse at line {e.Start.Line}: {e.InnerException?.Message ?? e.Message}"); }
        return stream.Documents.Count == 0 ? null : Convert(stream.Documents[0].RootNode, 0);
    }

    private static JsonNode? Convert(YamlNode n, int depth)
    {
        if (depth > 60) throw new Refusal("The YAML is nested too deeply.");
        switch (n)
        {
            case YamlMappingNode m:
                var o = new JsonObject();
                foreach (var (k, v) in m.Children)
                {
                    if (((YamlScalarNode)k).Value != "<<") continue;
                    foreach (var src in v is YamlSequenceNode s ? s.Children : [v]) if (Convert(src, depth + 1) is JsonObject merged) foreach (var (mk, mv) in merged) o[mk] = mv?.DeepClone();
                }
                foreach (var (k, v) in m.Children) if (((YamlScalarNode)k).Value is { } key && key != "<<") o[key] = Convert(v, depth + 1);
                return o;
            case YamlSequenceNode s:
                var a = new JsonArray();
                foreach (var c in s.Children) a.Add(Convert(c, depth + 1));
                return a;
            case YamlScalarNode v:
                if (v.Style is not ScalarStyle.Plain) return JsonValue.Create(v.Value ?? "");
                return v.Value switch
                {
                    null or "" or "~" or "null" => null,
                    "true" or "True" => JsonValue.Create(true),
                    "false" or "False" => JsonValue.Create(false),
                    var t when Octal().IsMatch(t) => JsonValue.Create(System.Convert.ToInt64(t.Replace("0o", "0"), 8)),
                    var t when long.TryParse(t, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var i) => JsonValue.Create(i),
                    var t when Float().IsMatch(t) => JsonValue.Create(double.Parse(t, CultureInfo.InvariantCulture)),
                    var t => JsonValue.Create(t),
                };
            default: return null;
        }
    }

    [GeneratedRegex("^0o?[0-7]+$")] private static partial Regex Octal();
    [GeneratedRegex(@"^-?\d+\.\d+$")] private static partial Regex Float();
}

/// <summary>Finds the SERVICE_* variables a Coolify-style template relies on and gives each a value once.</summary>
public static partial class ComposeImporter
{
    public sealed record Result(IReadOnlyList<EnvVar> Env, IReadOnlyList<Domain> Domains, IReadOnlyList<string> Services, IReadOnlyList<string> Required);

    /// <summary>$NAME, ${NAME}, ${NAME:-default} and ${NAME:?default}, where a default may refer to others.</summary>
    [GeneratedRegex(@"\$(?:\{(?<n>[A-Za-z_][A-Za-z0-9_]*)(?::?(?<op>[-?])(?<d>(?:[^{}]|\{[^{}]*\})*))?\}|(?<n>[A-Za-z_][A-Za-z0-9_]*))")] private static partial Regex Variable();

    public static Result Import(string yaml, string stack, string baseDomain, int? headerPort, Vault vault, IReadOnlyList<EnvVar>? existing = null)
    {
        var root = Yaml.ToJson(yaml) as JsonObject ?? throw new Refusal("The compose file is empty.");
        var services = root["services"] as JsonObject ?? throw new Refusal("The compose file has no 'services'.");
        var env = (existing ?? []).ToDictionary(e => e.Key);
        var plain = new Dictionary<string, string>();
        var domains = new List<Domain>();
        var required = new List<string>();
        void Put(string key, string value, bool secret) { if (env.ContainsKey(key)) return; plain[key] = value; env[key] = new EnvVar { Key = key, Value = secret ? vault.Seal(value) : value, Secret = secret }; }

        string HostFor(string name) => services.Count == 1 || name.Equals(stack, StringComparison.OrdinalIgnoreCase) ? $"{stack}.{baseDomain}" : $"{Ids.Slug(name)}-{stack}.{baseDomain}";

        void Address(string rest, string? service, string? path)
        {
            var parts = rest.Split('_');
            int? port = parts.Length > 1 && parts[^1].All(char.IsAsciiDigit) ? int.Parse(parts[^1]) : null;
            var name = string.Join('-', port is null ? parts : parts[..^1]).ToLowerInvariant();
            var key = string.Join('_', port is null ? parts : parts[..^1]);
            var host = HostFor(name);
            var tail = path is { Length: > 1 } ? path : "";
            var scheme = baseDomain == "localhost" ? "http" : "https";
            Put($"SERVICE_URL_{key}", $"{scheme}://{host}{tail}", false);
            Put($"SERVICE_FQDN_{key}", host + tail, false);
            if (port is not null) { Put($"SERVICE_URL_{key}_{port}", $"{scheme}://{host}{tail}:{port}", false); Put($"SERVICE_FQDN_{key}_{port}", $"{host}{tail}:{port}", false); }
            if (service is null) return;
            port ??= FirstPort(services[service]) ?? headerPort;
            var have = domains.FindIndex(d => d.Host == host && d.PathPrefix == (tail.Length > 0 ? tail : "/"));
            if (have < 0) domains.Add(new Domain { Host = host, Port = port, ComposeService = service, PathPrefix = tail.Length > 0 ? tail : "/", Generated = true });
            else if (domains[have].Port is null) domains[have] = domains[have] with { Port = port };
        }

        foreach (var (name, node) in services)
        {
            if (node is not JsonObject svc) throw new Refusal($"Service '{name}' in the compose file is not a mapping.");
            Put("SERVICE_NAME_" + name.ToUpperInvariant().Replace('-', '_').Replace('.', '_'), name, false);
            foreach (var (key, value) in Pairs(svc["environment"]))
                if (key.StartsWith("SERVICE_URL_", StringComparison.Ordinal) || key.StartsWith("SERVICE_FQDN_", StringComparison.Ordinal))
                    Address(key[(key.IndexOf('_', 8) + 1)..], name, value is { Length: > 0 } && value[0] == '/' ? value : null);
        }

        // ${NAME:-default} gives NAME that value for the whole stack, also where it is written without the default.
        var used = Variable().Matches(yaml).Where(m => m.Index == 0 || yaml[m.Index - 1] != '$').Select(m => (Key: m.Groups["n"].Value, Op: m.Groups["op"].Value, Default: m.Groups["d"].Value)).ToList();
        used.AddRange(used.SelectMany(u => Variable().Matches(u.Default)).Select(m => (m.Groups["n"].Value, m.Groups["op"].Value, m.Groups["d"].Value)).ToList());
        foreach (var (key, op, fallback) in used)
            if (op == "-" && fallback.Length > 0 && !fallback.Contains('$') && !key.StartsWith("SERVICE_", StringComparison.Ordinal)) Put(key, fallback, false);

        // References anywhere: passwords, users, keys, and hostnames used by a neighbour.
        foreach (var (key, op, fallback) in used.DistinctBy(u => u.Key))
        {
            if (key.StartsWith("SERVICE_URL_", StringComparison.Ordinal) || key.StartsWith("SERVICE_FQDN_", StringComparison.Ordinal)) { Address(key[(key.IndexOf('_', 8) + 1)..], null, null); continue; }
            if (key.StartsWith("SERVICE_", StringComparison.Ordinal))
            {
                var value = Magic(key[8..], k => plain.GetValueOrDefault(k) ?? (env.GetValueOrDefault(k) is { } e ? vault.Unseal(e.Value) : null));
                if (value is not null) Put(key, value, !key.StartsWith("SERVICE_USER", StringComparison.Ordinal));
                else if (!env.ContainsKey(key)) { Put(key, "", false); required.Add(key); }
            }
            else if (op == "?" && !fallback.Contains('$')) { Put(key, fallback, false); if (fallback.Length == 0) required.Add(key); }
        }
        // Defaults made of other values, now that those exist.
        foreach (var (key, _, fallback) in used.Where(u => u.Default.Contains('$') && !u.Key.StartsWith("SERVICE_", StringComparison.Ordinal)))
        {
            var secret = false;
            Put(key, Variable().Replace(fallback, m => { var e = env.GetValueOrDefault(m.Groups["n"].Value); secret |= e?.Secret == true; return e is null ? "" : vault.Unseal(e.Value); }), secret);
        }
        // Nothing declared an address: expose the first service that has a known port.
        if (domains.Count == 0 && headerPort is { } hp && services.FirstOrDefault(s => FirstPort(s.Value) is not null || services.Count == 1) is { Key: { } only }) domains.Add(new Domain { Host = $"{stack}.{baseDomain}", Port = hp, ComposeService = only, Generated = true });
        return new([.. env.Values], domains, [.. services.Select(s => s.Key)], required);
    }

    /// <summary>The container that should answer at an address, when the file itself does not say: the one with a port.</summary>
    public static (string Container, int Port) Front(string yaml, string host)
    {
        var open = ((JsonObject)Yaml.ToJson(yaml)!["services"]!).Select(s => (Name: s.Key, Port: FirstPort(s.Value), Published: s.Value?["ports"] is JsonArray { Count: > 0 })).Where(s => s.Port is not null).ToList();
        if (open.Count > 1 && open.Where(s => s.Published).ToList() is { Count: 1 } one) open = one;
        return open.Count switch
        {
            1 => (open[0].Name, open[0].Port!.Value),
            0 => throw new Refusal($"No container in this stack names a port, so nothing can answer at {host}. Add for example expose: [\"3000\"] to the right one."),
            _ => throw new Refusal($"Which container should answer at {host}? {string.Join(", ", open.Select(s => $"{s.Name} ({s.Port})"))} have a port. Leave out the domain here and use domain.add with a container and a port."),
        };
    }

    private static int? FirstPort(JsonNode? svc)
    {
        foreach (var list in new[] { svc?["expose"], svc?["ports"] })
            foreach (var p in list as JsonArray ?? [])
            {
                var text = p is JsonObject o ? o["target"]?.ToString() : p?.ToString().Split('/')[0].Split(':')[^1].Trim('}').Split('-')[^1];
                if (int.TryParse(text, out var n)) return n;
            }
        return null;
    }

    internal static IEnumerable<(string Key, string? Value)> Pairs(JsonNode? env)
    {
        if (env is JsonObject o) foreach (var (k, v) in o) yield return (k, v?.ToString());
        else if (env is JsonArray a) foreach (var i in a) { var s = i?.ToString() ?? ""; var eq = s.IndexOf('='); yield return eq < 0 ? (s, null) : (s[..eq], s[(eq + 1)..]); }
    }

    /// <summary>Longest known prefix wins, so names containing underscores still get a value.</summary>
    internal static string? Magic(string spec, Func<string, string?> lookup)
    {
        bool Is(string p) => spec.StartsWith(p + "_", StringComparison.Ordinal) || spec == p;
        static string B64(int n) => Convert.ToBase64String(RandomNumberGenerator.GetBytes(n));
        static string Hex(int n) => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(n / 2));
        const string symbols = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789!@%^*-_=+";
        if (Is("PASSWORDWITHSYMBOLS_64")) return RandomNumberGenerator.GetString(symbols, 64);
        if (Is("PASSWORDWITHSYMBOLS")) return RandomNumberGenerator.GetString(symbols, 32);
        if (Is("PASSWORD_64")) return Secrets.Text(64);
        if (Is("PASSWORD")) return Secrets.Text(32);
        if (Is("LOWERCASEUSER")) return Secrets.Text(16).ToLowerInvariant();
        if (Is("USER")) return Secrets.Text(16);
        if (Is("REALBASE64_128")) return B64(128);
        if (Is("REALBASE64_64")) return B64(64);
        if (Is("REALBASE64")) return B64(32);
        if (Is("BASE64_128")) return Secrets.Text(128);
        if (Is("BASE64_64")) return Secrets.Text(64);
        if (Is("BASE64")) return Secrets.Text(32);
        if (Is("HEX_128")) return Hex(128);
        if (Is("HEX_64")) return Hex(64);
        if (Is("HEX_32") || Is("HEX")) return Hex(32);
        if (Is("SUPABASEANON") || Is("SUPABASESERVICE"))
        {
            if (lookup("SERVICE_PASSWORD_JWT") is not { } secret) return null;
            static string Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            var now = DateTimeOffset.UtcNow;
            var body = $"{Url("{\"alg\":\"HS256\",\"typ\":\"JWT\"}"u8.ToArray())}.{Url(Encoding.UTF8.GetBytes($"{{\"iss\":\"supabase\",\"iat\":{now.ToUnixTimeSeconds()},\"exp\":{now.AddYears(100).ToUnixTimeSeconds()},\"role\":\"{(Is("SUPABASEANON") ? "anon" : "service_role")}\"}}"))}";
            return $"{body}.{Url(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(body)))}";
        }
        return null;
    }
}

/// <summary>Produces what the node hands to `docker compose`: labelled, capped, with side files split out.</summary>
public static class ComposeRenderer
{
    public static string Render(Service s, string deploymentId, Vault vault)
    {
        var root = (JsonObject)Yaml.ToJson(s.Source.Compose!)!;
        root.Remove("version");
        root.Remove("name");
        foreach (var x in root.Where(k => k.Key.StartsWith("x-", StringComparison.Ordinal)).Select(k => k.Key).ToList()) root.Remove(x);
        var files = new JsonObject();
        foreach (var (name, node) in (JsonObject)root["services"]!)
        {
            var svc = (JsonObject)node!;
            var oneShot = svc["restart"]?.ToString() == "no" || svc["restart"]?.GetValueKind() == JsonValueKind.False || svc["exclude_from_hc"]?.GetValueKind() == JsonValueKind.True;
            if (svc["restart"]?.GetValueKind() == JsonValueKind.False) svc["restart"] = "no";
            foreach (var k in new[] { "exclude_from_hc", "container_name", "is_directory", "isDirectory" }) svc.Remove(k);
            svc["restart"] ??= "unless-stopped";
            svc["logging"] ??= new JsonObject { ["driver"] = "local", ["options"] = new JsonObject { ["max-size"] = "10m", ["max-file"] = "3" } };

            var labels = new JsonObject();
            foreach (var (k, v) in ComposeImporter.Pairs(svc["labels"])) if (!k.StartsWith("traefik.", StringComparison.Ordinal) && !k.StartsWith("caddy", StringComparison.Ordinal) && !k.StartsWith("coolify.", StringComparison.Ordinal) && !k.StartsWith("adj.", StringComparison.Ordinal)) labels[k] = v ?? "";
            labels["adj.svc"] = s.Id;
            labels["adj.name"] = $"{s.Project}/{s.Name}";
            if (oneShot) labels["adj.oneshot"] = "1";
            svc["labels"] = labels;
            if (svc["volumes"] is JsonArray vols)
            {
                var next = new JsonArray();
                foreach (var v in vols) next.Add(Mount(v?.DeepClone(), files));
                svc["volumes"] = next;
            }
        }
        // Catalogue templates use named volumes and networks without declaring them; Compose insists on a declaration.
        foreach (var kind in new[] { "volumes", "networks" })
        {
            var used = ((JsonObject)root["services"]!).SelectMany(x => kind == "volumes" ? VolumeNames(x.Value!["volumes"]) : NetworkNames(x.Value!["networks"])).Distinct().ToList();
            if (used.Count == 0) continue;
            if (root[kind] is not JsonObject declared) root[kind] = declared = [];
            foreach (var n in used) if (!declared.ContainsKey(n) && !(kind == "networks" && n == "default")) declared[n] = new JsonObject();
        }
        var env = new JsonObject();
        foreach (var e in s.Env) env[e.Key] = vault.Unseal(e.Value);
        return new JsonObject { ["compose"] = root, ["env"] = env, ["files"] = files }.ToJsonString();
    }

    public static List<string> ReachOf(Service s, Vault vault) => Reach.Of((JsonObject)Yaml.ToJson(s.Source.Compose!)!, s.Env.ToDictionary(e => e.Key, e => vault.Unseal(e.Value)));

    /// <summary>Where a stack stores things: its own volumes, and the folders next to its compose file.</summary>
    public static List<string> KeepsOf(Service s, Vault vault)
    {
        var bundle = JsonNode.Parse(Render(s, "", vault))!;
        var volumes = (bundle["compose"]!["volumes"] as JsonObject ?? []).Where(v => v.Value?["external"]?.GetValueKind() != JsonValueKind.True).Select(v => v.Key);
        return [.. volumes, .. ((JsonObject)bundle["files"]!).Where(f => f.Value is null).Select(f => "./" + f.Key[(f.Key.IndexOf('/') + 1)..].Replace('~', '/'))];
    }

    private static IEnumerable<string> VolumeNames(JsonNode? volumes) =>
        (volumes as JsonArray ?? []).Select(v => v is JsonObject o ? o["type"]?.ToString() is null or "volume" ? o["source"]?.ToString() : null : v?.ToString().Split(':') is { Length: > 1 } p && Named(p[0]) ? p[0] : null).OfType<string>();

    private static IEnumerable<string> NetworkNames(JsonNode? networks) => networks is JsonObject o ? o.Select(x => x.Key) : (networks as JsonArray ?? []).Select(n => n?.ToString()).OfType<string>();

    private static bool Named(string source) => source.Length > 0 && char.IsAsciiLetterOrDigit(source[0]);

    /// <summary>
    /// One flat name per mount. With folders inside folders, a container that may write to ./data could leave a link at
    /// data/x, and the next release would mount whatever on the server that link points to.
    /// </summary>
    private static string Flat(string source) => "files/" + string.Join('~', source.Split('/', StringSplitOptions.RemoveEmptyEntries).Where(p => p is not ("." or "..")).DefaultIfEmpty("root"));

    /// <summary>Relative binds live in the stack's own folder; inline `content` becomes a real file there.</summary>
    private static JsonNode? Mount(JsonNode? v, JsonObject files)
    {
        if (v is JsonObject o)
        {
            var source = o["source"]?.ToString();
            var directory = (o["is_directory"] ?? o["isDirectory"])?.GetValueKind();
            var content = o["content"]?.ToString();
            foreach (var k in new[] { "content", "is_directory", "isDirectory" }) o.Remove(k);
            if (source is null || o["type"]?.ToString() != "bind" || !source.StartsWith('.')) return o;
            var rel = Flat(source);
            files[rel] = content is not null ? content : directory == JsonValueKind.False ? "" : null;
            o["source"] = "./" + rel;
            return o;
        }
        if (v?.ToString() is { } s && s.StartsWith('.') && s.Split(':') is { Length: >= 2 } p)
        {
            var rel = Flat(p[0]);
            files[rel] = null;
            return $"./{rel}:{string.Join(':', p[1..])}";
        }
        // "data/:/var/lib/x" is written for a named volume, but a slash is not allowed in one.
        if (v is JsonValue && v.ToString().Split(':') is { Length: >= 2 } q && Named(q[0]) && q[0].Contains('/')) return $"{q[0].Trim('/').Replace('/', '-')}:{string.Join(':', q[1..])}";
        return v;
    }
}
