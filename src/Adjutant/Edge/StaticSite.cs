using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.IO.Compression;
using System.Security.Cryptography;

namespace Adjutant.Edge;

/// <summary>Compression is paid for once, when a release lands, never per request.</summary>
public static class StaticSite
{
    private static readonly FrozenSet<string> Compressible = new[] { ".html", ".css", ".js", ".mjs", ".json", ".svg", ".xml", ".txt", ".wasm", ".map", ".webmanifest", ".ico", ".ttf" }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public static void Precompress(string dir) =>
        Parallel.ForEach(Directory.EnumerateFiles(dir, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }), new ParallelOptions { MaxDegreeOfParallelism = 2 }, f =>
        {
            var info = new FileInfo(f);
            if (info.Length is < 512 or > 20_000_000 || !Compressible.Contains(info.Extension) || File.Exists(f + ".br")) return;
            using (var src = File.OpenRead(f))
            using (var dst = File.Create(f + ".br"))
            using (var br = new BrotliStream(dst, info.Length > 2_000_000 ? CompressionLevel.Optimal : CompressionLevel.SmallestSize)) src.CopyTo(br);
            if (new FileInfo(f + ".br").Length > info.Length * 9 / 10) File.Delete(f + ".br");
        });

    public static string TypeOf(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".html" or ".htm" => "text/html; charset=utf-8", ".css" => "text/css; charset=utf-8", ".js" or ".mjs" => "text/javascript; charset=utf-8",
        ".json" or ".map" => "application/json", ".svg" => "image/svg+xml", ".png" => "image/png", ".jpg" or ".jpeg" => "image/jpeg", ".webp" => "image/webp",
        ".avif" => "image/avif", ".gif" => "image/gif", ".ico" => "image/x-icon", ".woff2" => "font/woff2", ".woff" => "font/woff", ".ttf" => "font/ttf",
        ".txt" => "text/plain; charset=utf-8", ".xml" => "application/xml", ".wasm" => "application/wasm", ".pdf" => "application/pdf", ".mp4" => "video/mp4",
        ".webm" => "video/webm", ".mp3" => "audio/mpeg", ".webmanifest" => "application/manifest+json", _ => "application/octet-stream",
    };
}

public sealed class StaticSites
{
    private sealed record Entry(string File, long Length, string ETag, string Type, bool Immutable, string? Brotli, long BrotliLength) { public byte[]? Hot, HotBrotli; }
    private sealed record Index(string Dir, FrozenDictionary<string, Entry> Files);
    private readonly ConcurrentDictionary<string, Lazy<Index>> _index = new();
    private long _hotBytes;
    private const long HotBudget = 16 << 20;

