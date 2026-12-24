using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Net.Security;
using System.Net.WebSockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Adjutant.Cli;

/// <summary>Knows which control plane to talk to and how to prove who we are.</summary>
public sealed class Remote : IDisposable
{
    public required string Url { get; init; }
    public required string Token { get; init; }
    public string? Pin { get; init; }
    private HttpClient? _http;

    private static string ConfigFile => Path.Combine(Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config"), "adjutant", "cli.json");

    public static Remote Open()
    {
        if (Environment.GetEnvironmentVariable("ADJ_URL") is { Length: > 0 } url && Environment.GetEnvironmentVariable("ADJ_TOKEN") is { Length: > 0 } token) return new Remote { Url = url.TrimEnd('/'), Token = token, Pin = Environment.GetEnvironmentVariable("ADJ_PIN") };
        if (File.Exists(ConfigFile))
        {
            var d = JsonSerializer.Deserialize(File.ReadAllText(ConfigFile), J.Wire.DictionaryStringString)!;
            return new Remote { Url = d["url"], Token = d["token"], Pin = d.GetValueOrDefault("pin") };
        }
        var data = Environment.GetEnvironmentVariable("ADJ_DATA") ?? "/var/lib/adjutant";
        try
        {
            var local = Path.Combine(data, "local-token");
            if (File.Exists(local))
            {
                var pfx = Path.Combine(data, "panel.pfx");
                var plain = File.Exists(Path.Combine(data, "plain"));
                return new Remote { Url = $"{(plain ? "http" : "https")}://127.0.0.1:{Environment.GetEnvironmentVariable("ADJ_PANEL_PORT") ?? "7700"}", Token = File.ReadAllText(local).Trim(), Pin = plain ? null : Certs.Fingerprint(X509CertificateLoader.LoadPkcs12FromFile(pfx, null)) };
            }
        }
        catch (UnauthorizedAccessException) { throw new Refusal("Run this with sudo, or connect with: adj login https://your-server:7700"); }
        throw new Refusal("Not connected yet. Run: adj login https://your-server:7700");
    }

    public void Save()
    {
        var d = new Dictionary<string, string> { ["url"] = Url, ["token"] = Token };
        if (Pin is not null) d["pin"] = Pin;
        Directory.CreateDirectory(Path.GetDirectoryName(ConfigFile)!);
        Files.WritePrivate(ConfigFile, JsonSerializer.Serialize(d, J.Wire.DictionaryStringString));
    }

    private bool Trust(object _, X509Certificate? cert, X509Chain? __, SslPolicyErrors e) => Certs.Trusted(cert, e, Pin);

    public HttpClient Http => _http ??= Make();
    private HttpClient Make()
    {
        var local = Url.Contains("127.0.0.1", StringComparison.Ordinal);
        var h = new HttpClient(new SocketsHttpHandler { SslOptions = { RemoteCertificateValidationCallback = Trust }, UseProxy = !local }) { Timeout = TimeSpan.FromMinutes(30), BaseAddress = new Uri(Url) };
        h.DefaultRequestHeaders.Add("Authorization", "Bearer " + Token);
        return h;
    }

    public async Task<(bool Ok, bool Pending, string Body)> Call(string action, JsonObject args, bool json = false, double patience = 0)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, $"/api/{action}?patience={patience}") { Content = new StringContent(args.ToJsonString(), Encoding.UTF8, "application/json") };
        req.Headers.Accept.ParseAdd(json ? "application/json" : "text/plain");
        using var res = await Http.SendAsync(req);
        return (res.IsSuccessStatusCode, res.StatusCode == HttpStatusCode.Accepted, await res.Content.ReadAsStringAsync());
    }

    public async Task<JsonNode?> Data(string action, JsonObject args)
    {
        var (ok, _, body) = await Call(action, args, true);
        var j = JsonNode.Parse(body);
        return ok ? j?["data"] : throw new Refusal(j?["error"]?.GetValue<string>() ?? body);
    }

    public async Task<ClientWebSocket> Live(CancellationToken ct)
    {
        var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("Authorization", "Bearer " + Token);
        ws.Options.RemoteCertificateValidationCallback = Trust;
        if (Url.Contains("127.0.0.1", StringComparison.Ordinal)) ws.Options.Proxy = null;
        await ws.ConnectAsync(new Uri(Url.Replace("http", "ws", StringComparison.Ordinal) + "/api/live"), ct);
        return ws;
    }

    public void Dispose() => _http?.Dispose();
}

