using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace Adjutant.Server;

/// <summary>
/// Recent samples in memory, minute and quarter-hour rollups in SQLite as packed float blobs.
/// A year of one service at 15-minute resolution is under 1 MB.
/// </summary>
public sealed class Metrics(Store store)
{
    public const int NodeFields = 8, ServiceFields = 7, Width = 8;

    private sealed class Track
    {
        public readonly Queue<(long At, float[] V)> Recent = new();
        public readonly float[] Sum = new float[Width];
        public int Count;
        public long Minute;
        public float[]? Latest;
        public float Peak;       // slowly decaying memory peak
        public long LastTraffic; // unix seconds
        public readonly Dictionary<long, float[]> Dirty1 = [], Dirty15 = [];
        public readonly float[] Sum15 = new float[Width];
        public int Count15;
        public long Slot15;
    }

    private readonly ConcurrentDictionary<string, Track> _tracks = new();
    private readonly ConcurrentDictionary<string, (long At, float[] V)> _perNode = new(); // node|service
    private readonly long _bootAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    public event Action<string, float[]>? Sampled;

    public void Ingest(string node, MetricsFrame f)
    {
        Add(node, f.At, f.Node, memoryIndex: 1);
        foreach (var (service, v) in f.Services)
        {
            _perNode[$"{node}|{service}"] = (f.At, v);
            var s = store.Services.Find(service);
            if (s is null) continue;
            var nodes = s.Placement.Distinct().ToList();
            // A replicated service is reported by several nodes; publish once per round, on the last reporter.
            if (nodes.Count > 1 && nodes[^1] != node && store.Nodes.Find(nodes[^1])?.Status == NodeStatus.Online) continue;
            Add(service, f.At, Combine(service, nodes, f.At), memoryIndex: 1);
        }
    }

    private float[] Combine(string service, List<string> nodes, long now)
    {
        var sum = new float[ServiceFields];
        foreach (var n in nodes)
        {
            if (!_perNode.TryGetValue($"{n}|{service}", out var x) || now - x.At > 90) continue;
            var v = x.V;
            sum[0] += v[0]; sum[1] += v[1];
            if (sum[2] + v[2] > 0) sum[3] = (sum[3] * sum[2] + v[3] * v[2]) / (sum[2] + v[2]);
            sum[2] += v[2];
            sum[4] = Math.Max(sum[4], v[4]); sum[5] = Math.Max(sum[5], v[5]); sum[6] += v[6];
        }
        return sum;
    }

    private void Add(string key, long at, float[] v, int memoryIndex)
    {
        var t = _tracks.GetOrAdd(key, _ => new Track());
        lock (t)
        {
            t.Latest = v;
            t.Recent.Enqueue((at, v));
            while (t.Recent.Count > 240) t.Recent.Dequeue();
            t.Peak = Math.Max(v[memoryIndex], t.Peak * 0.9998f);
            if (v.Length == ServiceFields && v[2] > 0) t.LastTraffic = at;
            var minute = at / 60 * 60;
            if (t.Minute != minute)
            {
                if (t.Count > 0) Close(t);
                (t.Minute, t.Count) = (minute, 0);
                Array.Clear(t.Sum);
            }
            for (var i = 0; i < v.Length; i++) t.Sum[i] += v[i];
            t.Count++;
        }
        Sampled?.Invoke(key, v);
    }

    private static void Close(Track t)
    {
        var avg = new float[Width];
        for (var i = 0; i < Width; i++) avg[i] = t.Sum[i] / t.Count;
        t.Dirty1[t.Minute] = avg;
        var slot = t.Minute / 900 * 900;
        if (slot != t.Slot15) { Array.Clear(t.Sum15); t.Count15 = 0; t.Slot15 = slot; }
        for (var i = 0; i < Width; i++) t.Sum15[i] += avg[i];
        t.Count15++;
        var a15 = new float[Width];
        for (var i = 0; i < Width; i++) a15[i] = t.Sum15[i] / t.Count15;
        t.Dirty15[slot] = a15;
    }

    private static readonly (int Res, int Slots)[] Layouts = [(60, 120), (900, 96)];

