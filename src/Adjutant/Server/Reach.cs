using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Adjutant.Server;

/// <summary>An action found out, before changing anything, that a person has to agree first.</summary>
public sealed class NeedsPerson(IReadOnlyList<string> reasons) : Exception(string.Join("; ", reasons))
{
    public IReadOnlyList<string> Reasons => reasons;
    public string Lead { get; init; } = "It would control the server";
    /// <summary>For a token that may not even ask.</summary>
    public string Refusal { get; init; } = $"This token may not give anything access to the server itself: {string.Join("; ", reasons)}.";
}

/// <summary>
/// What a compose file asks of the server itself, outside its own containers. A stack that may do these things can do
/// anything on the machine, to every project, so changing one project is not enough permission for it.
/// Known-harmless settings pass and everything else is named, so that a setting Compose gains next year is not missed.
/// </summary>
public static partial class Reach
{
    private static readonly HashSet<string> Harmless = new("""
        image command entrypoint environment ports expose depends_on healthcheck restart labels working_dir user hostname domainname
        stop_signal stop_grace_period init tty stdin_open ulimits shm_size mem_limit mem_reservation memswap_limit mem_swappiness cpus
        cpu_count cpu_percent cpu_shares cpu_quota cpu_period cpuset pids_limit deploy logging extra_hosts dns dns_search dns_opt read_only tmpfs sysctls
        platform pull_policy profiles links configs secrets scale attach annotations group_add oom_score_adj cap_drop blkio_config
        mac_address container_name exclude_from_hc
        """.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);

