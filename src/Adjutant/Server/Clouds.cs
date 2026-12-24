using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Adjutant.Server;

public sealed record ServerOffer(string Type, string Arch, int Cpus, double MemoryGb, int DiskGb, decimal Monthly, string Currency, IReadOnlyList<string> Regions, string Kind);
public sealed record CloudServer(string Id, string Name, string Ip, string Status, string Type, string Region);

/// <summary>What the fleet needs from a provider. Adding one means implementing these four calls.</summary>
public interface ICloud
{
    string Name { get; }
    Task<IReadOnlyList<ServerOffer>> Offers(CancellationToken ct);
    Task<CloudServer> Create(string name, string type, string region, string cloudInit, CancellationToken ct);
    Task Delete(string id, CancellationToken ct);
    Task<IReadOnlyList<CloudServer>> List(CancellationToken ct);
}

public abstract class RestCloud(string baseUrl, string token)
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };

    protected async Task<JsonElement> Call(HttpMethod method, string path, JsonObject? body, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(method, baseUrl + path);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null) req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var res = await Http.SendAsync(req, ct);
        var text = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode)
        {
            string message;
            try { using var e = JsonDocument.Parse(text); message = Message(e.RootElement) ?? text; } catch (JsonException) { message = text; }
            throw new Refusal($"The provider answered {(int)res.StatusCode}: {Text.Clip(message, 300)}", 502);
        }
        if (text.Length == 0) return default;
        using var doc = JsonDocument.Parse(text);
        return doc.RootElement.Clone();
    }

    private static string? Message(JsonElement e) =>
        e.TryGetProperty("error", out var x) && x.ValueKind == JsonValueKind.Object && x.TryGetProperty("message", out var m) ? m.GetString()
        : e.TryGetProperty("errors", out var l) && l.ValueKind == JsonValueKind.Array && l.GetArrayLength() > 0 && l[0].TryGetProperty("message", out var c) ? c.GetString() : null;
}

public sealed class Hetzner(string token, string baseUrl = "https://api.hetzner.cloud/v1") : RestCloud(baseUrl, token), ICloud
{
    public string Name => "hetzner";

    public async Task<IReadOnlyList<ServerOffer>> Offers(CancellationToken ct)
    {
        var r = await Call(HttpMethod.Get, "/server_types?per_page=50", null, ct);
        var list = new List<ServerOffer>();
        foreach (var t in r.GetProperty("server_types").EnumerateArray())
        {
            if (t.TryGetProperty("deprecation", out var dep) && dep.ValueKind == JsonValueKind.Object) continue;
            var prices = t.GetProperty("prices").EnumerateArray().ToList();
            if (prices.Count == 0) continue;
            decimal Price(JsonElement p) => decimal.Parse(p.GetProperty("price_monthly").GetProperty("gross").GetString()!, CultureInfo.InvariantCulture);
            var arch = t.TryGetProperty("architecture", out var a) && a.GetString() == "arm" ? "arm64" : "x64";
            list.Add(new(t.GetProperty("name").GetString()!, arch, t.GetProperty("cores").GetInt32(), t.GetProperty("memory").GetDouble(), t.GetProperty("disk").GetInt32(), Math.Round(prices.Min(Price), 2), "EUR", [.. prices.Select(p => p.GetProperty("location").GetString()!)], t.TryGetProperty("cpu_type", out var c) ? c.GetString() ?? "" : ""));
        }
        return [.. list.OrderBy(o => o.Monthly)];
    }

    public async Task<CloudServer> Create(string name, string type, string region, string cloudInit, CancellationToken ct)
    {
        var r = await Call(HttpMethod.Post, "/servers", new JsonObject
        {
            ["name"] = name, ["server_type"] = type, ["location"] = region, ["image"] = "ubuntu-24.04", ["user_data"] = cloudInit, ["start_after_create"] = true,
            ["labels"] = new JsonObject { ["managed_by"] = "adjutant" }, ["public_net"] = new JsonObject { ["enable_ipv4"] = true, ["enable_ipv6"] = true },
        }, ct);
        return Map(r.GetProperty("server"));
    }

    public async Task Delete(string id, CancellationToken ct) => await Call(HttpMethod.Delete, $"/servers/{long.Parse(id)}", null, ct);

    public async Task<IReadOnlyList<CloudServer>> List(CancellationToken ct) =>
        [.. (await Call(HttpMethod.Get, "/servers?per_page=50&label_selector=managed_by%3Dadjutant", null, ct)).GetProperty("servers").EnumerateArray().Select(Map)];

    private static CloudServer Map(JsonElement s) => new(
        s.GetProperty("id").GetInt64().ToString(CultureInfo.InvariantCulture), s.GetProperty("name").GetString()!,
        s.GetProperty("public_net").TryGetProperty("ipv4", out var v4) && v4.ValueKind == JsonValueKind.Object ? v4.GetProperty("ip").GetString() ?? "" : "",
        s.GetProperty("status").GetString()!, s.GetProperty("server_type").GetProperty("name").GetString()!,
        s.TryGetProperty("datacenter", out var dc) && dc.ValueKind == JsonValueKind.Object ? dc.GetProperty("location").GetProperty("name").GetString()! : s.TryGetProperty("location", out var loc) && loc.ValueKind == JsonValueKind.Object ? loc.GetProperty("name").GetString()! : "");
}

/// <summary>Keeps A records for service hostnames pointing at the nodes. Only ever touches records it created.</summary>
public sealed class CloudflareDns(string token, string zoneId, string baseUrl = "https://api.cloudflare.com/client/v4") : RestCloud(baseUrl, token)
{
    private const string Mark = "managed by adjutant";

    public async Task<int> Sync(IEnumerable<(string Host, string Ip)> records, CancellationToken ct)
    {
        var zone = (await Call(HttpMethod.Get, $"/zones/{zoneId}", null, ct)).GetProperty("result").GetProperty("name").GetString()!;
        var wanted = records.Where(r => r.Host == zone || r.Host.EndsWith("." + zone, StringComparison.Ordinal)).ToHashSet();
        var changes = 0;
        var mine = (await Call(HttpMethod.Get, $"/zones/{zoneId}/dns_records?type=A&per_page=500&comment.exact={Uri.EscapeDataString(Mark)}", null, ct)).GetProperty("result");
        foreach (var r in mine.EnumerateArray())
        {
            if (r.TryGetProperty("comment", out var c) && c.GetString() != Mark) continue;
            if (wanted.Remove((r.GetProperty("name").GetString()!, r.GetProperty("content").GetString()!))) continue;
            await Call(HttpMethod.Delete, $"/zones/{zoneId}/dns_records/{r.GetProperty("id").GetString()}", null, ct);
            changes++;
        }
        foreach (var (host, ip) in wanted)
        {
            await Call(HttpMethod.Post, $"/zones/{zoneId}/dns_records", new JsonObject { ["type"] = "A", ["name"] = host, ["content"] = ip, ["ttl"] = 60, ["proxied"] = false, ["comment"] = Mark }, ct);
            changes++;
        }
        return changes;
    }
}
