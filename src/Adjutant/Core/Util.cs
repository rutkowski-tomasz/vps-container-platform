using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Adjutant;

/// <summary>An expected failure whose message tells the caller what to do next. Never carries secrets.</summary>
public sealed class Refusal(string message, int status = 400) : Exception(message)
{
    public int Status { get; } = status;
}

public static class Log
{
    private static readonly bool Verbose = Environment.GetEnvironmentVariable("ADJ_VERBOSE") is "1" or "true";
    private static readonly bool Journal = Environment.GetEnvironmentVariable("JOURNAL_STREAM") is not null;

    public static void Info(string area, string text) => Write("info", area, text);
    public static void Warn(string area, string text) => Write("warn", area, text);
    public static void Error(string area, string text, Exception? e = null) => Write("error", area, e is null ? text : $"{text}: {(Verbose ? e.ToString() : e.Message)}");
    public static void Debug(string area, string text) { if (Verbose) Write("debug", area, text); }

    private static void Write(string level, string area, string text) =>
        Console.Error.WriteLine(Journal ? $"{level} [{area}] {text}" : $"{DateTime.UtcNow:HH:mm:ss} {level} [{area}] {text}");
}

public static class Files
{
    private const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    public static void WritePrivate(string path, string text) => WritePrivate(path, Encoding.UTF8.GetBytes(text));

    /// <summary>Atomic replace with 0600 from the first byte, so a crash never leaves a torn or readable secret.</summary>
    public static void WritePrivate(string path, byte[] data)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var tmp = path + ".tmp";
        File.Delete(tmp);
        using (var f = new FileStream(tmp, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = Private }))
        {
            f.Write(data);
            f.Flush(flushToDisk: true);
        }
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>Joins and refuses to leave the root, for names that came from a user or an archive.</summary>
    public static string Under(string root, string relative)
    {
        var full = Path.GetFullPath(Path.Combine(root, relative.TrimStart('/')));
        var baseDir = Path.GetFullPath(root).TrimEnd('/');
        if (full != baseDir && !full.StartsWith(baseDir + "/", StringComparison.Ordinal)) throw new Refusal($"Path '{relative}' leaves its folder.");
        return full;
    }

    /// <summary>
    /// Where a path really ends once every link on the way is followed, whether or not it exists. Path.GetFullPath
    /// only edits text: "a/link/.." is not "a" when the link points elsewhere.
    /// </summary>
    public static string Real(string path)
    {
        var rest = new Stack<string>((Path.IsPathRooted(path) ? path : Path.Combine(Environment.CurrentDirectory, path)).Split('/').Reverse());
        var at = "/";
        for (var links = 0; rest.TryPop(out var name);)
        {
            if (name is "" or ".") continue;
            if (name == "..") { at = Path.GetDirectoryName(at) ?? "/"; continue; }
            var next = Path.Combine(at, name);
            if (new FileInfo(next).LinkTarget is not { } target) { at = next; continue; }
            if (++links > 40) throw new Refusal($"'{path}' is a circle of links.");
            if (target.StartsWith('/')) at = "/";
            foreach (var x in target.Split('/').Reverse()) rest.Push(x);
        }
        return at;
    }

    private static bool Inside(string realRoot, string realPath) => realPath == realRoot || realPath.StartsWith(realRoot.TrimEnd('/') + "/", StringComparison.Ordinal);

    /// <summary>Like Under, for folders whose content somebody else wrote: links may not lead out either.</summary>
    public static string Within(string root, string relative)
    {
        var path = Under(root, relative);
        return Inside(Real(root), Real(path)) ? path : throw new Refusal($"'{relative}' is a link that leads out of its folder.");
    }

    /// <summary>Deletes links that lead out of the folder. Returns how many there were.</summary>
    public static int CutLinks(string root)
    {
        var real = Real(root);
        var cut = 0;
        var todo = new Stack<string>([real]);
        while (todo.TryPop(out var dir))
            foreach (var e in new DirectoryInfo(dir).EnumerateFileSystemInfos())
            {
                if (e.LinkTarget is null) { if (e is DirectoryInfo) todo.Push(e.FullName); }
                else if (!Inside(real, Real(e.FullName))) { File.Delete(e.FullName); cut++; }
            }
        return cut;
    }

    public static void DeleteTree(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, true); }
        catch (Exception e) { Log.Warn("files", $"could not delete {path}: {e.Message}"); }
    }
}