    private static readonly HashSet<string> Capabilities = new("CHOWN DAC_OVERRIDE FSETID FOWNER MKNOD NET_RAW SETGID SETUID SETFCAP SETPCAP NET_BIND_SERVICE SYS_CHROOT KILL AUDIT_WRITE IPC_LOCK SYS_NICE".Split(' '), StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> Readable = ["/etc/localtime", "/etc/timezone", "/etc/os-release", "/dev/urandom"];

    [GeneratedRegex(@"\$(?:\{([A-Za-z_][A-Za-z0-9_]*)(:?-([^${}]*))?\}|([A-Za-z_][A-Za-z0-9_]*))")] private static partial Regex Variable();

    public static List<string> Of(JsonObject root, IReadOnlyDictionary<string, string> env)
    {
        var found = new List<string>();
        void Add(string s) { if (!found.Contains(s)) found.Add(s); }

        // Compose fills these in later, so look at what they will become. A variable that nobody defined here keeps its
        // dollar sign, and that counts as reaching out: it could come from the environment of the server.
        string Fill(string s) => Variable().Replace(s, m =>
        {
            var known = env.TryGetValue(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[4].Value, out var v);
            return known && v!.Length > 0 ? v : m.Groups[2].Success ? m.Groups[3].Value : known ? "" : m.Value;
        });
        string Of(JsonNode? n) => n is null ? "" : Fill(n.ToString()).Trim();
        static bool Off(JsonNode? n) => n is null || n.GetValueKind() == JsonValueKind.False || n is JsonArray { Count: 0 } || n is JsonObject { Count: 0 };
        static bool Outside(string path) => path.StartsWith('/') || path.StartsWith('~') || path.StartsWith('\\') || path.Contains('$') || path.Split('/').Contains("..");
        static IEnumerable<JsonNode?> Each(JsonNode? n) => n is JsonArray a ? a : n is null ? [] : [n];

        void Path(string who, string source, bool readOnly)
        {
            if (source.StartsWith('.') && source.Split('/').Contains("..")) throw new Refusal($"{who} mounts {source}, which leads out of the stack's own folder.");
            if (!Outside(source) || readOnly && Readable.Contains(source)) return;
            Add(source.EndsWith("docker.sock", StringComparison.Ordinal) || source.EndsWith("podman.sock", StringComparison.Ordinal) ? $"{who} controls Docker through {source}" : $"{who} uses {source} of the server");
        }

        foreach (var (key, value) in root)
        {
            if (key is "services" or "version" or "name" || key.StartsWith("x-", StringComparison.Ordinal)) continue;
            if (key is not ("volumes" or "networks" or "configs" or "secrets")) { if (!Off(value)) Add($"the file uses '{key}'"); continue; }
            foreach (var (name, spec) in value as JsonObject ?? [])
                foreach (var (option, x) in spec as JsonObject ?? [])
                {
                    if (Off(x) || option is "labels" or "internal" or "attachable" or "enable_ipv6" or "enable_ipv4" or "ipam" or "content") continue;
                    if (option == "driver" && Of(x) is "local" or "bridge") continue;
                    if (option == "file" && !Outside(Of(x))) continue;
                    Add(option is "external" or "name" ? $"{name} may belong to another project ({key[..^1]} with '{option}')" : $"the {key[..^1]} {name} uses '{option}'");
                }
        }

        foreach (var (name, node) in root["services"] as JsonObject ?? [])
            foreach (var (key, x) in node as JsonObject ?? [])
            {
                // Images named adj/ were built here, for one service, with that service's code in them.
                if (key == "image" && Of(x).StartsWith("adj/", StringComparison.Ordinal)) Add($"{name} runs {Of(x)}, which was built for another service");
                if (key == "image" && Of(x).Contains('$')) Add($"{name} runs an image that depends on an unknown variable ({x})");
                if (Harmless.Contains(key) || key.StartsWith("x-", StringComparison.Ordinal) || Off(x)) continue;
                switch (key)
                {
                    case "privileged": Add($"{name} runs privileged, with full control of the server"); break;
                    case "volumes":
                        foreach (var v in Each(x))
                        {
                            if (v is JsonObject o) { if (o["type"]?.ToString() is not "tmpfs") Path(name, Of(o["source"]), o["read_only"]?.GetValueKind() == JsonValueKind.True); }
                            else if (Of(v).Split(':') is { Length: >= 2 } p) Path(name, p[0], p.Length > 2 && p[2].Split(',').Contains("ro"));
                            else if (Of(v).Contains('$')) Path(name, Of(v), false);
                        }
                        break;
                    case "volumes_from": foreach (var v in Each(x)) if (Of(v).StartsWith("container:", StringComparison.Ordinal) || Of(v).Contains('$')) Add($"{name} uses the volumes of {Of(v)}"); break;
                    case "networks": break; // names are checked where they are declared
                    case "network_mode": if (Of(x) is not ("bridge" or "none") && !Of(x).StartsWith("service:", StringComparison.Ordinal)) Add($"{name} shares the network of {(Of(x) == "host" ? "the server" : Of(x))}"); break;
                    case "pid" or "ipc" or "uts" or "userns_mode" or "cgroup":
                        if (Of(x) is not ("private" or "shareable") && !Of(x).StartsWith("service:", StringComparison.Ordinal)) Add($"{name} shares the {key.Split('_')[0]} namespace of {(Of(x) == "host" ? "the server" : Of(x))}");
                        break;
                    case "cap_add": foreach (var c in Each(x)) if (!Capabilities.Contains(Of(c).ToUpperInvariant().Replace("CAP_", "", StringComparison.Ordinal))) Add($"{name} gets the kernel capability {Of(c).ToUpperInvariant()}"); break;
                    case "security_opt": foreach (var o in Each(x)) if (Of(o) is not ("no-new-privileges" or "no-new-privileges:true" or "no-new-privileges=true")) Add($"{name} turns off a protection ({Of(o)})"); break;
                    case "devices": foreach (var d in Each(x)) Add($"{name} uses the device {(d is JsonObject o ? Of(o["source"]) : Of(d).Split(':')[0])}"); break;
                    case "post_start" or "pre_stop": if (Each(x).Any(h => !Off(h?["privileged"]))) Add($"{name} runs a privileged {key} command"); break;
                    default: Add($"{name} uses '{key}'"); break;
                }
            }
        return found;
    }
}