    private static Index Build(string dir)
    {
        var files = new Dictionary<string, Entry>(StringComparer.Ordinal);
        // Folders may be links to each other in a circle, so there is an end to it.
        foreach (var name in Directory.EnumerateFiles(dir, "*", new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 30, AttributesToSkip = 0 }).Take(200_000))
        {
            var f = File.ResolveLinkTarget(name, false) is null ? name : Files.Real(name); // a link has a length of its own
            if (f.EndsWith(".br", StringComparison.Ordinal) && File.Exists(f[..^3]) || !File.Exists(f)) continue;
            var info = new FileInfo(f);
            var br = new FileInfo(f + ".br");
            using var s = File.OpenRead(f);
            var tag = "\"" + Convert.ToHexStringLower(SHA256.HashData(s))[..20] + "\"";
            files["/" + Path.GetRelativePath(dir, name).Replace('\\', '/')] = new Entry(f, info.Length, tag, StaticSite.TypeOf(f), Hashed(info.Name), br.Exists ? br.FullName : null, br.Exists ? br.Length : 0);
        }
        return new Index(dir, files.ToFrozenDictionary(StringComparer.Ordinal));
    }

    /// <summary>app-Bx81kQ2f.js or app.3f9a1c2e.css: the name changes with the content, so it can be cached forever.</summary>
    internal static bool Hashed(string name)
    {
        var stem = Path.GetFileNameWithoutExtension(name);
        var cut = stem.LastIndexOfAny(['.', '-']);
        if (cut < 0 || name.EndsWith(".html", StringComparison.Ordinal)) return false;
        var tail = stem.AsSpan(cut + 1);
        if (tail.Length is < 8 or > 64) return false;
        var digit = false; var upper = false;
        foreach (var c in tail) { if (!char.IsAsciiLetterOrDigit(c) && c != '_') return false; digit |= char.IsAsciiDigit(c); upper |= char.IsAsciiLetterUpper(c); }
        return digit || upper;
    }

    public async Task Serve(HttpContext ctx, string dir, string prefix)
    {
        if (!HttpMethods.IsGet(ctx.Request.Method) && !HttpMethods.IsHead(ctx.Request.Method)) { ctx.Response.StatusCode = 405; return; }
        if (!_index.TryGetValue(dir, out var lazy))
        {
            foreach (var stale in _index.Keys.Where(k => Path.GetDirectoryName(k) == Path.GetDirectoryName(dir) && k != dir)) _index.TryRemove(stale, out _);
            lazy = _index.GetOrAdd(dir, static d => new Lazy<Index>(() => Build(d)));
        }
        var files = lazy.Value.Files;
        var path = ctx.Request.Path.Value ?? "/";
        if (prefix.Length > 1) path = path[prefix.TrimEnd('/').Length..];
        if (path.Length == 0) path = "/";

        var status = 200;
        if (!files.TryGetValue(path, out var e) && !files.TryGetValue(path.TrimEnd('/') + "/index.html", out e) && !files.TryGetValue(path.TrimEnd('/') + ".html", out e))
        {
            if (files.TryGetValue("/404.html", out e)) status = 404;
            else if (Path.HasExtension(path) || !files.TryGetValue("/index.html", out e)) { ctx.Response.StatusCode = 404; return; } // otherwise: single-page app
        }

        var res = ctx.Response;
        res.Headers.ETag = e.ETag;
        res.Headers.CacheControl = e.Immutable ? "public, max-age=31536000, immutable" : "no-cache";
        res.Headers.XContentTypeOptions = "nosniff";
        if (e.Brotli is not null) res.Headers.Vary = "Accept-Encoding";
        if (status == 200 && ctx.Request.Headers.IfNoneMatch.ToString().Contains(e.ETag, StringComparison.Ordinal)) { res.StatusCode = 304; return; }
        res.StatusCode = status;
        res.ContentType = e.Type;

        var br = e.Brotli is not null && ctx.Request.Headers.AcceptEncoding.ToString().Contains("br", StringComparison.Ordinal);
        var (file, length) = br ? (e.Brotli!, e.BrotliLength) : (e.File, e.Length);
        if (br) res.Headers.ContentEncoding = "br";
        if (!br && ctx.Request.Headers.Range.ToString() is { Length: > 6 } range && Range(range, length) is var (from, count) && count > 0)
        {
            res.StatusCode = 206;
            res.Headers.ContentRange = $"bytes {from}-{from + count - 1}/{length}";
            res.ContentLength = count;
            if (HttpMethods.IsGet(ctx.Request.Method)) await res.SendFileAsync(file, from, count, ctx.RequestAborted);
            return;
        }
        res.Headers.AcceptRanges = "bytes";
        res.ContentLength = length;
        if (HttpMethods.IsHead(ctx.Request.Method)) return;
        var hot = br ? e.HotBrotli : e.Hot;
        if (hot is null && length <= 128 * 1024 && Interlocked.Read(ref _hotBytes) + length < HotBudget)
        {
            hot = await File.ReadAllBytesAsync(file, ctx.RequestAborted);
            Interlocked.Add(ref _hotBytes, length);
            if (br) e.HotBrotli = hot; else e.Hot = hot;
        }
        if (hot is not null) await res.Body.WriteAsync(hot, ctx.RequestAborted);
        else await res.SendFileAsync(file, 0, null, ctx.RequestAborted);
    }

    internal static (long From, long Count) Range(string header, long length)
    {
        if (!header.StartsWith("bytes=", StringComparison.Ordinal) || header.Contains(',')) return (0, 0);
        var parts = header[6..].Split('-');
        if (parts.Length != 2) return (0, 0);
        if (parts[0].Length == 0) return long.TryParse(parts[1], out var suffix) && suffix > 0 ? (Math.Max(0, length - suffix), Math.Min(suffix, length)) : (0, 0);
        if (!long.TryParse(parts[0], out var a) || a >= length) return (0, 0);
        var b = long.TryParse(parts[1], out var end) ? Math.Min(end, length - 1) : length - 1;
        return b < a ? (0, 0) : (a, b - a + 1);
    }
}
