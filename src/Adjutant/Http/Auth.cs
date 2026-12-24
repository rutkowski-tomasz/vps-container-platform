using System.Collections.Concurrent;
using System.Net;
using System.Text.Json.Nodes;
using Adjutant.Server;

namespace Adjutant;

/// <summary>People sign in with a password and get a cookie; machines send a bearer token. Both become a Call.</summary>
public sealed class Auth
{
    private const string Cookie = "adj_session";
    private readonly Control _c;
    private readonly string _setupFile;
    private readonly ConcurrentDictionary<string, (int Count, DateTimeOffset Until)> _failures = new();
    private readonly ConcurrentDictionary<string, string> _enrolling = new();
    private readonly ConcurrentDictionary<string, long> _lastStep = new();
    private readonly string _decoy = Secrets.HashPassword(Secrets.Token());

    public Auth(Control c)
    {
        _c = c;
        _setupFile = Path.Combine(c.DataDir, "setup-token");
        if (c.Store.Users.Count == 0 && !File.Exists(_setupFile)) Files.WritePrivate(_setupFile, Secrets.Token(12));
        // Root on this machine already owns everything here, so its CLI should not need a login.
        var local = Path.Combine(c.DataDir, "local-token");
        if (c.Store.Tokens.Find("tok_local") is not { } t || !File.Exists(local) || !Secrets.Same(Secrets.Sha256(File.ReadAllText(local).Trim()), t.Hash))
        {
            var secret = "adj_" + Secrets.Token(24);
            c.Store.Tokens.Put(new ApiToken { Id = "tok_local", Name = "root on this server", Hash = Secrets.Sha256(secret), Scope = Risk.Destructive, AskAbove = false, CreatedAt = DateTimeOffset.UtcNow });
            Files.WritePrivate(local, secret);
        }
    }

    public bool NeedsSetup => _c.Store.Users.Count == 0;
    public string? SetupToken => NeedsSetup && File.Exists(_setupFile) ? File.ReadAllText(_setupFile).Trim() : null;