public static class Commands
{
    private const string Help = """
        adj, the Adjutant command line

          adj ls [project]                 services and their state
          adj up [folder] [--name n]       upload a folder, build it, give it an address
          adj deploy <service>             build and release the current source
          adj logs <service> [-f]          read or follow output
          adj shell <service>              open a terminal in the container
          adj ask "what needs me?"         say it in plain words
          adj why <service>                find out what is wrong
          adj open [service]               print the address

          adj <action> [key=value ...]     run any action, for example: adj service.scale service=api replicas=3
          adj actions [words]              list actions
          adj login <url> [token]          connect this computer to a control plane
          adj mcp                          serve the Model Context Protocol on stdio

        On a server
          adj server | agent               run in the foreground
          adj install server|agent         install as a systemd service
          adj setup-link                   print the first-run link again
          adj reset-password               set a new owner password
          adj recovery-key                 print the key that opens the backups of this control plane
          adj recover --bucket …           rebuild a lost control plane from its backup
          adj rehome <url>                 tell this server where the control plane moved to
          adj version

        Add --json for machine-readable output. ADJ_URL and ADJ_TOKEN override the saved login.
        """;

    public static async Task<int> Run(string[] args)
    {
        try { return await Dispatch(args); }
        catch (Refusal e) { Console.Error.WriteLine(e.Message); return 1; }
        catch (IOException e) when (e.InnerException is Microsoft.AspNetCore.Connections.AddressInUseException) { Console.Error.WriteLine($"{e.Message.TrimEnd('.')}. Is Adjutant or another web server running already? `ss -ltnp` shows which."); return 1; }
        catch (HttpRequestException e) { Console.Error.WriteLine($"Cannot reach the control plane: {(e.InnerException ?? e).Message}"); return 1; }
    }

    private static string? Option(List<string> args, params string[] names)
    {
        for (var i = 0; i < args.Count; i++)
            foreach (var n in names)
            {
                if (args[i] == n && i + 1 < args.Count) { var v = args[i + 1]; args.RemoveRange(i, 2); return v; }
                if (args[i].StartsWith(n + "=", StringComparison.Ordinal)) { var v = args[i][(n.Length + 1)..]; args.RemoveAt(i); return v; }
            }
        return null;
    }

    private static bool Flag(List<string> args, params string[] names) => args.RemoveAll(names.Contains) > 0;

