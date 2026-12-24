using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;

namespace Adjutant;

/// <summary>The four S3 calls backups need, signed with SigV4. Works with R2, B2, MinIO, Hetzner and AWS.</summary>
public sealed class S3(S3Settings target, string secretKey)
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromHours(2) };

    public async Task Put(string key, string file, CancellationToken ct = default)
    {
        await using var f = File.OpenRead(file);
        var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(f, ct));
        f.Position = 0;
        var body = new StreamContent(f);
        body.Headers.ContentLength = f.Length;
        using var res = await Send(HttpMethod.Put, key, "", hash, body, ct);
    }

    public async Task Get(string key, string file, CancellationToken ct = default)
    {
        using var res = await Send(HttpMethod.Get, key, "", EmptyHash, null, ct);
        await using var f = File.Create(file);
        await res.Content.CopyToAsync(f, ct);
    }

    public async Task Delete(string key, CancellationToken ct = default) { using var _ = await Send(HttpMethod.Delete, key, "", EmptyHash, null, ct); }

    public async Task<List<(string Key, long Size)>> List(string prefix, CancellationToken ct = default)
    {
        using var res = await Send(HttpMethod.Get, "", $"list-type=2&max-keys=1000&prefix={Uri.EscapeDataString(prefix)}", EmptyHash, null, ct);
        var x = XDocument.Parse(await res.Content.ReadAsStringAsync(ct));
        return [.. x.Descendants().Where(e => e.Name.LocalName == "Contents").Select(e => (e.Elements().First(k => k.Name.LocalName == "Key").Value, long.Parse(e.Elements().First(k => k.Name.LocalName == "Size").Value)))];
    }

    private static readonly string EmptyHash = Convert.ToHexStringLower(SHA256.HashData([]));

    private async Task<HttpResponseMessage> Send(HttpMethod method, string key, string query, string payloadHash, HttpContent? body, CancellationToken ct)
    {
        var baseUri = new Uri(target.Endpoint.Contains("://", StringComparison.Ordinal) ? target.Endpoint : "https://" + target.Endpoint);
        var path = $"/{target.Bucket}" + (key.Length > 0 ? "/" + string.Join('/', key.Split('/').Select(Uri.EscapeDataString)) : "");
        using var req = new HttpRequestMessage(method, new Uri(baseUri, path + (query.Length > 0 ? "?" + query : ""))) { Content = body };
        Sign(req, path, query, payloadHash, DateTimeOffset.UtcNow);
        var res = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (res.IsSuccessStatusCode) return res;
        var text = await res.Content.ReadAsStringAsync(ct);
        res.Dispose();
        var code = text.Contains("<Code>", StringComparison.Ordinal) ? text.Split("<Code>")[1].Split("</Code>")[0] : text;
        throw new Refusal($"Storage answered {(int)res.StatusCode} {Text.Clip(code, 200)} for {method} {target.Bucket}/{key}.", 502);
    }

    internal void Sign(HttpRequestMessage req, string path, string query, string payloadHash, DateTimeOffset now)
    {
        var stamp = now.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var day = stamp[..8];
        var host = req.RequestUri!.IsDefaultPort ? req.RequestUri.Host : $"{req.RequestUri.Host}:{req.RequestUri.Port}";
        req.Headers.Host = host;
        req.Headers.TryAddWithoutValidation("x-amz-date", stamp);
        req.Headers.TryAddWithoutValidation("x-amz-content-sha256", payloadHash);
        const string signed = "host;x-amz-content-sha256;x-amz-date";
        var sortedQuery = string.Join('&', query.Split('&', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Contains('=') ? p : p + "=").Order(StringComparer.Ordinal));
        var canonical = $"{req.Method.Method}\n{path}\n{sortedQuery}\nhost:{host}\nx-amz-content-sha256:{payloadHash}\nx-amz-date:{stamp}\n\n{signed}\n{payloadHash}";
        var scope = $"{day}/{target.Region}/s3/aws4_request";
        var toSign = $"AWS4-HMAC-SHA256\n{stamp}\n{scope}\n{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)))}";
        static byte[] Mac(byte[] k, string s) => HMACSHA256.HashData(k, Encoding.UTF8.GetBytes(s));
        var key = Mac(Mac(Mac(Mac(Encoding.UTF8.GetBytes("AWS4" + secretKey), day), target.Region), "s3"), "aws4_request");
        req.Headers.Authorization = new AuthenticationHeaderValue("AWS4-HMAC-SHA256", $"Credential={target.AccessKey}/{scope}, SignedHeaders={signed}, Signature={Convert.ToHexStringLower(Mac(key, toSign))}");
    }
}