public static class Text
{
    public static string Ago(DateTimeOffset at)
    {
        var d = DateTimeOffset.UtcNow - at;
        return d.TotalSeconds < 60 ? $"{Math.Max(0, (int)d.TotalSeconds)}s ago"
            : d.TotalMinutes < 60 ? $"{(int)d.TotalMinutes}m ago"
            : d.TotalHours < 48 ? $"{(int)d.TotalHours}h ago" : $"{(int)d.TotalDays}d ago";
    }

    public static string Span(TimeSpan d) => d.TotalSeconds < 60 ? $"{d.TotalSeconds:0.#}s" : d.TotalMinutes < 60 ? $"{(int)d.TotalMinutes}m {d.Seconds}s" : d.TotalHours < 48 ? $"{(int)d.TotalHours}h {d.Minutes}m" : $"{(int)d.TotalDays}d";
    public static string Mb(double mb) => mb >= 1024 ? $"{mb / 1024:0.#} GB" : $"{mb:0} MB";
    public static string Bytes(long b) => b >= 1 << 30 ? $"{b / (double)(1 << 30):0.##} GB" : b >= 1 << 20 ? $"{b / (double)(1 << 20):0.#} MB" : b >= 1024 ? $"{b / 1024.0:0.#} KB" : $"{b} B";
    public static string Money(decimal v, string currency) => currency switch { "EUR" => $"€{v:0.00}", "USD" => $"${v:0.00}", _ => $"{v:0.00} {currency}" };
    public static string Clip(string? s, int max) => s is null ? "" : s.Length <= max ? s : s[..max] + "…";
    public static string Tail(string s, int max) => s.Length <= max ? s : "…" + s[^max..];
    public static string Plural(int n, string one, string? many = null) => n == 1 ? $"1 {one}" : $"{n} {many ?? one + "s"}";
    public static string Enum<T>(T v) where T : struct, Enum { var s = v.ToString(); return char.ToLowerInvariant(s[0]) + s[1..]; }

    /// <summary>Splits a command line the way a shell would, without running one.</summary>
    public static List<string> SplitCommand(string command)
    {
        var args = new List<string>();
        var cur = new StringBuilder();
        char quote = '\0';
        var open = false;
        for (var i = 0; i < command.Length; i++)
        {
            var c = command[i];
            if (quote != '\0')
            {
                if (c == quote) quote = '\0';
                else if (c == '\\' && quote == '"' && i + 1 < command.Length && command[i + 1] is '"' or '\\' && quote == '"') cur.Append(command[++i]);
                else cur.Append(c);
            }
            else if (c is '"' or '\'') { quote = c; open = true; }
            else if (c == '\\' && i + 1 < command.Length) { cur.Append(command[++i]); open = true; }
            else if (char.IsWhiteSpace(c)) { if (cur.Length > 0 || open) { args.Add(cur.ToString()); cur.Clear(); open = false; } }
            else cur.Append(c);
        }
        if (cur.Length > 0 || open) args.Add(cur.ToString());
        return args;
    }

    /// <summary>Fixed-width table: the cheapest format in tokens that both people and models read reliably.</summary>
    public static string Table(string[] head, IEnumerable<string[]> rows)
    {
        var all = rows.ToList();
        if (all.Count == 0) return "(none)";
        var w = new int[head.Length];
        for (var i = 0; i < head.Length; i++) w[i] = Math.Max(head[i].Length, all.Max(r => r[i]?.Length ?? 0));
        var sb = new StringBuilder();
        void Line(string[] r) { for (var i = 0; i < r.Length; i++) sb.Append(i == r.Length - 1 ? r[i] : (r[i] ?? "").PadRight(w[i] + 2)); while (sb.Length > 0 && sb[^1] == ' ') sb.Length--; sb.Append('\n'); }
        Line(head);
        foreach (var r in all) Line(r);
        return sb.ToString().TrimEnd('\n');
    }
}

public static class Proc
{
    public sealed record Result(int Code, string Out, string Err) { public bool Ok => Code == 0; }