    private static async Task<int> Dispatch(string[] raw)
    {
        var args = raw.ToList();
        var command = args.Count == 0 ? "help" : args[0];
        if (args.Count > 0) args.RemoveAt(0);
        string Env(string name, string fallback) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : fallback;
        switch (command)
        {
            case "help" or "-h" or "--help": Console.WriteLine(Help); return 0;
            case "version" or "--version": Console.WriteLine($"adj {App.Version}"); return 0;
            case "server" or "agent":
                var data = Option(args, "--data") ?? Env("ADJ_DATA", "/var/lib/adjutant");
                int Port(string flag, string env, int d) => int.Parse(Option(args, flag) ?? Env(env, d.ToString()));
                var plain = Flag(args, "--plain") || Env("ADJ_PLAIN", "") == "1";
                Directory.CreateDirectory(data);
                if (command == "server") { var mark = Path.Combine(data, "plain"); if (plain) File.WriteAllText(mark, ""); else File.Delete(mark); }
                var membership = command == "agent" ? Membership.Load(data) ?? throw new Refusal("This server has not joined a fleet. Get the command from Adjutant: Add server.") : null;
                return await App.Serve(new HostOptions(data, Port("--http", "ADJ_HTTP", 80), Port("--https", "ADJ_HTTPS", 443), Port("--panel", "ADJ_PANEL_PORT", 7700), Port("--link", "ADJ_LINK", 7443), plain, Option(args, "--ip") ?? Environment.GetEnvironmentVariable("ADJ_IP")), membership);
            case "join": return await JoinFleet(args);
            case "install": return await Install.Run(args.FirstOrDefault() ?? "", Option(args, "--data") ?? Env("ADJ_DATA", "/var/lib/adjutant"));
            case "login": return await Login(args);
            case "recovery-key":
                var keyFile = Path.Combine(Env("ADJ_DATA", "/var/lib/adjutant"), "master.key");
                Console.WriteLine(File.ReadAllText(keyFile).Trim());
                Console.Error.WriteLine("Keep this somewhere other than this server, for example in a password manager. It opens every secret in the backups."); return 0;
            case "recover": return await Recover(args, Env("ADJ_DATA", "/var/lib/adjutant"));
            case "rehome":
                var home = Env("ADJ_DATA", "/var/lib/adjutant");
                var member = Membership.Load(home) ?? throw new Refusal("This server has not joined a fleet.");
                (member with { Url = Need(args, "address").TrimEnd('/') }).Save(home);
                if (Directory.Exists("/run/systemd/system")) await Proc.Run("systemctl", ["restart", "adjutant"], TimeSpan.FromSeconds(60));
                Console.WriteLine($"This server now reports to {args[0].TrimEnd('/')}."); return 0;
        }

        using var r = Remote.Open();
        var json = Flag(args, "--json");
        switch (command)
        {
            case "ls": return await Print(r, "service.list", args.Count > 0 ? new() { ["project"] = args[0] } : new(), json);
            case "up": return await Up(r, args, json);
            case "deploy": return await Print(r, "service.deploy", new() { ["service"] = Need(args, "service") }, json);
            case "why": return await Print(r, "service.diagnose", new() { ["service"] = Need(args, "service") }, json);
            case "ask": return await Ask(r, string.Join(' ', args), json);
            case "logs":
                var follow = Flag(args, "-f", "--follow");
                var tail = Option(args, "-n", "--tail") ?? "100";
                return follow ? await Follow(r, Need(args, "service"), int.Parse(tail)) : await Print(r, "service.logs", new() { ["service"] = Need(args, "service"), ["tail"] = int.Parse(tail) }, json);
            case "shell": return await Shell(r, Need(args, "service"), Option(args, "--container"));
            case "open":
                if (args.Count == 0) { Console.WriteLine(r.Url); return 0; }
                Console.WriteLine((await r.Data("service.get", new() { ["service"] = args[0] }))?["urls"]?.AsArray().FirstOrDefault()?.GetValue<string>() ?? "It has no address."); return 0;
            case "actions": return await List(r, string.Join(' ', args));
            case "mcp": return await Stdio(r);
            case "setup-link":
                var file = Path.Combine(Env("ADJ_DATA", "/var/lib/adjutant"), "setup-token");
                if (!File.Exists(file)) { Console.WriteLine("The setup is already done. Use `adj reset-password` if you lost the password."); return 0; }
                // This runs on the server, but the link is for a browser somewhere else.
                var ip = (await r.Data("node.list", []))?.AsArray().FirstOrDefault(n => n?["local"]?.GetValue<bool>() == true)?["ip"]?.GetValue<string>();
                Console.WriteLine($"{(ip is null ? r.Url : r.Url.Replace("127.0.0.1", ip, StringComparison.Ordinal))}/#setup={File.ReadAllText(file).Trim()}"); return 0;
            case "reset-password":
                Console.Error.Write("New password (at least 10 characters): ");
                var password = Console.ReadLine() ?? "";
                using (var res = await r.Http.PostAsync("/api/auth/reset", new StringContent(new JsonObject { ["password"] = password }.ToJsonString(), Encoding.UTF8, "application/json")))
                    if (!res.IsSuccessStatusCode) throw new Refusal(JsonNode.Parse(await res.Content.ReadAsStringAsync())?["error"]?.GetValue<string>() ?? "Failed.");
                Console.WriteLine("Done. All sessions were signed out, and two-step sign-in is off until you set it up again."); return 0;
            case "call": command = Need(args, "action"); args.RemoveAt(0); break;
        }
        if (!command.Contains('.') && command is not ("overview" or "briefing")) { Console.Error.WriteLine($"There is no command '{command}'. Try: adj help"); return 2; }
        return await Print(r, command, await Arguments(r, command, args), json);
    }

