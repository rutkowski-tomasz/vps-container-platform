using System.Buffers.Text;
using System.Globalization;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Adjutant.Node;

/// <summary>
/// Reads /proc and cgroup counters directly through file handles that stay open. One sample costs
/// microseconds; the Docker stats API costs about a second of daemon work per container.
/// </summary>
public sealed class Sampler(Docker docker, Runtimes runtimes, string dataDir) : IDisposable
{
    private sealed class Container : IDisposable
    {
        public required SafeFileHandle Cpu, Memory;
        public SafeFileHandle? MemoryStat;
        public required bool V2;
        public double LastCpuUsec = -1;
        public void Dispose() { Cpu.Dispose(); Memory.Dispose(); MemoryStat?.Dispose(); }
    }

    private readonly Dictionary<string, Container> _containers = [];
    private readonly byte[] _buf = new byte[16 * 1024];
    private SafeFileHandle? _stat, _mem, _net, _load, _psiMem, _psiIo;
    private long _lastBusy = -1, _lastTotal, _lastRx = -1, _lastTx, _lastTick;

    private static SafeFileHandle? TryOpen(string path) { try { return File.OpenHandle(path); } catch (IOException) { return null; } catch (UnauthorizedAccessException) { return null; } }

    private ReadOnlySpan<byte> Read(SafeFileHandle? h)
    {
        if (h is null) return default;
        try { return _buf.AsSpan(0, RandomAccess.Read(h, _buf, 0)); } catch (IOException) { return default; }
    }

    public MetricsFrame Sample()
    {
        var tick = Environment.TickCount64;
        var seconds = _lastTick == 0 ? 0 : Math.Max(0.001, (tick - _lastTick) / 1000.0);
        _lastTick = tick;

        var node = new float[8];
        _stat ??= TryOpen("/proc/stat");
        var cpu = Read(_stat);
        if (cpu.StartsWith("cpu "u8))
        {
            Span<long> f = stackalloc long[8];
            Numbers(cpu[4..], f);
            var idle = f[3] + f[4];
            var total = 0L; foreach (var v in f) total += v;
            var busy = total - idle;
            if (_lastBusy >= 0 && total > _lastTotal) node[0] = 100f * (busy - _lastBusy) / (total - _lastTotal);
            (_lastBusy, _lastTotal) = (busy, total);
        }
        _mem ??= TryOpen("/proc/meminfo");
        var mem = Read(_mem);
        node[1] = (Field(mem, "MemTotal:"u8) - Field(mem, "MemAvailable:"u8)) / 1024f;
        try { var d = new DriveInfo(dataDir); node[2] = (d.TotalSize - d.AvailableFreeSpace) / (float)(1L << 30); } catch (IOException) { /* data disk detached */ }
        _net ??= TryOpen("/proc/net/dev");
        var (rx, tx) = Network(Read(_net));
        if (_lastRx >= 0 && seconds > 0) { node[3] = (float)(Math.Max(0, rx - _lastRx) / 1024.0 / seconds); node[4] = (float)(Math.Max(0, tx - _lastTx) / 1024.0 / seconds); }
        (_lastRx, _lastTx) = (rx, tx);
        _load ??= TryOpen("/proc/loadavg");
        var load = Read(_load);
        if (Utf8Parser.TryParse(load, out float l1, out _)) node[5] = l1;
        _psiMem ??= TryOpen("/proc/pressure/memory");
        node[6] = Pressure(Read(_psiMem));
        _psiIo ??= TryOpen("/proc/pressure/io");
        node[7] = Pressure(Read(_psiIo));

        var services = new Dictionary<string, float[]>();
        var alive = new HashSet<string>();
        foreach (var rt in runtimes.All)
        {
            float cpuMilli = 0, memMb = 0;
            var endpoints = rt.Endpoints;
            foreach (var e in endpoints)
            {
                alive.Add(e.ContainerId);
                if (!_containers.TryGetValue(e.ContainerId, out var c)) continue;
                var (usec, bytes) = ReadContainer(c);
                if (c.LastCpuUsec >= 0 && seconds > 0) cpuMilli += (float)((usec - c.LastCpuUsec) / 1000.0 / seconds);
                c.LastCpuUsec = usec;
                memMb += bytes / 1048576f;
            }
            var (rps, err, p50, p95) = rt.Drain(seconds == 0 ? 1 : seconds);
            services[rt.Id] = [Math.Max(0, cpuMilli), memMb, rps, err, p50, p95, endpoints.Length];
        }
        foreach (var gone in _containers.Keys.Where(k => !alive.Contains(k)).ToList()) { _containers[gone].Dispose(); _containers.Remove(gone); }
        return new MetricsFrame(DateTimeOffset.UtcNow.ToUnixTimeSeconds(), node, services);
    }

