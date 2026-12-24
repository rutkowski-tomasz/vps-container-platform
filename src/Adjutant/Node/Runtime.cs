using System.Collections.Concurrent;
using System.Diagnostics;

namespace Adjutant.Node;

/// <summary>One live replica as the edge sees it.</summary>
public sealed class Backend(string containerId, string? group, string address, int port)
{
    public string ContainerId => containerId;
    /// <summary>Compose service name; null for ordinary services.</summary>
    public string? Group => group;
    public string Address => address;
    public int Port => port;
    public int InFlight;
    public long BadUntil;
    /// <summary>When bytes last passed through a tunnel from another node; requests in there cannot be counted exactly.</summary>
    public long LastByte;
    public bool Busy => Volatile.Read(ref InFlight) > 0 || Stopwatch.GetElapsedTime(Volatile.Read(ref LastByte)) < TimeSpan.FromMilliseconds(250);

    private readonly ConcurrentDictionary<int, string> _prefixes = new();
    public string Prefix(int? overridePort) => _prefixes.GetOrAdd(overridePort ?? port, static (p, a) => $"http://{a}:{p}", address);
}

/// <summary>
/// Shared between the reconciler (which knows containers) and the edge (which knows traffic).
/// Counters are plain interlocked fields: recording a request costs a few nanoseconds and no allocation.
/// </summary>
public sealed class ServiceRuntime(string id)
{
    public string Id => id;
    public volatile Backend[] Endpoints = [];
    public volatile RunState State = RunState.Pending;
    public volatile string? Serving;
    public int SleepAfterSeconds;
    public long LastActivity = Stopwatch.GetTimestamp();

    private readonly int[] _latency = new int[Buckets];
    private long _requests, _errors, _bytes;
    private int _cursor;
    private readonly Lock _wakeGate = new();
    private Task<bool>? _waking;

    public const int Buckets = 48;
    private static readonly double[] Bounds = [.. Enumerable.Range(0, Buckets).Select(i => 0.25 * Math.Pow(1.35, i))];

    public int InFlight { get { var n = 0; foreach (var e in Endpoints) n += Volatile.Read(ref e.InFlight); return n; } }
    public void Touch() => Volatile.Write(ref LastActivity, Stopwatch.GetTimestamp());
    public TimeSpan Idle => Stopwatch.GetElapsedTime(Volatile.Read(ref LastActivity));

    public void Record(double ms, bool error, long bytes)
    {
        Interlocked.Increment(ref _requests);
        if (error) Interlocked.Increment(ref _errors);
        Interlocked.Add(ref _bytes, bytes);
        var i = ms <= Bounds[0] ? 0 : Math.Min(Buckets - 1, (int)Math.Ceiling(Math.Log(ms / 0.25) / Math.Log(1.35)));
        Interlocked.Increment(ref _latency[i]);
    }

    /// <summary>Returns [rps, error%, p50, p95] since the last call and resets.</summary>
    public (float Rps, float ErrPct, float P50, float P95) Drain(double seconds)
    {
        var requests = Interlocked.Exchange(ref _requests, 0);
        var errors = Interlocked.Exchange(ref _errors, 0);
        Interlocked.Exchange(ref _bytes, 0);
        Span<int> h = stackalloc int[Buckets];
        var total = 0;
        for (var i = 0; i < Buckets; i++) total += h[i] = Interlocked.Exchange(ref _latency[i], 0);
        if (requests == 0 || total == 0) return (0, 0, 0, 0);
        return ((float)(requests / seconds), 100f * errors / requests, Quantile(h, total, 0.5), Quantile(h, total, 0.95));
    }

    private static float Quantile(ReadOnlySpan<int> h, int total, double q)
    {
        var want = (int)Math.Ceiling(total * q);
        for (var i = 0; i < h.Length; i++) if ((want -= h[i]) <= 0) return (float)Bounds[i];
        return (float)Bounds[^1];
    }

    /// <summary>Least-loaded of two candidates, skipping replicas that just refused a connection.</summary>
    public Backend? Pick(string? group, Backend? not = null)
    {
        var all = Endpoints;
        if (all.Length == 0) return null;
        if (all.Length == 1) return group is null || all[0].Group == group ? all[0] : null;
        var now = Stopwatch.GetTimestamp();
        Backend? best = null, fallback = null;
        var start = (uint)Interlocked.Increment(ref _cursor);
        for (uint i = 0; i < all.Length; i++)
        {
            var e = all[(start + i) % (uint)all.Length];
            if ((group is not null && e.Group != group) || ReferenceEquals(e, not)) continue;
            if (Volatile.Read(ref e.BadUntil) > now) { fallback ??= e; continue; }
            if (best is null || e.InFlight < best.InFlight) best = e;
        }
        return best ?? fallback;
    }

    private int _holding;

    /// <summary>Between two containers there can be a moment with none. Holding the request beats showing an error.</summary>
    public async Task<bool> Hold(TimeSpan atMost, CancellationToken ct, bool files = false)
    {
        if (Interlocked.Increment(ref _holding) > 1000) { Interlocked.Decrement(ref _holding); return false; }
        try
        {
            var start = Stopwatch.GetTimestamp();
            while (files ? Serving is null : Endpoints.Length == 0)
            {
                if (State is RunState.Stopped or RunState.Failed || Stopwatch.GetElapsedTime(start) > atMost) return false;
                await Task.Delay(40, ct);
            }
            return true;
        }
        finally { Interlocked.Decrement(ref _holding); }
    }

    /// <summary>Many requests can arrive for a sleeping service at once; they all share one wake-up.</summary>
    public Task<bool> Wake(Func<string, Task<bool>> starter)
    {
        lock (_wakeGate)
        {
            if (Endpoints.Length > 0) return Task.FromResult(true);
            if (_waking is { IsCompleted: false } running) return running;
            return _waking = Task.Run(() => starter(id));
        }
    }
}

public sealed class Runtimes
{
    private readonly ConcurrentDictionary<string, ServiceRuntime> _all = new(StringComparer.Ordinal);
    public ServiceRuntime For(string id) => _all.GetOrAdd(id, static i => new ServiceRuntime(i));
    public ServiceRuntime? Find(string id) => _all.GetValueOrDefault(id);
    public void Drop(string id) => _all.TryRemove(id, out _);
    public IEnumerable<ServiceRuntime> All => _all.Values;
}
