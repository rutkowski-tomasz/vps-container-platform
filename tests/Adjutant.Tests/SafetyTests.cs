using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using Adjutant.Node;
using Adjutant.Edge;
using Adjutant.Server;

namespace Adjutant.Tests;

/// <summary>Files that somebody else wrote: repositories, uploads and build output.</summary>
public sealed class SafetyTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("adj-safety").FullName;
    private string In => Path.Combine(_dir, "in");
    public SafetyTests() { Directory.CreateDirectory(In); File.WriteAllText(Path.Combine(_dir, "secret"), "host"); }
    public void Dispose() => Directory.Delete(_dir, true);

    private static TarEntry Dir(string n) => new PaxTarEntry(TarEntryType.Directory, n);
    private static TarEntry Link(string n, string to, TarEntryType t = TarEntryType.SymbolicLink) => new PaxTarEntry(t, n) { LinkName = to };
    private static TarEntry File_(string n, string text = "x") => new PaxTarEntry(TarEntryType.RegularFile, n) { DataStream = new MemoryStream(Encoding.UTF8.GetBytes(text)) };

    private async Task Unpack(params TarEntry[] entries)
    {
        var tar = Path.Combine(_dir, "a.tgz");
        using (var gz = new GZipStream(File.Create(tar), CompressionLevel.Fastest)) using (var w = new TarWriter(gz)) foreach (var e in entries) w.WriteEntry(e);
        await Archive.Unpack(tar, In, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Unpacks_what_is_ordinary()
    {
        await Unpack(Dir("a/"), File_("a/b.txt", "one"), File_("c/d/e.txt", "two"), Link("a/l", "../c/d"), Link("h", "a/b.txt", TarEntryType.HardLink), File_("a/b.txt", "three"));
        Assert.Equal("three", File.ReadAllText(Path.Combine(In, "a/b.txt")));
        Assert.Equal("two", File.ReadAllText(Path.Combine(In, "a/l/e.txt")));
        Assert.Equal("one", File.ReadAllText(Path.Combine(In, "h")));
        Assert.Equal(0, Files.CutLinks(In));
    }

    [Fact]
    public async Task Never_writes_through_a_link_that_leads_out()
    {
        await Assert.ThrowsAsync<Refusal>(() => Unpack(File_("../evil")));
        await Assert.ThrowsAsync<Refusal>(() => Unpack(Link("out", ".."), File_("out/evil")));
        // Each of these looks harmless as text: up -> the root, and out -> "a/b/c".
        await Assert.ThrowsAsync<Refusal>(() => Unpack(Dir("a/b/c/"), Link("a/b/c/up", "../../.."), Link("out2", "a/b/c/up/.."), File_("out2/evil")));
        await Assert.ThrowsAsync<Refusal>(() => Unpack(Link("out3", ".."), Link("copy", "out3/secret", TarEntryType.HardLink)));
        await Unpack(Link("file", "../secret"), File_("file", "mine"));
        Assert.Equal("host", File.ReadAllText(Path.Combine(_dir, "secret")));
        Assert.False(File.Exists(Path.Combine(_dir, "evil")));
    }

    [Fact]
    public async Task Links_out_of_a_site_are_cut_before_it_is_served()
    {
        await Unpack(File_("index.html"), Link("ok.html", "index.html"), Link("passwd", "/etc/passwd"), Dir("a/"), Link("a/up", ".."), Link("etc", "a/up/../../../../../../etc"));
        Assert.Equal(2, Files.CutLinks(In));
        Assert.True(File.Exists(Path.Combine(In, "ok.html")));
        Assert.Throws<Refusal>(() => Files.Within(In, "../secret"));
    }

    [Fact]
    public void A_folder_that_is_a_link_is_not_a_way_out()
    {
        File.CreateSymbolicLink(Path.Combine(In, "app"), "/etc");
        File.CreateSymbolicLink(Path.Combine(In, "loop"), "loop");
        Assert.Throws<Refusal>(() => Files.Within(In, "app"));
        Assert.Throws<Refusal>(() => Files.Within(In, "app/passwd"));
        Assert.Throws<Refusal>(() => Files.Within(In, "loop"));
        Assert.Equal(Path.Combine(In, "not/there/yet"), Files.Within(In, "not/there/yet"));
    }

    [Fact]
    public void A_double_slash_does_not_get_around_a_protected_path()
    {
        var t = new RouteTable([new Route { Host = "a.dev", ServiceId = "x" }, new Route { Host = "a.dev", PathPrefix = "/admin", ServiceId = "x", BasicAuth = "u:h" }]);
        foreach (var path in new[] { "/admin", "//admin", "/admin//", "///admin/x" }) Assert.NotNull(t.Match("a.dev", path)!.BasicAuth);
        Assert.Null(t.Match("a.dev", "//")!.BasicAuth);
    }

    [Fact]
    public async Task Compose_does_not_inherit_our_environment()
    {
        Environment.SetEnvironmentVariable("ADJ_TEST_SECRET", "s3cret");
        var r = await Proc.Run("sh", ["-c", "echo \"[$ADJ_TEST_SECRET]\"; command -v ls"], env: new Dictionary<string, string> { ["ADJ_TEST_SECRET"] = "" }, ct: TestContext.Current.CancellationToken);
        Assert.StartsWith("[]", r.Out);
        Assert.True(r.Ok);
    }
}