    /// <summary>One transaction every few minutes instead of a write per sample.</summary>
    public void Flush()
    {
        var rows = new List<(string, int, long, byte[])>();
        foreach (var (key, t) in _tracks)
        {
            Dictionary<long, float[]> one, fifteen;
            lock (t) { one = new(t.Dirty1); fifteen = new(t.Dirty15); t.Dirty1.Clear(); t.Dirty15.Clear(); }
            foreach (var ((res, slots), dirty) in Layouts.Zip([one, fifteen]))
                foreach (var chunk in dirty.GroupBy(d => d.Key / (res * slots) * (res * slots)))
                {
                    var data = store.GetSeries(key, res, chunk.Key).FirstOrDefault(c => c.Start == chunk.Key).Data ?? Blank(slots);
                    var floats = MemoryMarshal.Cast<byte, float>(data.AsSpan());
                    foreach (var (at, v) in chunk) v.CopyTo(floats[((int)((at - chunk.Key) / res) * Width)..]);
                    rows.Add((key, res, chunk.Key, data));
                }
        }
        if (rows.Count > 0) store.PutSeries(rows);
    }

    private static byte[] Blank(int slots) { var b = new byte[slots * Width * 4]; MemoryMarshal.Cast<byte, float>(b.AsSpan()).Fill(float.NaN); return b; }

    /// <summary>Points as columns: {"t":[...],"v":[[field0...],[field1...]]}. Gaps are null.</summary>
    public (long[] T, float[][] V) Range(string key, TimeSpan span)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var from = now - (long)span.TotalSeconds;
        var points = new SortedDictionary<long, float[]>();
        var (res, slots) = span.TotalHours <= 48 ? Layouts[0] : Layouts[1];
        foreach (var (start, data) in store.GetSeries(key, res, from - res * slots))
        {
            var f = MemoryMarshal.Cast<byte, float>(data.AsSpan());
            for (var i = 0; i < slots; i++) { var at = start + i * res; if (at >= from && !float.IsNaN(f[i * Width])) points[at] = f.Slice(i * Width, Width).ToArray(); }
        }
        if (_tracks.TryGetValue(key, out var t))
            lock (t)
            {
                foreach (var (at, v) in res == 60 ? t.Dirty1 : t.Dirty15) if (at >= from) points[at] = v;
                if (span.TotalMinutes <= 15) { points.Clear(); foreach (var (at, v) in t.Recent) if (at >= from) points[at] = v; }
                else if (points.Count < 5) foreach (var (at, v) in t.Recent) if (at >= from) points.TryAdd(at, v);
            }
        // Thin to what a chart can show.
        var keep = Math.Max(1, points.Count / 400);
        var list = points.Where((_, i) => i % keep == 0).ToList();
        var width = _tracks.GetValueOrDefault(key)?.Latest?.Length ?? Width;
        var cols = new float[width][];
        for (var c = 0; c < width; c++) cols[c] = [.. list.Select(p => c < p.Value.Length ? p.Value[c] : float.NaN)];
        return ([.. list.Select(p => p.Key)], cols);
    }

    public static JsonObject ToJson((long[] T, float[][] V) r)
    {
        static JsonNode? N(float f) => float.IsNaN(f) ? null : JsonValue.Create(MathF.Round(f, 2));
        return new JsonObject { ["t"] = new JsonArray([.. r.T.Select(x => (JsonNode?)JsonValue.Create(x))]), ["v"] = new JsonArray([.. r.V.Select(c => (JsonNode?)new JsonArray([.. c.Select(N)]))]) };
    }

    public float[]? Latest(string key) => _tracks.GetValueOrDefault(key)?.Latest;
    public double PeakMemory(string service) => _tracks.GetValueOrDefault(service)?.Peak ?? 0;
    public double DiskFraction(FleetNode n) => n.Facts.DiskGb > 0 && Latest(n.Id) is { } v ? v[2] / n.Facts.DiskGb : 0;
    public long LastTraffic(string service) => _tracks.GetValueOrDefault(service)?.LastTraffic ?? 0;
    public TimeSpan Watching => TimeSpan.FromSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - _bootAt);
    public void Forget(string key) => _tracks.TryRemove(key, out _);

    /// <summary>Days until the disk is full, by least squares over the last week. Null when flat, shrinking or too little data.</summary>
    public double? DiskFullInDays(FleetNode n)
    {
        var (t, v) = Range(n.Id, TimeSpan.FromDays(7));
        if (t.Length < 24 || t[^1] - t[0] < 6 * 3600 || v.Length < 3 || n.Facts.DiskGb == 0) return null;
        double mx = t.Average(), my = v[2].Average(x => (double)x), sxy = 0, sxx = 0;
        for (var i = 0; i < t.Length; i++) { sxy += (t[i] - mx) * (v[2][i] - my); sxx += (t[i] - mx) * (t[i] - mx); }
        var perDay = sxy / sxx * 86400;
        if (perDay < 0.02) return null;
        var days = (n.Facts.DiskGb - v[2][^1]) / perDay;
        return days < 365 ? days : null;
    }
}
