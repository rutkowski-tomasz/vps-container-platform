using System.Diagnostics;
using System.Net;
using System.Text;
using Adjutant.Node;
using Yarp.ReverseProxy.Forwarder;

namespace Adjutant.Edge;

/// <summary>
/// The front door of a node. One handler, no middleware chain: route, wake if asleep, forward.
/// Any node can receive traffic for any service; if the replicas live elsewhere the request goes through
/// a pinned mutual-TLS gate to that node.
/// </summary>
public sealed class EdgeProxy(Runtimes runtimes, Reconciler reconciler, Gate gate, IHttpForwarder forwarder)
{
    private volatile RouteTable _routes = RouteTable.Empty;
    private volatile IReadOnlyDictionary<string, string> _acme = new Dictionary<string, string>();
    private readonly StaticSites _sites = new();
    private readonly AccessLog _access = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, RateLimiter> _limits = new();
    private string _self = "";

    public CertStore Certs { get; } = new();
    public AccessLog Access => _access;
    public int HttpsPort { get; set; } = 443;

    private readonly HttpMessageInvoker _local = new(new SocketsHttpHandler
    {
        UseProxy = false, UseCookies = false, AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.None,
        ActivityHeadersPropagator = null,
        ConnectTimeout = TimeSpan.FromSeconds(3),
        PooledConnectionIdleTimeout = TimeSpan.FromSeconds(60),
        EnableMultipleHttp2Connections = true,
    });

    private static readonly ForwarderRequestConfig Config = new() { ActivityTimeout = TimeSpan.FromMinutes(5), Version = HttpVersion.Version11, VersionPolicy = HttpVersionPolicy.RequestVersionExact };

    private sealed class Transformer : HttpTransformer
    {
        public static readonly Transformer Instance = new();
        public override async ValueTask TransformRequestAsync(HttpContext ctx, HttpRequestMessage proxy, string prefix, CancellationToken ct)
        {
            await base.TransformRequestAsync(ctx, proxy, prefix, ct);
            proxy.Headers.Host = ctx.Request.Host.Value;
            // Overwrite instead of append: a client must not be able to choose its own address.
            proxy.Headers.Remove("X-Forwarded-For");
            proxy.Headers.Remove("X-Forwarded-Proto");
            proxy.Headers.Remove("X-Forwarded-Host");
            proxy.Headers.Remove("X-Real-IP");
            proxy.Headers.Remove("Forwarded"); // the same claims in the standard's spelling
            proxy.Headers.Remove("X-Forwarded-Port");
            proxy.Headers.Remove("X-Forwarded-Prefix");
            var ip = ctx.Connection.RemoteIpAddress is { } a ? (a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a).ToString() : "";
            proxy.Headers.TryAddWithoutValidation("X-Forwarded-For", ip);
            proxy.Headers.TryAddWithoutValidation("X-Real-IP", ip);
            proxy.Headers.TryAddWithoutValidation("X-Forwarded-Proto", ctx.Request.Scheme);
            proxy.Headers.TryAddWithoutValidation("X-Forwarded-Host", ctx.Request.Host.Value);
        }
    }

    public void Load(NodeSpec spec)
    {
        _self = spec.NodeId;
        _routes = new RouteTable(spec.Routes);
        _acme = spec.AcmeTokens;
        foreach (var key in _limits.Keys) if (!spec.Routes.Any(r => r.RateLimit > 0 && r.LimitKey == key)) _limits.TryRemove(key, out _);
        Certs.Load(spec.Certs);
    }