    private static async Task<int> Recover(List<string> args, string data)
    {
        string Ask(string what, string? given)
        {
            if (given is { Length: > 0 }) return given;
            if (Console.IsInputRedirected) throw new Refusal($"{what} is missing.");
            Console.Error.Write(what + ": ");
            return Console.ReadLine()?.Trim() is { Length: > 0 } v ? v : throw new Refusal($"{what} is missing.");
        }
        data = Option(args, "--data") ?? data;
        var target = new S3Settings { Endpoint = Ask("Storage endpoint", Option(args, "--endpoint")), Bucket = Ask("Bucket", Option(args, "--bucket")), Region = Option(args, "--region") ?? "auto", Prefix = Option(args, "--prefix") ?? "adjutant", AccessKey = Ask("Access key", Option(args, "--access-key")) };
        // Secrets are asked for or come from the environment: arguments show up in the process list.
        var secret = Ask("Secret key", Environment.GetEnvironmentVariable("ADJ_S3_SECRET"));
        var key = Ask("Recovery key", Environment.GetEnvironmentVariable("ADJ_RECOVERY_KEY"));
        var systemd = Directory.Exists("/run/systemd/system") && File.Exists("/etc/systemd/system/adjutant.service");
        var replace = Flag(args, "--replace");
        Directory.CreateDirectory(data);
        if (systemd) await Proc.Run("systemctl", ["stop", "adjutant"], TimeSpan.FromSeconds(60));
        try { await Server.Recovery.Fetch(data, key, target, secret, replace); }
        finally { if (systemd) await Proc.Run("systemctl", ["start", "adjutant"], TimeSpan.FromSeconds(60)); }
        Console.WriteLine($"""
            The control plane is back{(systemd ? "" : ". Start it with: adj server")}. It now builds its services again and restores their data; `adj ls` shows how far it is.
            If it answered to a domain name, point that at this server. If not, run this on every other server:
              sudo adj rehome https://<address of this server>:7700
            """);
        return 0;
    }

    private static string Need(List<string> args, string what) => args.Count > 0 ? args[0] : throw new Refusal($"Which {what}?");

    private static bool? Flag(string word) => word switch { "true" or "yes" or "on" or "1" => true, "false" or "no" or "off" or "0" => false, _ => null };

