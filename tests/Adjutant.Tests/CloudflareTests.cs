using System.Net;
using Adjutant.Edge;
using Microsoft.AspNetCore.Http;

namespace Adjutant.Tests;

public class CloudflareTests
{
    [Theory]
    [InlineData("104.16.1.2", "203.0.113.9", "203.0.113.9")]
    [InlineData("::ffff:172.71.0.4", "2001:db8::1", "2001:db8::1")]
    [InlineData("2606:4700::1234", "203.0.113.9", "203.0.113.9")]
    [InlineData("198.51.100.7", "203.0.113.9", "198.51.100.7")] // anybody can send the header
    [InlineData("2001:db8::7", "203.0.113.9", "2001:db8::7")]
    [InlineData("104.16.1.2", "", "104.16.1.2")]
    [InlineData("104.16.1.2", "nonsense", "104.16.1.2")]
    public void Only_cloudflare_may_say_who_the_visitor_is(string from, string says, string expected)
    {
        var ctx = new DefaultHttpContext();
        ctx.Connection.RemoteIpAddress = IPAddress.Parse(from);
        ctx.Request.Headers["CF-Connecting-IP"] = says;
        Adjutant.Edge.Cloudflare.Unmask(ctx);
        Assert.Equal(IPAddress.Parse(expected), ctx.Connection.RemoteIpAddress);
    }
}
