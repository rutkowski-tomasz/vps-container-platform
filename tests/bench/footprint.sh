#!/bin/bash
# What adj costs when nothing happens: start-up time, memory and CPU with a handful of services running.
#   ADJ_BIN=…/adj ./footprint.sh        SERVICES and IDLE_SECONDS change the setting
# It starts its own control plane, so do not run it next to a real installation or while anything else is busy.
set -eu
here=$(cd "$(dirname "$0")" && pwd)
bin=${ADJ_BIN:-$here/../../artifacts/adj}
services=${SERVICES:-10} idle=${IDLE_SECONDS:-120}
work=$(mktemp -d "${TMPDIR:-/tmp}/adj-bench-XXXXXX")
export ADJ_DATA=$work/data ADJ_BIN=$bin ADJ_LINK=17443 ADJ_PLAIN=1 ADJ_HTTP=8080 ADJ_HTTPS=8443 ADJ_PANEL_PORT=7700 ADJ_IP=127.0.0.1
run="$here/../e2e/run.sh"
trap '"$run" stop' EXIT

pid() { cat "$ADJ_DATA/adj.pid"; }
mem() { awk '/^VmRSS|^RssAnon/ { printf "%s %.1f MB  ", $1, $2 / 1024 }' "/proc/$(pid)/status"; echo; }
ticks() { awk '{ print $14 + $15 }' "/proc/$(pid)/stat"; }
now() { date +%s%N; }
# From the start of the process until an app behind it answers, over a loop that asks every 5 ms.
start_time() {
  "$run" stop; local t0; t0=$(now)
  nohup "$bin" server >>"$ADJ_DATA/adj.log" 2>&1 & echo $! >"$ADJ_DATA/adj.pid"
  until curl -sf -o /dev/null -H 'Host: app1.localhost' http://127.0.0.1:8080/ 2>/dev/null; do sleep .005; done
  echo $((($(now) - t0) / 1000000))
}

"$run" start
for i in $(seq "$services"); do "$bin" service.create name="app$i" image=traefik/whoami port=80 domain="app$i.localhost" >/dev/null; done
echo "binary: $(du -m "$(readlink -f "$bin")" | cut -f1) MB"
echo "from process start to the first proxied answer, five times: $(for _ in 1 2 3 4 5; do start_time; done | tr '\n' ' ')ms"
sleep 30
echo "memory 30 s after start: $(mem)"
a=$(ticks); sleep "$idle"; b=$(ticks)
echo "CPU while idle: $(awk -v d=$((b - a)) -v s="$idle" -v hz="$(getconf CLK_TCK)" 'BEGIN { printf "%.3f%% of one core (%d ms in %d s)", d / hz / s * 100, d * 1000 / hz, s }')"
echo "memory after that: $(mem)"