    /// <summary>key=value pairs, typed by the action's schema. A bare first word fills the first required argument.</summary>
    private static async Task<JsonObject> Arguments(Remote r, string action, List<string> args)
    {
        if (args is [var only] && only.StartsWith('{')) return JsonNode.Parse(only)!.AsObject();
        if (args is ["-"]) return JsonNode.Parse(await Console.In.ReadToEndAsync())!.AsObject();
        var o = new JsonObject();
        if (args.Count == 0) return o;
        var schema = JsonNode.Parse(await r.Http.GetStringAsync("/api"))!["actions"]!.AsArray().FirstOrDefault(a => a!["name"]!.GetValue<string>() == action)?["schema"] ?? throw new Refusal($"There is no action '{action}'. Try: adj actions {action.Split('.')[0]}");
        var props = schema["properties"] as JsonObject ?? [];
        for (var n = 0; n < args.Count; n++)
        {
            var arg = args[n];
            if (arg.StartsWith("--", StringComparison.Ordinal) && arg.Length > 2) // --key value, --key=value and --flag work as well
            {
                var cut = arg.IndexOf('=');
                var name = Regex.Replace(arg[2..(cut < 0 ? arg.Length : cut)], "-(.)", m => m.Groups[1].Value.ToUpperInvariant());
                if (cut >= 0) arg = name + arg[cut..];
                else if (props[name]?["type"]?.GetValue<string>() == "boolean" && (n + 1 == args.Count || Flag(args[n + 1]) is null)) arg = name + "=true";
                else if (n + 1 < args.Count) arg = $"{name}={args[++n]}";
                else throw new Refusal($"--{name} needs a value.");
            }
            var i = arg.IndexOf('=');
            var key = i > 0 ? arg[..i] : (schema["required"] as JsonArray)?.Select(x => x!.GetValue<string>()).FirstOrDefault(k => !o.ContainsKey(k)) ?? (o.Count == 0 ? props.First().Key : throw new Refusal($"'{arg}' does not belong to anything. Write arguments as key=value."));
            var value = i > 0 ? arg[(i + 1)..] : arg;
            var dot = key.IndexOf('.');
            if (dot > 0) { (o[key[..dot]] ??= new JsonObject()).AsObject()[key[(dot + 1)..]] = value; continue; } // env.KEY=value
            if (!props.ContainsKey(key)) throw new Refusal($"{action} has no argument '{key}'. It takes: {string.Join(", ", props.Select(p => p.Key))}");
            if (o.ContainsKey(key)) throw new Refusal($"{key} is given twice.");
            if (value.StartsWith('@') && File.Exists(value[1..])) value = File.ReadAllText(value[1..]);
            o[key] = props[key]?["type"]?.GetValue<string>() switch
            {
                "boolean" => Flag(value) ?? throw new Refusal($"{key} is yes or no, not '{value}'."),
                "integer" => long.TryParse(value, out var whole) ? whole : throw new Refusal($"{key} must be a whole number."),
                "number" => double.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : throw new Refusal($"{key} must be a number."),
                "object" or "array" => JsonNode.Parse(value),
                _ => value,
            };
        }
        return o;
    }

    private static async Task<int> Print(Remote r, string action, JsonObject args, bool json)
    {
        var (ok, pending, body) = await r.Call(action, args, json, Console.IsOutputRedirected ? 0 : 300);
        (ok ? Console.Out : Console.Error).WriteLine(body.TrimEnd());
        return !ok ? 1 : pending ? 3 : 0;
    }

    private static async Task<int> List(Remote r, string words)
    {
        var all = JsonNode.Parse(await r.Http.GetStringAsync("/api"))!["actions"]!.AsArray();
        foreach (var a in all)
        {
            string name = a!["name"]!.GetValue<string>(), about = a["description"]!.GetValue<string>();
            if (words.Length > 0 && !words.Split(' ').All(w => name.Contains(w, StringComparison.OrdinalIgnoreCase) || about.Contains(w, StringComparison.OrdinalIgnoreCase))) continue;
            Console.WriteLine($"{name,-22}{about}");
            if (words.Length > 0 && a["schema"]?["properties"] is JsonObject p) foreach (var (k, v) in p) Console.WriteLine($"    {k,-18}{v?["description"]?.GetValue<string>()}");
        }
        return 0;
    }

    private static async Task<int> Ask(Remote r, string text, bool json)
    {
        var a = await r.Data("ask", new() { ["text"] = text });
        if (json) { Console.WriteLine(a); return 0; }
        Console.WriteLine(a?["speech"]?.GetValue<string>());
        if (a?["detail"]?.GetValue<string>() is { } detail) Console.WriteLine("\n" + detail);
        if (a?["proposal"] is JsonObject p && !Console.IsInputRedirected)
        {
            Console.Write("[y/N] ");
            if (Console.ReadLine()?.Trim().ToLowerInvariant() is "y" or "yes") return await Print(r, p["action"]!.GetValue<string>(), (JsonObject)p["args"]!.DeepClone(), false);
        }
        return 0;
    }

    // ── Upload and deploy a folder ──────────────────────────────────────────

