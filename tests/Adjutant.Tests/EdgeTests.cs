using System.Net;
using Adjutant.Edge;
using Adjutant.Node;

namespace Adjutant.Tests;

public class RouteTableTests
{
    private static Route R(string host, string path = "/", string? id = null) => new() { Host = host, PathPrefix = path, ServiceId = id ?? host + path };
    private static readonly RouteTable Table = new([R("a.example"), R("a.example", "/api"), R("a.example", "/api/v2/"), R("*.b.example"), R("*.deep.b.example"), R("x.b.example", "/only"), R("Case.Example")]);

    [Theory]
    [InlineData("a.example", "/", "a.example/")]
    [InlineData("A.EXAMPLE", "/", "a.example/")]
    [InlineData("a.example", "/api", "a.example/api")]
    [InlineData("a.example", "/api/x", "a.example/api")]
    [InlineData("a.example", "/apiary", "a.example/")]
    [InlineData("a.example", "/API", "a.example/")]
    [InlineData("a.example", "/api/v2/x", "a.example/api/v2/")]
    [InlineData("a.example", "/api/v2", "a.example/api/v2/")]
    [InlineData("a.example", "/api/v22", "a.example/api")]
    [InlineData("any.b.example", "/", "*.b.example/")]
    [InlineData("two.levels.b.example", "/", "*.b.example/")]
    [InlineData("q.deep.b.example", "/", "*.deep.b.example/")]
    [InlineData("x.b.example", "/only/this", "x.b.example/only")]
    [InlineData("case.example", "/", "Case.Example/")]
    public void Finds_the_most_specific_route(string host, string path, string id) => Assert.Equal(id, Table.Match(host, path)?.ServiceId);

    [Theory]
    [InlineData("b.example", "/")] [InlineData("evil-a.example", "/")] [InlineData("", "/")] [InlineData("a.example.evil", "/")] [InlineData("x.b.example", "/")]
    public void Unknown_addresses_have_no_route(string host, string path) => Assert.Null(Table.Match(host, path));
}

public class RateLimiterTests
{
    private const int PerMinute = 60;

    [Fact]
    public void Lets_a_minutes_worth_through_at_once_then_refills_steadily()
    {
        var l = new RateLimiter();
        for (var i = 0; i < PerMinute; i++) Assert.Equal(0, l.Take(7, PerMinute, 1000));
        Assert.Equal(1000, l.Take(7, PerMinute, 1000));
        Assert.Equal(1, l.Take(7, PerMinute, 1999));
        Assert.Equal(0, l.Take(7, PerMinute, 2000));
        Assert.Equal(1000, l.Take(7, PerMinute, 2000));
        // Refused calls cost nothing: after a quiet half minute there is room for exactly thirty.
        for (var i = 0; i < 30; i++) Assert.Equal(0, l.Take(7, PerMinute, 32_000));
        Assert.NotEqual(0, l.Take(7, PerMinute, 32_000));
    }

    [Fact]
    public void Clients_do_not_share_a_budget()
    {
        var l = new RateLimiter();
        while (l.Take(1, PerMinute, 0) == 0) { }
        Assert.Equal(0, l.Take(2, PerMinute, 0));
    }

    [Fact]
    public void Ipv6_customers_are_counted_by_their_64()
    {
        ulong C(string ip) => RateLimiter.Client(IPAddress.Parse(ip));
        Assert.Equal(C("2001:db8:1:2::1"), C("2001:db8:1:2:ffff:ffff:ffff:ffff"));
        Assert.NotEqual(C("2001:db8:1:2::1"), C("2001:db8:1:3::1"));
        Assert.Equal(C("192.0.2.7"), C("::ffff:192.0.2.7"));
        Assert.NotEqual(C("192.0.2.7"), C("192.0.2.8"));
        Assert.Equal(0UL, RateLimiter.Client(null));
    }

    [Fact]
    public void A_full_table_blames_nobody_for_others()
    {
        var l = new RateLimiter();
        for (ulong c = 1; c <= 200_000; c++) Assert.Equal(0, l.Take(c, PerMinute, 0));
        Assert.Equal(0, l.Take(999_999_999, PerMinute, 0));
        // And once they are gone, the table counts again.
        for (var i = 0; i < PerMinute; i++) Assert.Equal(0, l.Take(5, PerMinute, 200_000));
        Assert.NotEqual(0, l.Take(5, PerMinute, 200_000));
    }
}

public class RuntimeTests
{
    [Fact]
    public void Picks_the_least_busy_replica_and_avoids_one_that_just_failed()
    {
        var rt = new ServiceRuntime("s") { Endpoints = [new("a", null, "1", 80) { InFlight = 5 }, new("b", null, "2", 80) { InFlight = 1 }, new("c", null, "3", 80) { InFlight = 3 }] };
        Assert.Equal("b", rt.Pick(null)!.ContainerId);
        rt.Endpoints[1].BadUntil = long.MaxValue;
        Assert.Equal("c", rt.Pick(null)!.ContainerId);
        Assert.Equal("a", rt.Pick(null, rt.Endpoints[2])!.ContainerId);
        Assert.Null(rt.Pick("web"));
    }

    [Fact]
    public async Task Many_requests_share_one_wake_up()
    {
        var rt = new ServiceRuntime("s");
        var starts = 0;
        var go = new TaskCompletionSource<bool>();
        var all = Enumerable.Range(0, 50).Select(_ => rt.Wake(_ => { Interlocked.Increment(ref starts); return go.Task; })).ToList();
        go.SetResult(true);
        Assert.All(await Task.WhenAll(all), Assert.True);
        Assert.Equal(1, starts);
    }

    [Fact]
    public void Latency_quantiles_come_from_the_right_bucket()
    {
        var rt = new ServiceRuntime("s");
        for (var i = 0; i < 95; i++) rt.Record(10, false, 0);
        for (var i = 0; i < 5; i++) rt.Record(1000, true, 0);
        var (rps, err, p50, p95) = rt.Drain(10);
        Assert.Equal(10, rps);
        Assert.Equal(5, err);
        Assert.InRange(p50, 10, 13.5);
        Assert.InRange(p95, 10, 13.5);
        Assert.Equal((0, 0, 0, 0), rt.Drain(10));
    }
}