    /// <summary>Resolves cgroup files for containers seen for the first time.</summary>
    public async Task Discover(CancellationToken ct)
    {
        foreach (var e in runtimes.All.SelectMany(r => r.Endpoints).Where(e => !_containers.ContainsKey(e.ContainerId)).ToList())
        {
            try
            {
                var pid = (await docker.Inspect(e.ContainerId, ct)).State.Pid;
                if (pid == 0) continue;
                if (Open(File.ReadAllLines($"/proc/{pid}/cgroup")) is { } c) _containers[e.ContainerId] = c;
            }
            catch (Exception ex) when (ex is IOException or DockerException or UnauthorizedAccessException) { Log.Debug("metrics", $"{e.ContainerId[..12]}: {ex.Message}"); }
        }
    }

    private static Container? Open(string[] lines)
    {
        string? Path(string controller) => lines.Select(l => l.Split(':', 3)).Where(p => p.Length == 3 && p[1].Split(',').Contains(controller)).Select(p => p[2]).FirstOrDefault();
        var unified = lines.FirstOrDefault(l => l.StartsWith("0::", StringComparison.Ordinal))?[3..];
        if (unified is { Length: > 1 } && File.Exists($"/sys/fs/cgroup{unified}/memory.current"))
        {
            var root = $"/sys/fs/cgroup{unified}";
            if (TryOpen(root + "/cpu.stat") is { } cpu && TryOpen(root + "/memory.current") is { } mem) return new Container { V2 = true, Cpu = cpu, Memory = mem, MemoryStat = TryOpen(root + "/memory.stat") };
        }
        if (Path("cpuacct") is { } acct && Path("memory") is { } memory
            && (TryOpen($"/sys/fs/cgroup/cpuacct{acct}/cpuacct.usage") ?? TryOpen($"/sys/fs/cgroup/cpu,cpuacct{acct}/cpuacct.usage")) is { } usage
            && TryOpen($"/sys/fs/cgroup/memory{memory}/memory.usage_in_bytes") is { } bytes)
            return new Container { V2 = false, Cpu = usage, Memory = bytes, MemoryStat = TryOpen($"/sys/fs/cgroup/memory{memory}/memory.stat") };
        return null;
    }

    private (double CpuUsec, long Bytes) ReadContainer(Container c)
    {
        double usec;
        var s = Read(c.Cpu);
        if (c.V2) usec = Field(s, "usage_usec"u8);
        else { Utf8Parser.TryParse(s, out long ns, out _); usec = ns / 1000.0; }
        Utf8Parser.TryParse(Read(c.Memory), out long bytes, out _);
        // Reclaimable page cache is not pressure; leaving it out matches what `docker stats` shows.
        bytes -= Field(Read(c.MemoryStat), c.V2 ? "inactive_file"u8 : "total_inactive_file"u8);
        return (usec, Math.Max(0, bytes));
    }

    // ── Parsing without allocation ──────────────────────────────────────────

    private static void Numbers(ReadOnlySpan<byte> s, Span<long> into)
    {
        for (var i = 0; i < into.Length; i++)
        {
            s = s.TrimStart((byte)' ');
            if (!Utf8Parser.TryParse(s, out long v, out var n)) return;
            into[i] = v; s = s[n..];
        }
    }

    private static long Field(ReadOnlySpan<byte> s, ReadOnlySpan<byte> name)
    {
        while (s.Length > 0)
        {
            var nl = s.IndexOf((byte)'\n');
            var line = nl < 0 ? s : s[..nl];
            if (line.StartsWith(name) && Utf8Parser.TryParse(line[name.Length..].TrimStart((byte)' '), out long v, out _)) return v;
            if (nl < 0) break;
            s = s[(nl + 1)..];
        }
        return 0;
    }

    private static float Pressure(ReadOnlySpan<byte> s)
    {
        var i = s.IndexOf("avg10="u8);
        return i >= 0 && Utf8Parser.TryParse(s[(i + 6)..], out float v, out _) ? v : 0;
    }

    private static (long Rx, long Tx) Network(ReadOnlySpan<byte> s)
    {
        long rx = 0, tx = 0;
        Span<long> f = stackalloc long[9];
        while (s.Length > 0)
        {
            var nl = s.IndexOf((byte)'\n');
            var line = (nl < 0 ? s : s[..nl]).TrimStart((byte)' ');
            // Physical interfaces only: bridges and veth pairs would count container traffic twice.
            var colon = line.IndexOf((byte)':');
            if (colon > 0 && !line.StartsWith("lo"u8) && !line.StartsWith("veth"u8) && !line.StartsWith("br-"u8) && !line.StartsWith("docker"u8))
            {
                f.Clear();
                Numbers(line[(colon + 1)..], f);
                rx += f[0]; tx += f[8];
            }
            if (nl < 0) break;
            s = s[(nl + 1)..];
        }
        return (rx, tx);
    }

    public void Dispose()
    {
        foreach (var c in _containers.Values) c.Dispose();
        foreach (var h in new[] { _stat, _mem, _net, _load, _psiMem, _psiIo }) h?.Dispose();
    }
}
