using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using Adjutant.Edge;
using Adjutant.Node;
using Adjutant.Server;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Yarp.ReverseProxy.Forwarder;

[assembly: System.Runtime.Versioning.SupportedOSPlatform("linux")]

namespace Adjutant;

public sealed record HostOptions(string DataDir, int Http, int Https, int Panel, int Link, bool Plain, string? Ip);

/// <summary>Assembles one process: the edge on ports 80 and 443, and on the first server also the control plane.</summary>
public static class App
{
    public const string Version = "0.1.0";
    /// <summary>Fingerprint nodes pin when they join.</summary>
    public static string? PanelFingerprint { get; private set; }

    public static async Task<int> Serve(HostOptions o, Membership? membership)
    {
        // Empty on purpose: the other builders look for appsettings.json and watch everything below the working directory for changes to it.
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions { ContentRootPath = "/" });
        builder.WebHost.UseKestrelCore();
        builder.Services.AddHttpForwarder();
        builder.Services.Configure<Microsoft.Extensions.Hosting.HostOptions>(h => h.ShutdownTimeout = TimeSpan.FromSeconds(12)); // for requests in flight
        builder.WebHost.UseKestrelHttpsConfiguration();
        CertStore? certs = null;
        var inherited = Systemd.Sockets();
        Directory.CreateDirectory(o.DataDir);
        var identity = Certs.LoadOrCreate(Path.Combine(o.DataDir, "panel.pfx"), "adjutant");
        PanelFingerprint = o.Plain ? null : Certs.Fingerprint(identity);

        builder.WebHost.ConfigureKestrel(k =>
        {
            k.AddServerHeader = false;
            k.Limits.MaxRequestBodySize = null; // apps set their own limits; the panel sets one per route
            k.Limits.MaxRequestHeadersTotalSize = 64 * 1024;
            k.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(20);
            k.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(75);
            k.Limits.Http2.MaxStreamsPerConnection = 256;
            k.Limits.Http2.KeepAlivePingDelay = TimeSpan.FromSeconds(60);
            void Tls(ListenOptions l) => l.UseHttps(new TlsHandshakeCallbackOptions { OnConnection = ctx => ValueTask.FromResult(certs!.Select(ctx.ClientHelloInfo.ServerName)), HandshakeTimeout = TimeSpan.FromSeconds(10) });
            void Listen(string name, int port, Action<ListenOptions> configure)
            {
                if (inherited.TryGetValue(name, out var fd)) k.ListenHandle(fd, configure);
                else if (port > 0) k.ListenAnyIP(port, configure);
            }
            Listen("http", o.Http, l => l.Protocols = HttpProtocols.Http1);
            Listen("https", o.Https, l => { l.Protocols = HttpProtocols.Http1AndHttp2; Tls(l); });
            if (membership is null) Listen("panel", o.Panel, l => { l.Protocols = o.Plain ? HttpProtocols.Http1 : HttpProtocols.Http1AndHttp2; if (!o.Plain) Tls(l); });
        });

        await using var app = builder.Build();
        var ports = new EdgePorts(o.Http, o.Https, o.Link, o.Ip);
        Control? control = null;
        Panel? panel = null;
        NodeHost node;
        if (membership is null)
        {
            control = new Control(new ControlOptions { DataDir = o.DataDir, Ports = ports, PanelPort = o.Panel, PanelTls = !o.Plain }, o.Plain ? null : Certs.KeyPin(identity));
            panel = new Panel(control);
            node = control.Local;
        }
        else node = new NodeHost(Path.Combine(o.DataDir, "node"), new RemoteBlobs(membership), ports);

