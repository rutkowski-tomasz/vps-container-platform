# Measurements

Taken on 2026-12-24 with the published x64 build, on a virtual machine with four Xeon cores at 2.1 GHz and 16 GB, Linux 6.18, Docker 29.
Everything ran on that one machine: compare the rows with each other, not with numbers from elsewhere.

## The edge against other proxies

`ADJ_BIN=…/adj ROUNDS=5 LINGER=33 tests/bench/proxy.sh`

One CPU core for the proxy, one for the backend (nginx with a 1 KB answer from memory), two for `wrk`. Each proxy forwards
to the same container over the Docker bridge with keep-alive to the backend, plain HTTP, no access log. The others run
from their official images with the settings in the script, limited to 256 MB, with `GOMAXPROCS=1` for the two written in
Go. adj also runs its whole control plane in that process. Five rounds of 8 seconds, taking turns; the table shows the
round with the median throughput.

| proxy | connections | requests/s | p50 | p99 | private memory right after |
|---|---|---|---|---|---|
| nginx | 8 | 29,528 | 0.27 ms | 0.40 ms | 4 MB |
| **adj** | 8 | 17,951 | 0.42 ms | 0.86 ms | 24 MB |
| Traefik 3 | 8 | 14,640 | 0.45 ms | 2.13 ms | 46 MB |
| Caddy 2 | 8 | 11,524 | 0.54 ms | 2.33 ms | 20 MB |
| nginx | 64 | 43,277 | 1.44 ms | 2.21 ms | 4 MB |
| **adj** | 64 | 23,011 | 2.72 ms | 4.26 ms | 24 MB |
| Traefik 3 | 64 | 14,301 | 4.02 ms | 14.91 ms | 46 MB |
| Caddy 2 | 64 | 11,062 | 4.97 ms | 13.02 ms | 20 MB |

The backend alone answered 57,731 (8 connections) and 115,613 (64) requests per second, so it was not the limit.
nginx is about twice as fast per core. 33 seconds after the last round adj was back at 14 MB private memory, 41 MB RSS.

<details><summary>All rounds: proxy, connections, round, requests/s, p50, p99</summary>

```
direct 8 1 45535 141.00us 4.39ms
direct 64 1 59413 821.00us 10.41ms
nginx 8 1 28844 270.00us 1.13ms
nginx 64 1 44653 1.41ms 1.96ms
caddy 8 1 11738 533.00us 2.33ms
caddy 64 1 11243 4.90ms 12.93ms
traefik 8 1 15151 444.00us 2.02ms
traefik 64 1 14831 3.89ms 14.36ms
adj 8 1 18437 403.00us 1.18ms
adj 64 1 23011 2.72ms 4.26ms
direct 8 2 57731 123.00us 2.82ms
direct 64 2 116964 424.00us 6.73ms
nginx 8 2 30446 260.00us 376.00us
nginx 64 2 43277 1.44ms 2.21ms
caddy 8 2 11524 539.00us 2.33ms
caddy 64 2 10688 5.07ms 13.56ms
traefik 8 2 14403 461.00us 2.34ms
traefik 64 2 14301 4.02ms 14.91ms
adj 8 2 15840 439.00us 4.24ms
adj 64 2 22188 2.74ms 6.30ms
direct 8 3 48863 135.00us 3.95ms
direct 64 3 95261 515.00us 6.24ms
nginx 8 3 23847 271.00us 4.93ms
nginx 64 3 42569 1.47ms 2.25ms
caddy 8 3 11368 539.00us 2.44ms
caddy 64 3 10940 4.99ms 13.22ms
traefik 8 3 14955 441.00us 2.04ms
traefik 64 3 15677 3.65ms 13.98ms
adj 8 3 17951 422.00us 0.86ms
adj 64 3 23171 2.69ms 4.36ms
direct 8 4 59407 120.00us 0.97ms
direct 64 4 121906 405.00us 7.41ms
nginx 8 4 29528 269.00us 400.00us
nginx 64 4 43333 1.45ms 2.02ms
caddy 8 4 12335 510.00us 2.23ms
caddy 64 4 11308 4.88ms 12.46ms
traefik 8 4 14640 453.00us 2.13ms
traefik 64 4 14239 4.10ms 14.54ms
adj 8 4 18671 410.00us 816.00us
adj 64 4 23524 2.66ms 4.24ms
direct 8 5 59879 119.00us 1.29ms
direct 64 5 115613 426.00us 5.94ms
nginx 8 5 30970 256.00us 419.00us
nginx 64 5 42963 1.46ms 2.10ms
caddy 8 5 11498 530.00us 2.39ms
caddy 64 5 11062 4.97ms 13.02ms
traefik 8 5 14528 454.00us 2.20ms
traefik 64 5 13560 4.22ms 15.54ms
adj 8 5 16606 446.00us 1.05ms
adj 64 5 22308 2.81ms 4.70ms
```

</details>

## At rest

`ADJ_BIN=…/adj tests/bench/footprint.sh` with ten running services on one server, nobody looking at the control room:

| | |
|---|---|
| binary, everything included | 24 MB |
| memory 30 s after start, and two minutes later | 42.8 MB RSS, of which 16.7 MB private and the rest pages of the binary itself |
| CPU over two idle minutes | 30 ms, that is 0.025 % of one core |
| process start to the first proxied answer, five times | 456, 410, 395, 369, 454 ms |

Measured again before the end, after moving with data and email were added: 42.2 MB RSS, 16.8 MB private, 0.033 % of one core,
and 400 to 620 ms to the first answer over twenty starts, depending on what else the machine did.

This is the control plane, the node agent and the edge together. In the fleet of three (`tests/e2e/fleet.sh`) a server
that only runs the agent and the edge used 40 MB RSS, 17 MB private.

What brought it down from 53 MB at rest and 151 MB private memory under load: no file watcher over the whole disk (the
ASP.NET default), a first-generation budget of 4 MB instead of one derived from the host's cache, and one full collection
once it is quiet after a busy spell.

## Next to Dokploy and Coolify, at rest

`ADJ_BIN=…/adj tests/bench/others.sh up && tests/bench/others.sh measure 300`

Three fresh installations at the same time, each alone on its own throwaway server (Debian 12 with systemd and Docker 29 in
a container on the machine above), nothing deployed, no owner registered. Dokploy v0.31.13 (with its PostgreSQL and
Traefik) and Coolify 4.7.13 (with its PostgreSQL and Redis; it only starts its proxy later, so that is missing here) were
installed with the steps of their own installers. Two runs of five minutes, the first right after the installation and the
second a quarter of an hour later:

| | processes | memory (PSS) | of that private | CPU, share of one core | Docker engine meanwhile |
|---|---|---|---|---|---|
| **adj** | 1 | 34 MB, 34 MB | 17 MB, 17 MB | 0.023 %, 0.027 % | 0.08 %, 0.07 % |
| Dokploy | 12 | 338 MB, 340 MB | 216 MB, 218 MB | 0.29 %, 0.23 % | 0.62 %, 0.59 % |
| Coolify | 34 | 497 MB, 498 MB | 476 MB, 477 MB | 6.1 %, 6.0 % | 0.44 %, 0.42 % |

PSS counts shared pages once over all processes. CPU includes health checks and jobs that come and go. What to know about
the fairness of it: this machine's kernel has no IPv6 and no IPVS, so Coolify's nginx had its IPv6 listeners removed and
Dokploy's services use `--endpoint-mode dnsrr`, the switch its installer has for such kernels. Coolify also tried in vain to
reach its own server over SSH every minute, because a fresh installation without the installer's SSH key cannot; how much of
its CPU time that is was not measured.