    public Call? Identify(HttpContext ctx)
    {
        var header = ctx.Request.Headers.Authorization.ToString();
        if (header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return ByToken(header[7..].Trim(), ctx.RequestAborted);
        if (ctx.Request.Cookies[Cookie] is { Length: > 0 } session && SameOrigin(ctx) && _c.Store.SessionUser(Secrets.Sha256(session)) is { } id && _c.Store.Users.Find(id) is { } u)
            return new Call(_c, new Actor(ActorKind.Human, u.Name), null, ctx.RequestAborted);
        return null;
    }

    public Call? ByToken(string secret, CancellationToken ct)
    {
        var hash = Secrets.Sha256(secret);
        var t = _c.Store.Tokens.All.FirstOrDefault(t => Secrets.Same(t.Hash, hash));
        if (t is null || t.ExpiresAt < DateTimeOffset.UtcNow) return null;
        if (t.LastUsed is null || DateTimeOffset.UtcNow - t.LastUsed > TimeSpan.FromMinutes(5)) _c.Store.Tokens.Edit(t.Id, x => x with { LastUsed = DateTimeOffset.UtcNow });
        return new Call(_c, t.Id == "tok_local" ? new Actor(ActorKind.Human, "root") : new Actor(ActorKind.Agent, t.Name, t.Id), t, ct);
    }

    /// <summary>
    /// SameSite=Strict already keeps the cookie from other sites, but apps deployed here are often siblings on the same
    /// registrable domain (sslip.io is on the public suffix list, your own domain is not). So the origin must match exactly.
    /// </summary>
    private static bool SameOrigin(HttpContext ctx)
    {
        var origin = ctx.Request.Headers.Origin.ToString();
        if (origin.Length == 0) return HttpMethods.IsGet(ctx.Request.Method) && !ctx.WebSockets.IsWebSocketRequest || ctx.Request.Headers["Sec-Fetch-Site"] == "same-origin";
        return Uri.TryCreate(origin, UriKind.Absolute, out var o) && string.Equals(o.Authority, ctx.Request.Host.Value, StringComparison.OrdinalIgnoreCase);
    }

    public JsonObject State(HttpContext ctx)
    {
        var who = Identify(ctx);
        return new JsonObject { ["needsSetup"] = NeedsSetup, ["user"] = who?.Actor.Name, ["version"] = App.Version, ["twoStep"] = who is { Token: null } && Owner(who).TotpSecret is not null };
    }

    private User Owner(Call who) => _c.Store.Users.All.First(u => u.Name == who.Actor.Name);

    public JsonObject Setup(HttpContext ctx, JsonObject body)
    {
        Throttle(ctx);
        if (!NeedsSetup) throw new Refusal("This control plane already has an owner. Sign in instead.", 409);
        if (SetupToken is not { } token || !Secrets.Same(token, body["token"]?.GetValue<string>())) { Failed(ctx); throw new Refusal("That setup code is not right. The installer printed it; `adj setup-link` prints it again.", 403); }
        var name = body["name"]?.GetValue<string>().Trim() ?? "";
        if (name.Length is 0 or > 40) throw new Refusal("Choose a name of up to 40 characters.");
        var user = _c.Store.Users.Put(new User { Id = Ids.New("usr"), Name = name, PasswordHash = Secrets.HashPassword(Strong(body["password"]?.GetValue<string>())), CreatedAt = DateTimeOffset.UtcNow });
        if (_c.Store.Settings.OwnerName.Length == 0) _c.Store.Save(_c.Store.Settings with { OwnerName = name });
        File.Delete(_setupFile);
        return Start(ctx, user);
    }

    private static string Strong(string? password) => password is { Length: >= 10 } ? password : throw new Refusal("Use at least 10 characters. A few random words work well.");

    public JsonObject Login(HttpContext ctx, JsonObject body)
    {
        Throttle(ctx);
        var name = body["name"]?.GetValue<string>().Trim() ?? "";
        var user = _c.Store.Users.All.FirstOrDefault(u => string.Equals(u.Name, name, StringComparison.OrdinalIgnoreCase));
        // Same work for unknown names, so timing does not tell who exists.
        var ok = Secrets.VerifyPassword(body["password"]?.GetValue<string>() ?? "", user?.PasswordHash ?? _decoy);
        if (user is null || !ok) { Failed(ctx); throw new Refusal("That name and password do not match.", 401); }
        if (user.TotpSecret is not null)
        {
            var code = body["code"]?.GetValue<string>().Trim() ?? "";
            if (code.Length == 0) return new JsonObject { ["needsCode"] = true, ["message"] = "Enter the code from your authenticator app." };
            if (!Second(user, code)) { Failed(ctx); throw new Refusal("That code is not right, or it was used already. Wait for the next one.", 401); }
        }
        _failures.TryRemove(Client(ctx), out _);
        return Start(ctx, user);
    }

    /// <summary>A code from the app, each good for one sign-in, or one of the recovery codes, which is then spent.</summary>
    private bool Second(User user, string code)
    {
        lock (_lastStep)
        {
            if (Totp.Match(_c.Vault.Unseal(user.TotpSecret!), code, DateTimeOffset.UtcNow, _lastStep.GetValueOrDefault(user.Id)) is { } step) { _lastStep[user.Id] = step; return true; }
            var hash = Secrets.Sha256(code.Replace("-", "", StringComparison.Ordinal).ToLowerInvariant());
            if (!user.RecoveryCodes.Any(c => Secrets.Same(c, hash))) return false;
            _c.Store.Users.Edit(user.Id, u => u with { RecoveryCodes = [.. u.RecoveryCodes.Where(c => !Secrets.Same(c, hash))] });
            _c.Say(new Actor(ActorKind.Human, user.Name), "signed in", null, $"{user.Name} signed in with a recovery code. {user.RecoveryCodes.Count - 1} left.");
            return true;
        }
    }

    /// <summary>Turning the second step on takes two calls: get a secret, then prove that the app knows it. Turning it off takes the password.</summary>
    public JsonObject TwoStep(HttpContext ctx, JsonObject body)
    {
        if (Identify(ctx) is not { Token: null } who) throw new Refusal("Sign in first.", 401);
        Throttle(ctx);
        var user = Owner(who);
        if (body["code"]?.GetValue<string>() is { Length: > 0 } code)
        {
            if (!_enrolling.TryGetValue(user.Id, out var fresh)) throw new Refusal("Start again: this took too long.", 409);
            if (Totp.Match(fresh, code, DateTimeOffset.UtcNow, 0) is not { } step) { Failed(ctx); throw new Refusal("That code does not match. Check that your phone's clock is set automatically.", 403); }
            _enrolling.TryRemove(user.Id, out _);
            _lastStep[user.Id] = step;
            var codes = Enumerable.Range(0, 8).Select(_ => Secrets.Token(5)).ToArray();
            _c.Store.Users.Put(user with { TotpSecret = _c.Vault.Seal(fresh), RecoveryCodes = [.. codes.Select(Secrets.Sha256)] });
            _c.Store.DropSessionsOf(user.Id);
            var o = Start(ctx, user);
            o["recoveryCodes"] = new JsonArray([.. codes.Select(c => (JsonNode?)$"{c[..5]}-{c[5..]}")]);
            return o;
        }
        if (!Secrets.VerifyPassword(body["current"]?.GetValue<string>() ?? "", user.PasswordHash)) { Failed(ctx); throw new Refusal("The current password is not right.", 403); }
        if (body["off"]?.GetValue<bool>() == true) { _c.Store.Users.Put(user with { TotpSecret = null, RecoveryCodes = [] }); return new JsonObject { ["off"] = true }; }
        var secret = _enrolling[user.Id] = Totp.NewSecret();
        return new JsonObject { ["secret"] = secret, ["uri"] = Totp.Uri(secret, user.Name, ctx.Request.Host.Host) };
    }

    public JsonObject ChangePassword(HttpContext ctx, JsonObject body)
    {
        if (Identify(ctx) is not { Token: null } who) throw new Refusal("Sign in first.", 401);
        Throttle(ctx);
        var user = Owner(who);
        if (!Secrets.VerifyPassword(body["current"]?.GetValue<string>() ?? "", user.PasswordHash)) { Failed(ctx); throw new Refusal("The current password is not right.", 403); }
        _c.Store.Users.Put(user with { PasswordHash = Secrets.HashPassword(Strong(body["password"]?.GetValue<string>())) });
        _c.Store.DropSessionsOf(user.Id);
        return Start(ctx, user);
    }

    private JsonObject Start(HttpContext ctx, User user)
    {
        var secret = Secrets.Token();
        _c.Store.AddSession(Secrets.Sha256(secret), user.Id, DateTimeOffset.UtcNow.AddDays(30));
        ctx.Response.Cookies.Append(Cookie, secret, new CookieOptions { HttpOnly = true, SameSite = SameSiteMode.Strict, Secure = ctx.Request.IsHttps, Path = "/", MaxAge = TimeSpan.FromDays(30), IsEssential = true });
        return new JsonObject { ["user"] = user.Name };
    }

    public void Logout(HttpContext ctx)
    {
        if (ctx.Request.Cookies[Cookie] is { Length: > 0 } s) _c.Store.DropSession(Secrets.Sha256(s));
        ctx.Response.Cookies.Delete(Cookie);
    }

    // ── Guessing gets slow quickly ──────────────────────────────────────────

    private static string Client(HttpContext ctx)
    {
        var ip = ctx.Connection.RemoteIpAddress ?? IPAddress.None;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        // One IPv6 customer owns a whole /64, so count that as one client.
        return ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? Convert.ToHexString(ip.GetAddressBytes()[..8]) : ip.ToString();
    }

    private void Throttle(HttpContext ctx)
    {
        if (_failures.TryGetValue(Client(ctx), out var f) && f.Count >= 5 && f.Until > DateTimeOffset.UtcNow) throw new Refusal($"Too many attempts. Try again in {Text.Span(f.Until - DateTimeOffset.UtcNow)}.", 429);
    }

    private void Failed(HttpContext ctx)
    {
        if (_failures.Count > 10_000) _failures.Clear();
        _failures.AddOrUpdate(Client(ctx), _ => (1, DateTimeOffset.UtcNow.AddSeconds(30)), (_, f) => f.Until < DateTimeOffset.UtcNow.AddHours(-1) ? (1, DateTimeOffset.UtcNow.AddSeconds(30)) : (f.Count + 1, DateTimeOffset.UtcNow.AddSeconds(Math.Min(900, 30 * Math.Pow(2, Math.Max(0, f.Count - 4))))));
    }
}