    private static async Task<int> Up(Remote r, List<string> args, bool json)
    {
        var name = Option(args, "--name");
        var project = Option(args, "--project") ?? "main";
        var domain = Option(args, "--domain");
        if (args.FirstOrDefault(a => a.StartsWith('-')) is { } odd) throw new Refusal($"adj up does not know {odd}. It takes a folder, --name, --project and --domain.");
        var dir = Path.GetFullPath(args.FirstOrDefault() ?? ".");
        if (!Directory.Exists(dir)) throw new Refusal($"There is no folder {dir}.");
        name = Ids.Slug(name ?? Path.GetFileName(dir.TrimEnd('/')));
        var tmp = Path.GetTempFileName();
        try
        {
            var (files, bytes) = await Pack(dir, tmp);
            Console.Error.WriteLine($"Uploading {Text.Plural(files, "file")}, {Text.Bytes(bytes)}");
            await using var body = File.OpenRead(tmp);
            using var res = await r.Http.PutAsync("/api/upload", new StreamContent(body));
            var up = JsonNode.Parse(await res.Content.ReadAsStringAsync());
            if (!res.IsSuccessStatusCode) throw new Refusal(up?["error"]?.GetValue<string>() ?? "The upload failed.");
            var exists = (await r.Data("service.list", new() { ["project"] = project }))?.AsArray().Any(s => s!["name"]!.GetValue<string>() == name) == true;
            if (!exists)
            {
                var create = new JsonObject { ["name"] = name, ["project"] = project, ["upload"] = true, ["deploy"] = false };
                if (domain is not null) create["domain"] = domain;
                await r.Data("service.create", create);
            }
            else if (domain is not null) await r.Data("domain.add", new() { ["service"] = $"{project}/{name}", ["host"] = domain });
            return await Print(r, "service.deploy", new() { ["service"] = $"{project}/{name}", ["upload"] = up!["upload"]!.GetValue<string>() }, json);
        }
        finally { File.Delete(tmp); }
    }