        var edge = new EdgeProxy(node.Runtimes, node.Reconciler, node.Gate, app.Services.GetRequiredService<IHttpForwarder>()) { HttpsPort = o.Https };
        edge.Certs.SetFallback(identity);
        certs = edge.Certs;
        node.AttachEdge(edge);
        node.Quit = app.Lifetime.StopApplication;
        if (inherited.TryGetValue("link", out var link)) node.LinkSocket = new System.Net.Sockets.SafeSocketHandle((nint)link, true);

        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(20), KeepAliveTimeout = TimeSpan.FromSeconds(20) });
        // Apps are served from the last known plan at once; the control room answers when it knows its own server again.
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.Run(async ctx =>
        {
            // Open WebSockets would hold up a restart until the timeout; their clients reconnect anyway.
            if (ctx.WebSockets.IsWebSocketRequest) ctx.RequestAborted = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted, app.Lifetime.ApplicationStopping).Token;
            if (panel is not null && ctx.Connection.LocalPort == o.Panel) { await ready.Task.WaitAsync(ctx.RequestAborted); await panel.Handle(ctx); return; }
            if (await edge.Handle(ctx)) return;
            if (panel is not null) { await ready.Task.WaitAsync(ctx.RequestAborted); await panel.Handle(ctx); }
            else ctx.Response.Redirect(membership!.Url, false);
        });

        await app.StartAsync();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(app.Lifetime.ApplicationStopping);
        if (control is not null)
        {
            await control.Start(stop.Token);
            ready.SetResult();
            Log.Info("adj", $"control plane {Version} at {control.PanelUrl()}");
            if (panel!.Auth.SetupToken is { } code) Log.Info("adj", $"finish the setup at {control.PanelUrl()}/#setup={code}");
        }
        else
        {
            node.Start();
            _ = new AgentLink(node, membership!).Run(stop.Token);
            Log.Info("adj", $"node agent {Version}, control plane {membership!.Url}");
        }
        Systemd.Notify("READY=1");
        _ = Systemd.Watchdog(stop.Token);
        await app.WaitForShutdownAsync();
        await stop.CancelAsync();
        if (control is not null) await control.DisposeAsync(); else await node.DisposeAsync();
        return 0;
    }

}

/// <summary>The few bytes of the systemd protocol we need.</summary>
public static class Systemd
{
    /// <summary>Listening sockets systemd opened for us, by FileDescriptorName.</summary>
    public static Dictionary<string, ulong> Sockets()
    {
        var found = new Dictionary<string, ulong>();
        if (Environment.GetEnvironmentVariable("LISTEN_PID") != Environment.ProcessId.ToString() || !int.TryParse(Environment.GetEnvironmentVariable("LISTEN_FDS"), out var n)) return found;
        var names = (Environment.GetEnvironmentVariable("LISTEN_FDNAMES") ?? "").Split(':');
        for (var i = 0; i < n && i < names.Length; i++) found[names[i]] = (ulong)(3 + i);
        // Children (docker, git) must not think these are for them.
        foreach (var v in new[] { "LISTEN_PID", "LISTEN_FDS", "LISTEN_FDNAMES" }) Environment.SetEnvironmentVariable(v, null);
        return found;
    }

    public static void Notify(string state)
    {
        if (Environment.GetEnvironmentVariable("NOTIFY_SOCKET") is not { Length: > 0 } path) return;
        try
        {
            using var s = new Socket(AddressFamily.Unix, SocketType.Dgram, ProtocolType.Unspecified);
            s.Connect(new UnixDomainSocketEndPoint(path[0] == '@' ? "\0" + path[1..] : path));
            s.Send(System.Text.Encoding.UTF8.GetBytes(state));
        }
        catch (SocketException e) { Log.Warn("systemd", e.Message); }
    }

    public static async Task Watchdog(CancellationToken ct)
    {
        if (!long.TryParse(Environment.GetEnvironmentVariable("WATCHDOG_USEC"), out var usec)) return;
        // Runs on the thread pool like everything else: if that is stuck, this stops and systemd restarts us.
        try { while (true) { await Task.Delay(TimeSpan.FromMicroseconds(usec / 3.0), ct); Notify("WATCHDOG=1"); } } catch (OperationCanceledException) { }
    }
}
