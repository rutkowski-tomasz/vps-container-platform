namespace Adjutant;

/// <summary>Writes the systemd units. The sockets belong to systemd, so restarting or upgrading adj never refuses a connection.</summary>
public static class Install
{
    private const string Units = "/etc/systemd/system";

    public static string Service(string mode, string dataDir) => $"""
        [Unit]
        Description=Adjutant {(mode == "server" ? "control plane" : "node agent")}
        After=network-online.target docker.service
        Wants=network-online.target docker.service
        StartLimitIntervalSec=0

        [Service]
        Type=notify
        ExecStart=/usr/local/bin/adj {mode} --data {dataDir}
        Sockets=adjutant-http.socket adjutant-https.socket adjutant-link.socket{(mode == "server" ? " adjutant-panel.socket" : "")}
        Restart=always
        RestartSec=200ms
        WatchdogSec=90
        TimeoutStopSec=25
        LimitNOFILE=1048576
        # When memory runs out, the kernel should pick an app, not the thing that restarts apps.
        OOMScoreAdjust=-900
        # It needs root for Docker and nothing else of what root can do.
        CapabilityBoundingSet=CAP_NET_BIND_SERVICE CAP_NET_ADMIN CAP_DAC_OVERRIDE CAP_DAC_READ_SEARCH CAP_CHOWN CAP_FOWNER CAP_KILL CAP_SYS_PTRACE CAP_SETUID CAP_SETGID
        NoNewPrivileges=yes
        ProtectSystem=full
        ReadWritePaths=/usr/local/bin {dataDir}
        ProtectHome=yes
        Environment=HOME={dataDir} DOCKER_CONFIG={dataDir}/docker
        ProtectKernelTunables=yes
        ProtectKernelModules=yes
        ProtectClock=yes
        PrivateTmp=yes
        RestrictSUIDSGID=yes
        LockPersonality=yes

        [Install]
        WantedBy=multi-user.target

        """;

    public static string Socket(string name, int port) => $"""
        [Unit]
        Description=Adjutant {name} port

        [Socket]
        ListenStream={port}
        FileDescriptorName={name}
        Service=adjutant.service
        NoDelay=yes
        Backlog=4096
        ReusePort=no

        [Install]
        WantedBy=sockets.target

        """;

    public static async Task<int> Run(string mode, string dataDir)
    {
        if (mode is not ("server" or "agent")) { Console.Error.WriteLine("Usage: adj install server|agent"); return 2; }
        if (!Directory.Exists("/run/systemd/system")) { Console.Error.WriteLine($"This system does not use systemd. Run `adj {mode} --data {dataDir}` under your own supervisor."); return 1; }
        Directory.CreateDirectory(dataDir);
        File.WriteAllText($"{Units}/adjutant.service", Service(mode, dataDir));
        var sockets = new List<(string, int)> { ("http", 80), ("https", 443), ("link", 7443) };
        if (mode == "server") sockets.Add(("panel", 7700));
        var units = sockets.Select(x => $"adjutant-{x.Item1}.socket").ToArray();
        var reopen = false;
        foreach (var (name, port) in sockets) reopen |= Changed($"{Units}/adjutant-{name}.socket", Socket(name, port));
        foreach (var unit in units) reopen = reopen || !(await Proc.Run("systemctl", ["is-active", "--quiet", unit], TimeSpan.FromSeconds(20))).Ok;
        // systemd will not open a socket whose service is running. An update leaves the sockets alone, so nobody is turned away.
        string[][] steps = reopen
            ? [["daemon-reload"], ["enable", .. units, "adjutant.service"], ["stop", "adjutant.service"], ["restart", .. units], ["restart", "adjutant.service"]]
            : [["daemon-reload"], ["enable", .. units, "adjutant.service"], ["restart", "adjutant.service"]];
        foreach (var args in steps)
        {
            var r = await Proc.Run("systemctl", args, TimeSpan.FromSeconds(90));
            if (!r.Ok) { Console.Error.WriteLine($"systemctl {string.Join(' ', args)} failed: {r.Err.Trim()}"); return 1; }
        }
        Console.WriteLine($"Adjutant is running. Logs: journalctl -u adjutant -f");
        return 0;
    }

    private static bool Changed(string path, string text)
    {
        if (File.Exists(path) && File.ReadAllText(path) == text) return false;
        File.WriteAllText(path, text);
        return true;
    }

    /// <summary>Served to `curl … | sudo sh`. Every download from the control plane is checked against its key.</summary>
    public static string JoinScript(string url, string token, string? pin, string? fingerprint) => $$"""
        #!/bin/sh
        # Joins this server to the Adjutant fleet at {{url}}
        set -eu
        main() {
          [ "$(id -u)" = 0 ] || { echo "Run this as root: pipe it into 'sudo sh'." >&2; exit 1; }
          case "$(uname -m)" in x86_64) arch=x64 ;; aarch64|arm64) arch=arm64 ;; *) echo "Unsupported CPU: $(uname -m)" >&2; exit 1 ;; esac
          command -v git >/dev/null || (command -v apt-get >/dev/null && apt-get install -y -qq git >/dev/null) || true
          command -v docker >/dev/null || { echo "Installing Docker"; curl -fsSL https://get.docker.com | sh >/dev/null; }
          systemctl enable --now docker >/dev/null 2>&1 || true
          echo "Downloading adj for $arch"
          curl -fsS {{(pin is null ? "" : $"-k --pinnedpubkey '{pin}' ")}}-o /usr/local/bin/adj.new "{{url}}/join/{{token}}/adj-$arch"
          chmod 755 /usr/local/bin/adj.new && mv /usr/local/bin/adj.new /usr/local/bin/adj
          adj join --url '{{url}}' --token '{{token}}'{{(fingerprint is null ? "" : $" --pin {fingerprint}")}}
          adj install agent
        }
        main

        """;
}