    internal static async Task<(int Files, long Bytes)> Pack(string dir, string target)
    {
        IEnumerable<string> files;
        // git knows its ignore rules better than any reimplementation.
        var git = await Git(dir);
        if (git is not null) files = git;
        else files = Directory.EnumerateFiles(dir, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.None, IgnoreInaccessible = true })
            .Select(f => Path.GetRelativePath(dir, f)).Where(f => !f.Split('/').Any(p => p is ".git" or "node_modules" or "bin" or "obj" or ".venv" or "__pycache__" or ".next" or "target" or ".DS_Store") && !PrivateEnv(Path.GetFileName(f)));
        var count = 0;
        await using (var f = File.Create(target))
        await using (var gz = new GZipStream(f, CompressionLevel.Fastest))
        await using (var tar = new TarWriter(gz))
            foreach (var file in files)
            {
                var full = Path.Combine(dir, file);
                if (!File.Exists(full) && new FileInfo(full).LinkTarget is null) continue;
                await tar.WriteEntryAsync(full, file);
                count++;
            }
        return (count, new FileInfo(target).Length);
    }

    /// <summary>.env files hold secrets and belong in env settings. Only a repository that tracks one on purpose uploads it.</summary>
    private static bool PrivateEnv(string file) => file == ".env" || file.StartsWith(".env.", StringComparison.Ordinal) && !file.EndsWith(".example", StringComparison.Ordinal) && !file.EndsWith(".sample", StringComparison.Ordinal);

    private static async Task<List<string>?> Git(string dir)
    {
        try
        {
            var r = await Proc.Run("git", ["-C", dir, "ls-files", "-z", "--cached", "--others", "--exclude-standard"], TimeSpan.FromSeconds(30));
            return r.Ok ? [.. r.Out.Split('\0', StringSplitOptions.RemoveEmptyEntries)] : null;
        }
        catch (System.ComponentModel.Win32Exception) { return null; }
    }

    // ── Live streams ────────────────────────────────────────────────────────

    private static async Task Send(ClientWebSocket ws, JsonObject o, CancellationToken ct) => await ws.SendAsync(Encoding.UTF8.GetBytes(o.ToJsonString()), WebSocketMessageType.Text, true, ct);

    private static async Task<int> Follow(Remote r, string service, int tail)
    {
        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
        try
        {
            using var ws = await r.Live(stop.Token);
            await Send(ws, new() { ["op"] = "logs", ["stream"] = "l", ["service"] = service, ["tail"] = tail }, stop.Token);
            await foreach (var m in Live.Messages(ws, 32 << 20, stop.Token))
            {
                var j = JsonNode.Parse(m)!;
                if (j["stream"]?.GetValue<string>() != "l") continue;
                if (j["t"]!.GetValue<string>() == "data") Console.Out.Write(j["data"]!.GetValue<string>());
                else if (j["error"] is { } e) { Console.Error.WriteLine(e.GetValue<string>()); return 1; }
            }
        }
        catch (OperationCanceledException) { }
        return 0;
    }

    private static async Task<int> Shell(Remote r, string service, string? container)
    {
        if (Console.IsInputRedirected) throw new Refusal("A terminal is needed. For single commands use: adj service.exec service=… command=…");
        using var ws = await r.Live(CancellationToken.None);
        using var stop = new CancellationTokenSource();
        var open = new JsonObject { ["op"] = "shell", ["stream"] = "s", ["service"] = service, ["cols"] = Console.WindowWidth, ["rows"] = Console.WindowHeight };
        if (container is not null) open["container"] = container;
        await Send(ws, open, stop.Token);
        using var stty = Process.Start(new ProcessStartInfo("stty", "raw -echo") { UseShellExecute = false });
        stty?.WaitForExit();
        var error = (string?)null;
        try
        {
            var input = Task.Run(async () =>
            {
                await using var stdin = Console.OpenStandardInput();
                var buffer = new byte[4096];
                while (await stdin.ReadAsync(buffer, stop.Token) is > 0 and var n) await Send(ws, new() { ["op"] = "input", ["stream"] = "s", ["data"] = Encoding.UTF8.GetString(buffer, 0, n) }, stop.Token);
            });
            await using var stdout = Console.OpenStandardOutput();
            await foreach (var m in Live.Messages(ws, 32 << 20, stop.Token))
            {
                var j = JsonNode.Parse(m)!;
                if (j["stream"]?.GetValue<string>() != "s") continue;
                if (j["t"]!.GetValue<string>() == "end") { error = j["error"]?.GetValue<string>(); break; }
                var text = j["data"]!.GetValue<string>();
                await stdout.WriteAsync(j["binary"] is not null ? Convert.FromBase64String(text) : Encoding.UTF8.GetBytes(text));
                await stdout.FlushAsync();
            }
        }
        finally { await stop.CancelAsync(); using var sane = Process.Start(new ProcessStartInfo("stty", "sane") { UseShellExecute = false }); sane?.WaitForExit(); }
        if (error is not null) { Console.Error.WriteLine(error); Environment.Exit(1); }
        Environment.Exit(0); // the blocked read on stdin has no other way to end
        return 0;
    }

    /// <summary>MCP over stdio for clients that cannot send headers. A pipe to /mcp, nothing more.</summary>
    private static async Task<int> Stdio(Remote r)
    {
        var output = new SemaphoreSlim(1, 1);
        var running = new List<Task>();
        while (await Console.In.ReadLineAsync() is { } line)
        {
            if (line.Trim().Length == 0) continue;
            running.RemoveAll(t => t.IsCompleted);
            running.Add(Task.Run(async () =>
            {
                JsonNode? id = null;
                string answer;
                try
                {
                    var m = JsonNode.Parse(line);
                    id = m?["id"];
                    using var req = new HttpRequestMessage(HttpMethod.Post, "/mcp") { Content = new StringContent(line, Encoding.UTF8, "application/json") };
                    req.Headers.Accept.ParseAdd("application/json, text/event-stream");
                    if (m?["params"]?["_meta"]?["io.modelcontextprotocol/protocolVersion"]?.GetValue<string>() is { } v)
                    {
                        req.Headers.Add("MCP-Protocol-Version", v);
                        req.Headers.Add("Mcp-Method", m["method"]!.GetValue<string>());
                        if (m["params"]!["name"]?.GetValue<string>() is { } name) req.Headers.Add("Mcp-Name", name);
                    }
                    using var res = await r.Http.SendAsync(req);
                    answer = await res.Content.ReadAsStringAsync();
                    if (answer.Length > 0 && !answer.Contains("\"jsonrpc\"", StringComparison.Ordinal)) answer = Assist.Mcp.Error(id, -32000, answer).ToJsonString();
                }
                catch (JsonException) { answer = Assist.Mcp.Error(null, -32700, "Parse error").ToJsonString(); }
                catch (HttpRequestException e) { answer = Assist.Mcp.Error(id, -32000, "Cannot reach the control plane: " + e.Message).ToJsonString(); }
                if (answer.Length == 0) return;
                await output.WaitAsync();
                try { Console.Out.WriteLine(answer); await Console.Out.FlushAsync(); } finally { output.Release(); }
            }));
        }
        await Task.WhenAll(running);
        return 0;
    }

    // ── Connecting ──────────────────────────────────────────────────────────

    private static async Task<int> Login(List<string> args)
    {
        var url = Need(args, "address, for example https://203.0.113.7:7700").TrimEnd('/');
        if (!url.Contains("://", StringComparison.Ordinal)) url = "https://" + url;
        string? pin = null, seen = null;
        using (var probe = new HttpClient(new SocketsHttpHandler { SslOptions = { RemoteCertificateValidationCallback = (_, cert, _, e) => { if (e != SslPolicyErrors.None) seen = Certs.Fingerprint(cert!); return true; } } }))
        {
            using var res = await probe.GetAsync(url + "/healthz");
            if (!res.IsSuccessStatusCode) throw new Refusal($"{url} does not look like Adjutant.");
        }
        if (seen is not null)
        {
            // Self-signed is expected on a fresh server. Show what we are about to trust, once, then hold it to that.
            pin = seen;
            Console.Error.WriteLine($"This server uses its own certificate. Its fingerprint is\n  {string.Join(':', seen.Chunk(4).Select(c => new string(c)))}\nCompare it with Settings in the web interface. From now on only this certificate is accepted.");
        }
        string token;
        if (args.Count > 1) token = args[1];
        else { Console.Error.Write("Access token (create one under Access in the web interface): "); token = Console.ReadLine()?.Trim() ?? ""; }
        var r = new Remote { Url = url, Token = token, Pin = pin };
        var (ok, _, body) = await r.Call("overview", new());
        if (!ok) throw new Refusal(body);
        r.Save();
        Console.WriteLine($"Connected.\n\n{body}");
        return 0;
    }

    private static async Task<int> JoinFleet(List<string> args)
    {
        var url = Option(args, "--url") ?? throw new Refusal("--url is missing.");
        var token = Option(args, "--token") ?? throw new Refusal("--token is missing.");
        var pin = Option(args, "--pin");
        var data = Option(args, "--data") ?? Environment.GetEnvironmentVariable("ADJ_DATA") ?? "/var/lib/adjutant";
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false, SslOptions = { RemoteCertificateValidationCallback = (_, cert, _, e) => Certs.Trusted(cert, e, pin) } });
        using var res = await http.PostAsync(url + "/agent/enroll", new StringContent(new JsonObject { ["token"] = token, ["hostname"] = Environment.MachineName }.ToJsonString(), Encoding.UTF8, "application/json"));
        var j = JsonNode.Parse(await res.Content.ReadAsStringAsync());
        if (!res.IsSuccessStatusCode) throw new Refusal(j?["error"]?.GetValue<string>() ?? "Joining failed.");
        Directory.CreateDirectory(data);
        new Membership(url, j!["node"]!.GetValue<string>(), j["secret"]!.GetValue<string>(), pin).Save(data);
        Console.WriteLine($"Joined as {j["name"]!.GetValue<string>()}.");
        return 0;
    }
}
