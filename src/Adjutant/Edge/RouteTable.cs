using System.Collections.Frozen;

namespace Adjutant.Edge;

/// <summary>Immutable host → path lookup. Swapped whole on change, so requests never take a lock.</summary>
public sealed class RouteTable
{
    private readonly FrozenDictionary<string, Route[]> _hosts;
    private readonly (string Suffix, Route[] Routes)[] _wildcards;

    public static readonly RouteTable Empty = new([]);

    public RouteTable(IReadOnlyList<Route> routes)
    {
        var groups = routes.GroupBy(r => r.Host.ToLowerInvariant()).Select(g => (Host: g.Key, Routes: g.OrderByDescending(r => r.PathPrefix.Length).ToArray())).ToList();
        _hosts = groups.Where(g => !g.Host.StartsWith("*.", StringComparison.Ordinal)).ToFrozenDictionary(g => g.Host, g => g.Routes, StringComparer.OrdinalIgnoreCase);
        _wildcards = [.. groups.Where(g => g.Host.StartsWith("*.", StringComparison.Ordinal)).Select(g => (g.Host[1..], g.Routes)).OrderByDescending(g => g.Item1.Length)];
    }

    public Route? Match(string host, string path)
    {
        if (!_hosts.TryGetValue(host, out var routes))
        {
            foreach (var (suffix, r) in _wildcards) if (host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) { routes = r; break; }
            if (routes is null) return null;
        }
        // Many apps treat //admin like /admin, so a password or limit on /admin has to cover both.
        if (path.Contains("//", StringComparison.Ordinal)) path = "/" + string.Join('/', path.Split('/', StringSplitOptions.RemoveEmptyEntries));
        foreach (var r in routes) if (Covers(r.PathPrefix, path)) return r;
        return null;
    }

    /// <summary>/api covers /api and /api/x but not /apiary.</summary>
    internal static bool Covers(string prefix, string path)
    {
        if (prefix.Length <= 1) return true;
        var p = prefix.AsSpan().TrimEnd('/');
        return path.AsSpan().StartsWith(p, StringComparison.Ordinal) && (path.Length == p.Length || path[p.Length] == '/');
    }
}