    /// <summary>Handles the request, or returns false when it is meant for the control plane.</summary>
    public async Task<bool> Handle(HttpContext ctx)
    {
        Cloudflare.Unmask(ctx);
        var req = ctx.Request;
        var path = req.Path.Value ?? "/";
        var host = req.Host.Host;

        if (!req.IsHttps && path.StartsWith("/.well-known/acme-challenge/", StringComparison.Ordinal))
        {
            if (_acme.TryGetValue(path[28..], out var answer)) { ctx.Response.ContentType = "text/plain"; await ctx.Response.WriteAsync(answer); return true; }
        }

        var route = _routes.Match(host, path);
        if (route is null) { await Page(ctx, 404, "Nothing is published here", "This server is up, but no service uses this address."); return true; }
        if (!req.IsHttps && Certs.Has(host))
        {
            ctx.Response.StatusCode = 308;
            ctx.Response.Headers.Location = $"https://{host}{(HttpsPort == 443 ? "" : ":" + HttpsPort)}{req.PathBase}{req.Path}{req.QueryString}";
            return true;
        }
        if (req.IsHttps) ctx.Response.Headers.StrictTransportSecurity = "max-age=31536000";
        if (route.Panel) return false;
        // Before the password check, so that it also slows down guessing.
        if (route.RateLimit > 0 && _limits.GetOrAdd(route.LimitKey, static _ => new RateLimiter()).Take(RateLimiter.Client(ctx.Connection.RemoteIpAddress), route.RateLimit, Environment.TickCount64) is > 0 and var wait)
        {
            ctx.Response.StatusCode = 429;
            ctx.Response.Headers.RetryAfter = ((wait + 999) / 1000).ToString();
            ctx.Response.Headers.CacheControl = "no-store";
            _access.Add(route.ServiceId!, req.Method, path, 429, 0, false);
            await ctx.Response.WriteAsync("Too many requests. Slow down a little.\n");
            return true;
        }
        if (route.BasicAuth is { } auth && !Authorised(ctx, auth))
        {
            ctx.Response.StatusCode = 401;
            ctx.Response.Headers.WWWAuthenticate = "Basic realm=\"private\"";
            return true;
        }
        if (route.RedirectTo is { } to)
        {
            ctx.Response.StatusCode = 308;
            ctx.Response.Headers.Location = to.Contains("://", StringComparison.Ordinal) ? to : $"{req.Scheme}://{to}{req.Path}{req.QueryString}";
            return true;
        }

        var rt = runtimes.For(route.ServiceId!);
        rt.Touch();
        var start = Stopwatch.GetTimestamp();
        var woke = false;
        try
        {
            var workload = reconciler.Spec.Workloads.FirstOrDefault(w => w.ServiceId == rt.Id);
            if (workload is { Kind: ServiceKind.Static, Stopped: false } && (rt.Serving is not null || await rt.Hold(TimeSpan.FromSeconds(10), ctx.RequestAborted, files: true))) await _sites.Serve(ctx, reconciler.SiteDir(rt.Id, workload.Site!), route.PathPrefix);
            else if (workload is not null) woke = await Local(ctx, rt, route);
            else await Remote(ctx, route);
        }
        finally
        {
            var ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            // Wake-ups are reported on their own; folding them into p95 would hide real latency.
            if (!woke) rt.Record(ms, ctx.Response.StatusCode >= 500, 0);
            _access.Add(rt.Id, req.Method, path, ctx.Response.StatusCode, ms, woke);
        }
        return true;
    }

    private async Task<bool> Local(HttpContext ctx, ServiceRuntime rt, Route route)
    {
        var woke = false;
        if (rt.Endpoints.Length == 0)
        {
            if (rt.State == RunState.Asleep) { woke = true; if (!await rt.Wake(reconciler.Wake)) { await Unavailable(ctx, rt); return true; } }
            else if (!await rt.Hold(TimeSpan.FromSeconds(10), ctx.RequestAborted)) { await Unavailable(ctx, rt); return false; }
        }
        Backend? last = null;
        var repeats = 0;
        var firstTry = Stopwatch.GetTimestamp();
        for (var attempt = 0; Stopwatch.GetElapsedTime(firstTry) < TimeSpan.FromSeconds(8); attempt++)
        {
            var ep = rt.Pick(route.ComposeService, last);
            if (ep is null) { if (attempt == 0 && rt.Endpoints.Length > 0) break; await Task.Delay(50, ctx.RequestAborted); continue; }
            last = ep;
            Interlocked.Increment(ref ep.InFlight);
            ForwarderError error;
            try { error = await forwarder.SendAsync(ctx, ep.Prefix(route.Port), _local, Config, Transformer.Instance); }
            finally { Interlocked.Decrement(ref ep.InFlight); rt.Touch(); }
            if (error == ForwarderError.None) return woke;
            if (!MayRepeat(ctx, error, ref repeats)) return woke;
            Volatile.Write(ref ep.BadUntil, Stopwatch.GetTimestamp() + 5 * Stopwatch.Frequency);
            ctx.Response.Clear();
            // Every replica was tried: it is probably restarting after a crash, which takes about a second.
            if (attempt + 1 >= rt.Endpoints.Length) { last = null; await Task.Delay(Math.Min(400, 50 << Math.Min(attempt, 3)), ctx.RequestAborted); }
        }
        await Unavailable(ctx, rt);
        return woke;
    }

    private async Task Remote(HttpContext ctx, Route route)
    {
        // Prefer a stable order per client so sessions tend to stay on one node.
        var candidates = route.Nodes.Where(n => n != _self && gate.Knows(n)).ToArray();
        var offset = candidates.Length == 0 ? 0 : (int)((uint)(ctx.Connection.RemoteIpAddress?.GetHashCode() ?? 0) % (uint)candidates.Length);
        var repeats = 0;
        var start = Stopwatch.GetTimestamp();
        for (var i = 0; candidates.Length > 0 && (i < candidates.Length || Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(5)); i++)
        {
            var node = candidates[(offset + i) % candidates.Length];
            if (gate.Suspect(node) && candidates.Any(n => !gate.Suspect(n))) continue;
            // Everybody was asked: the service is probably between two containers or two servers.
            if (i >= candidates.Length) await Task.Delay(100, ctx.RequestAborted);
            var error = await forwarder.SendAsync(ctx, gate.Prefix(route.ServiceId!, route.ComposeService, route.Port), gate.Invoker(node), Config, Transformer.Instance);
            if (error == ForwarderError.None || !MayRepeat(ctx, error, ref repeats)) return;
            ctx.Response.Clear();
        }
        await Page(ctx, 503, "This service is not running yet", "No server is currently able to answer for it. Try again in a moment.", retry: true);
    }

