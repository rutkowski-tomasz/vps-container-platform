using System.Formats.Tar;
using System.IO.Compression;
using System.Text.Json;

namespace Adjutant.Node;

public static class Archive
{
    /// <summary>TarFile rejects entries and links that would land outside the target.</summary>
    public static async Task Unpack(string tarGz, string into, CancellationToken ct)
    {
        await using var f = File.OpenRead(tarGz);
        await using var gz = new GZipStream(f, CompressionMode.Decompress);
        await TarFile.ExtractToDirectoryAsync(gz, into, overwriteFiles: true, ct);
    }

    public static async Task Pack(string dir, string tarGz, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(tarGz)!);
        await using var f = File.Create(tarGz);
        await using var gz = new GZipStream(f, CompressionLevel.Fastest);
        await TarFile.CreateFromDirectoryAsync(dir, gz, includeBaseDirectory: false, ct);
    }
}

/// <summary>Materialises a rendered stack: {"compose": {...}, "env": {...}, "files": {"relative/path": "content"}}.</summary>
public static class StackFiles
{
    public static void Write(string bundle, string dir)
    {
        using var doc = JsonDocument.Parse(bundle);
        var root = doc.RootElement;
        Files.WritePrivate(Path.Combine(dir, "compose.json"), root.GetProperty("compose").GetRawText());
        var env = root.TryGetProperty("env", out var e) ? string.Concat(e.EnumerateObject().Select(p => $"{p.Name}='{p.Value.GetString()!.Replace("'", "\\'")}'\n")) : "";
        Files.WritePrivate(Path.Combine(dir, ".env"), env);
        if (!root.TryGetProperty("files", out var files)) return;
        foreach (var p in files.EnumerateObject())
        {
            var path = Files.Under(dir, p.Name);
            if (p.Value.ValueKind == JsonValueKind.Null) { Directory.CreateDirectory(path); continue; }
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (Directory.Exists(path)) continue;
            File.WriteAllText(path, p.Value.GetString());
            File.SetUnixFileMode(path, (UnixFileMode)Convert.ToInt32("755", 8));
        }
    }
}
