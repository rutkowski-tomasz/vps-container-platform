#!/bin/bash
# The edge of adj against nginx, Caddy and Traefik: same machine, same backend, one CPU core each.
#   ADJ_BIN=…/adj ./proxy.sh            prints a Markdown table; ROUNDS, SECONDS_EACH and PROXIES="nginx adj" change what is run
# Needs Docker, wrk and four cores: 0 runs the proxy, 1 the backend, 2 and 3 the load.
# It starts its own control plane, so do not run it next to a real installation or while anything else is busy.
set -eu
here=$(cd "$(dirname "$0")" && pwd)
bin=${ADJ_BIN:-$here/../../artifacts/adj}
rounds=${ROUNDS:-3} each=${SECONDS_EACH:-8} proxies=${PROXIES:-nginx caddy traefik adj}
work=$(mktemp -d "${TMPDIR:-/tmp}/adj-bench-XXXXXX")
export ADJ_DATA=$work/data ADJ_BIN=$bin ADJ_LINK=17443

finish() {
  "$here/../e2e/run.sh" stop || true
  docker stop -t 1 bench-backend bench-nginx bench-caddy bench-traefik >/dev/null 2>&1 || true
}
trap finish EXIT

# ── The backend: nginx with a 1 KB answer from memory ───────────────────────
body=$(head -c 1024 /dev/zero | tr '\0' x)
cat > "$work/backend.conf" <<C
worker_processes 1; events { worker_connections 4096; }
http { access_log off; keepalive_requests 1000000; server { listen 80; listen 18080; location / { default_type text/plain; return 200 "$body"; } } }
C
docker run -d --rm --name bench-backend --cpuset-cpus 1 -p 18080:80 -v "$work/backend.conf:/etc/nginx/nginx.conf:ro" nginx:alpine >/dev/null
ip=$(docker inspect -f '{{.NetworkSettings.Networks.bridge.IPAddress}}' bench-backend)

# ── The others, each as its documentation recommends for a reverse proxy with keep-alive ──
cat > "$work/nginx.conf" <<C
worker_processes 1; events { worker_connections 4096; }
http { access_log off; keepalive_requests 1000000;
  upstream app { server $ip:80; keepalive 256; keepalive_requests 1000000; }
  server { listen 18081; server_name bench.localhost; location / { proxy_pass http://app; proxy_http_version 1.1; proxy_set_header Connection ""; proxy_set_header Host \$host; proxy_set_header X-Forwarded-For \$remote_addr; proxy_set_header X-Forwarded-Proto \$scheme; } } }
C
printf '{\n  admin off\n  auto_https off\n}\nhttp://bench.localhost:18082 {\n  reverse_proxy %s:80 {\n    transport http {\n      keepalive_idle_conns_per_host 256\n    }\n  }\n}\n' "$ip" > "$work/Caddyfile"
cat > "$work/traefik.yml" <<C
global: { checkNewVersion: false, sendAnonymousUsage: false }
entryPoints: { web: { address: ":18083" } }
serversTransport: { maxIdleConnsPerHost: 256 }
providers: { file: { filename: /etc/traefik/dynamic.yml } }
log: { level: ERROR }
C
printf 'http:\n  routers: { app: { rule: "Host(`bench.localhost`)", service: app, entryPoints: [web] } }\n  services: { app: { loadBalancer: { servers: [ { url: "http://%s:80" } ] } } }\n' "$ip" > "$work/dynamic.yml"
one() { name=$1; shift; docker run -d --rm --name "bench-$name" --network host --cpuset-cpus 0 --memory 256m --memory-swap 256m "$@" >/dev/null; }
one nginx -v "$work/nginx.conf:/etc/nginx/nginx.conf:ro" nginx:alpine
one caddy -e GOMAXPROCS=1 -v "$work/Caddyfile:/etc/caddy/Caddyfile:ro" caddy:2-alpine
one traefik -e GOMAXPROCS=1 -v "$work/traefik.yml:/etc/traefik/traefik.yml:ro" -v "$work/dynamic.yml:/etc/traefik/dynamic.yml:ro" traefik:v3

# ── adj, with the same nginx as a service it runs itself ────────────────────
taskset -c 0 "$here/../e2e/run.sh" start
adj() { "$bin" "$@"; }
tag=adj-bench-backend:1
printf 'FROM nginx:alpine\nCOPY backend.conf /etc/nginx/nginx.conf\n' | docker build -q -t "$tag" -f - "$work" >/dev/null
adj service.create name=bench image="$tag" port=80 domain=bench.localhost >/dev/null
docker update --cpuset-cpus 1 "$(docker ps -q --filter label=adj.name=main/bench)" >/dev/null 2>&1 || docker ps --format '{{.Names}} {{.Labels}}'

pid_of() { if [ "$1" = adj ]; then cat "$ADJ_DATA/adj.pid"; else docker inspect -f '{{.State.Pid}}' "bench-$1"; fi; }
port_of() { case $1 in nginx) echo 18081 ;; caddy) echo 18082 ;; traefik) echo 18083 ;; adj) echo 8080 ;; direct) echo 18080 ;; esac; }
# nginx answers from a child of the process Docker knows.
tree() { echo "$1"; cat "/proc/$1/task/$1/children" 2>/dev/null | tr ' ' '\n'; }
rss() { local t=0; for p in $(tree "$1"); do t=$((t + $(awk '/^RssAnon/ { print $2 }' "/proc/$p/status"))); done; echo $((t / 1024)); }

load() { taskset -c 2,3 wrk -t2 -c"$2" -d"$3s" --latency -H 'Host: bench.localhost' "http://127.0.0.1:$(port_of "$1")/"; }
for p in $proxies; do load $p 64 3 >/dev/null; done # warm up
for r in $(seq "$rounds"); do
  for p in direct $proxies; do
    for c in 8 64; do
      load $p $c "$each" > "$work/$p-$c-$r.txt"
      awk -v p=$p -v c=$c -v r="$r" '/Requests\/sec/ { rps = $2 } $1 == "50%" { a = $2 } $1 == "99%" { b = $2 } /Non-2xx|Socket errors/ { bad = $0 } END { printf "%s %s %s %d %s %s %s\n", p, c, r, rps, a, b, bad }' "$work/$p-$c-$r.txt" | tee -a "$work/all.txt"
    done
  done
done
echo
echo "| proxy | connections | requests/s (median of $rounds) | p50 | p99 | private memory right after |"
echo "|---|---|---|---|---|---|"
for c in 8 64; do for p in direct $proxies; do
  line=$(awk -v p=$p -v c=$c '$1 == p && $2 == c' "$work/all.txt" | sort -k4,4n | sed -n "$(((rounds + 1) / 2))p")
  read -r _ _ _ rps a b _ <<< "$line"
  if [ $p = direct ]; then m=–; else m="$(rss "$(pid_of $p)") MB"; fi
  echo "| $p | $c | $rps | $a | $b | $m |"
done; done
if [ -n "${LINGER:-}" ]; then
  sleep "$LINGER"; echo; echo "adj $LINGER s later: $(rss "$(pid_of adj)") MB private, $(awk '/^VmRSS/ { print int($2 / 1024) }' "/proc/$(pid_of adj)/status") MB RSS"
fi