    /// <summary>
    /// A request nobody has seen yet can go to somebody else. One that was sent and then lost with its server can too,
    /// once, but only when asking twice is harmless.
    /// </summary>
    private static bool MayRepeat(HttpContext ctx, ForwarderError error, ref int repeats)
    {
        if (ctx.Response.HasStarted || ctx.RequestAborted.IsCancellationRequested) return false;
        if (ctx.GetForwarderErrorFeature()?.Exception is HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError }) return true;
        var m = ctx.Request.Method;
        return error == ForwarderError.Request && (HttpMethods.IsGet(m) || HttpMethods.IsHead(m) || HttpMethods.IsOptions(m)) && ctx.Request.ContentLength is null or 0 && repeats++ == 0;
    }

    private static Task Unavailable(HttpContext ctx, ServiceRuntime rt) => rt.State switch
    {
        RunState.Stopped => Page(ctx, 503, "This service is stopped", "Its owner turned it off."),
        RunState.Failed => Page(ctx, 503, "This service is not running", "The last release did not start. The owner can see why in Adjutant."),
        _ => Page(ctx, 503, "This service is starting", "It should answer in a few seconds.", retry: true),
    };

    private static bool Authorised(HttpContext ctx, string expected)
    {
        var h = ctx.Request.Headers.Authorization.ToString();
        if (!h.StartsWith("Basic ", StringComparison.Ordinal)) return false;
        try
        {
            var pair = Encoding.UTF8.GetString(Convert.FromBase64String(h[6..])).Split(':', 2);
            var want = expected.Split(':', 2);
            return pair.Length == 2 && Secrets.Same(pair[0], want[0]) & Secrets.Same(Secrets.Sha256(pair[1]), want[1]);
        }
        catch (FormatException) { return false; }
    }

    private static async Task Page(HttpContext ctx, int status, string title, string detail, bool retry = false)
    {
        if (ctx.Response.HasStarted) return;
        ctx.Response.StatusCode = status;
        ctx.Response.Headers.CacheControl = "no-store";
        if (retry) ctx.Response.Headers.RetryAfter = "3";
        if (!ctx.Request.Headers.Accept.ToString().Contains("text/html", StringComparison.Ordinal)) { ctx.Response.ContentType = "text/plain; charset=utf-8"; await ctx.Response.WriteAsync($"{title}. {detail}\n"); return; }
        ctx.Response.ContentType = "text/html; charset=utf-8";
        await ctx.Response.WriteAsync($$"""
            <!doctype html><meta charset=utf-8><meta name=viewport content="width=device-width">{{(retry ? "<meta http-equiv=refresh content=3>" : "")}}<title>{{title}}</title>
            <style>html{color-scheme:light dark}body{margin:0;min-height:100vh;display:grid;place-content:center;padding:24px;font:17px/1.5 system-ui;background:light-dark(#f3f8f9,#10272f);color:light-dark(#10272f,#e6f3f5)}h1{font-size:26px;font-weight:500;margin:0 0 6px}p{margin:0;opacity:.75;max-width:46ch}</style>
            <h1>{{title}}</h1><p>{{detail}}</p>
            """);
    }
}

/// <summary>The last few hundred requests per service, in memory only. Enough to answer "what just failed?".</summary>
public sealed class AccessLog
{
    public readonly record struct Entry(long At, string Method, string Path, int Status, float Ms, bool Woke);
    private const int Size = 256;
    private sealed class Ring { public readonly Entry[] Items = new Entry[Size]; public int Next; }
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Ring> _rings = new();

    public void Add(string service, string method, string path, int status, double ms, bool woke)
    {
        var r = _rings.GetOrAdd(service, static _ => new Ring());
        var i = (uint)Interlocked.Increment(ref r.Next) - 1;
        r.Items[i % Size] = new Entry(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), method, path.Length > 200 ? path[..200] : path, status, (float)ms, woke);
    }

    public List<Entry> Recent(string service, int count, bool errorsOnly)
    {
        if (!_rings.TryGetValue(service, out var r)) return [];
        return [.. r.Items.Where(e => e.At > 0 && (!errorsOnly || e.Status >= 400)).OrderByDescending(e => e.At).Take(count)];
    }
}
