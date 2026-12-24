using System.Collections.Frozen;
using System.Reflection;
using System.Security.Cryptography;
using Adjutant.Edge;

namespace Adjutant;

/// <summary>Files baked into the binary. They stream straight from the mapped executable, so they cost no heap.</summary>
public static class Assets
{
    private static readonly Assembly Self = typeof(Assets).Assembly;
    private static readonly FrozenSet<string> Names = Self.GetManifestResourceNames().ToFrozenSet(StringComparer.Ordinal);
    private static readonly string Tag = "\"" + App.Version + "-" + Convert.ToHexStringLower(SHA256.HashData(Self.ManifestModule.ModuleVersionId.ToByteArray()))[..8] + "\"";

    public static Stream? Open(string name) => Self.GetManifestResourceStream(name);

    // Fonts and scripts are ours; styles need inline for element styles the canvas and terminal set.
    private const string Policy = "default-src 'none'; script-src 'self'; style-src 'self' 'unsafe-inline'; font-src 'self'; img-src 'self' data: blob:; connect-src 'self'; manifest-src 'self'; media-src 'self'; base-uri 'none'; form-action 'self'; frame-ancestors 'none'";

    public static async Task Serve(HttpContext ctx)
    {
        var path = ctx.Request.Path.Value!.TrimStart('/');
        var name = "ui/" + (path.Length == 0 ? "index.html" : path);
        if (!Names.Contains(name) && !Names.Contains(name + ".br"))
        {
            if (Path.HasExtension(path)) { ctx.Response.StatusCode = 404; return; }
            name = "ui/index.html"; // client-side routes
        }
        var res = ctx.Response;
        res.Headers.ContentSecurityPolicy = Policy;
        res.Headers.XContentTypeOptions = "nosniff";
        res.Headers["Referrer-Policy"] = "no-referrer";
        res.Headers["Permissions-Policy"] = "microphone=(self), camera=(), geolocation=()";
        res.ContentType = StaticSite.TypeOf(name);
        res.Headers.CacheControl = name.StartsWith("ui/assets/", StringComparison.Ordinal) ? "public, max-age=31536000, immutable" : "no-cache";
        res.Headers.ETag = Tag;
        res.Headers.Vary = "Accept-Encoding";
        if (ctx.Request.Headers.IfNoneMatch.ToString().Contains(Tag, StringComparison.Ordinal)) { res.StatusCode = 304; return; }
        var brotli = Names.Contains(name + ".br") && ctx.Request.Headers.AcceptEncoding.ToString().Contains("br", StringComparison.Ordinal);
        if (!brotli && !Names.Contains(name))
        {
            // Only the compressed form is embedded. Rare clients without brotli get it unpacked.
            await using var packed = new System.IO.Compression.BrotliStream(Open(name + ".br") ?? Stream.Null, System.IO.Compression.CompressionMode.Decompress);
            await packed.CopyToAsync(res.Body);
            return;
        }
        await using var s = Open(brotli ? name + ".br" : name);
        if (s is null) { res.StatusCode = 404; res.ContentType = "text/plain"; await res.WriteAsync("This build has no web interface. Use the CLI or the API."); return; }
        if (brotli) res.Headers.ContentEncoding = "br";
        res.ContentLength = s.Length;
        if (HttpMethods.IsHead(ctx.Request.Method)) return;
        await s.CopyToAsync(res.Body);
    }
}