    public static async Task<Result> Run(string file, IEnumerable<string> args, TimeSpan? timeout = null, string? cwd = null, IReadOnlyDictionary<string, string>? env = null, Action<string>? onLine = null, CancellationToken ct = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout ?? TimeSpan.FromMinutes(2));
        var psi = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, UseShellExecute = false, WorkingDirectory = cwd ?? "" };
        foreach (var a in args) psi.ArgumentList.Add(a);
        if (env is not null) foreach (var (k, v) in env) if (v.Length > 0) psi.Environment[k] = v; else psi.Environment.Remove(k);
        using var p = new Process { StartInfo = psi };
        var so = new StringBuilder();
        var se = new StringBuilder();
        try { p.Start(); }
        catch (Exception e) { return new Result(127, "", $"cannot start {file}: {e.Message}"); }
        p.StandardInput.Close();
        async Task Pump(StreamReader r, StringBuilder into)
        {
            while (await r.ReadLineAsync(cts.Token) is { } line)
            {
                if (into.Length < 4_000_000) into.Append(line).Append('\n');
                onLine?.Invoke(line);
            }
        }
        try
        {
            await Task.WhenAll(Pump(p.StandardOutput, so), Pump(p.StandardError, se));
            await p.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            try { p.Kill(entireProcessTree: true); } catch { /* already gone */ }
            ct.ThrowIfCancellationRequested();
            return new Result(124, so.ToString(), se + $"timed out after {timeout}");
        }
        return new Result(p.ExitCode, so.ToString(), se.ToString());
    }
}

/// <summary>Five-field cron: lists, ranges, steps, and @hourly/@daily/@weekly/@monthly. UTC.</summary>
public sealed class Cron
{
    private readonly ulong _min, _hour, _dom, _mon, _dow;
    private readonly bool _domAny, _dowAny;

    private Cron(ulong min, ulong hour, ulong dom, ulong mon, ulong dow, bool domAny, bool dowAny) =>
        (_min, _hour, _dom, _mon, _dow, _domAny, _dowAny) = (min, hour, dom, mon, dow, domAny, dowAny);

    public static Cron Parse(string text)
    {
        var expr = text.Trim() switch { "@hourly" => "0 * * * *", "@daily" or "@midnight" => "0 0 * * *", "@weekly" => "0 0 * * 0", "@monthly" => "0 0 1 * *", var s => s };
        var f = expr.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (f.Length != 5) throw new Refusal($"Cron '{text}' needs five fields, for example '15 3 * * *' for 03:15 every day.");
        var dow = Field(f[4], 0, 7, text);
        if ((dow & (1UL << 7)) != 0) dow |= 1;
        return new Cron(Field(f[0], 0, 59, text), Field(f[1], 0, 23, text), Field(f[2], 1, 31, text), Field(f[3], 1, 12, text), dow, f[2] == "*", f[4] == "*");
    }

    private static ulong Field(string field, int lo, int hi, string whole)
    {
        ulong bits = 0;
        foreach (var part in field.Split(','))
        {
            var (range, step) = part.Split('/') is [var r, var s] ? (r, int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0) : (part, 1);
            int a, b;
            if (range == "*") (a, b) = (lo, hi);
            else if (range.Split('-') is [var x, var y] && int.TryParse(x, out a) && int.TryParse(y, out b)) { }
            else if (int.TryParse(range, out a)) b = part.Contains('/') ? hi : a;
            else throw new Refusal($"Cron '{whole}': cannot read '{part}'.");
            if (step < 1 || a < lo || b > hi || a > b) throw new Refusal($"Cron '{whole}': '{part}' is outside {lo}-{hi}.");
            for (var i = a; i <= b; i += step) bits |= 1UL << i;
        }
        return bits;
    }

    public bool Matches(DateTimeOffset t)
    {
        t = t.ToUniversalTime();
        if ((_min >> t.Minute & 1) == 0 || (_hour >> t.Hour & 1) == 0 || (_mon >> t.Month & 1) == 0) return false;
        var dom = (_dom >> t.Day & 1) != 0;
        var dow = (_dow >> (int)t.DayOfWeek & 1) != 0;
        // Classic cron: when both day fields are restricted, either one matching is enough.
        return _domAny || _dowAny ? dom && dow : dom || dow;
    }

    public DateTimeOffset? Next(DateTimeOffset after)
    {
        var t = new DateTimeOffset(after.UtcDateTime.Year, after.UtcDateTime.Month, after.UtcDateTime.Day, after.UtcDateTime.Hour, after.UtcDateTime.Minute, 0, TimeSpan.Zero).AddMinutes(1);
        for (var i = 0; i < 366 * 24 * 60; i++, t = t.AddMinutes(1)) if (Matches(t)) return t;
        return null;
    }
}
