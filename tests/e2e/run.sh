#!/bin/bash
# Runs a private control plane for the end-to-end tests.
#   ./run.sh start|stop|restart     manage it
#   ./run.sh test [suite ...]       run suites (default: all) against it, in parallel where they allow it
# Needs Docker and bun. It owns every container labelled adj.svc on this Docker daemon, so do not run it next to a real installation.
set -u
here=$(cd "$(dirname "$0")" && pwd)
export ADJ_DATA=${ADJ_DATA:-/tmp/adj-e2e}
export ADJ_PLAIN=1 ADJ_HTTP=8080 ADJ_HTTPS=8443 ADJ_PANEL_PORT=7700 ADJ_LINK=7443 ADJ_IP=${ADJ_IP:-127.0.0.1}
export ADJ_HETZNER_URL=http://127.0.0.1:9901/v1 ADJ_CLOUDFLARE_URL=http://127.0.0.1:9902 ADJ_TELEGRAM_URL=http://127.0.0.1:9903 ADJ_ACME_CA=$ADJ_DATA/acme-ca.pem
export ADJ_BIN=${ADJ_BIN:-$here/../../artifacts/adj} ADJ_RESTART="$here/run.sh"
pid=$ADJ_DATA/adj.pid log=$ADJ_DATA/adj.log
mkdir -p "$ADJ_DATA"

stop() { [ -f "$pid" ] || return 0; kill "$(cat "$pid")" 2>/dev/null; for _ in $(seq 100); do kill -0 "$(cat "$pid")" 2>/dev/null || break; sleep .1; done; rm -f "$pid"; }
start() {
  nohup "$ADJ_BIN" server >>"$log" 2>&1 & echo $! >"$pid"
  for _ in $(seq 400); do curl -sf http://127.0.0.1:7700/healthz >/dev/null && return 0; sleep .05; done
  echo "the control plane did not start:"; tail -20 "$log"; return 1
}

case ${1:-test} in
  start) start ;;
  stop) stop ;;
  kill) kill -9 "$(cat "$pid")"; rm -f "$pid" ;;
  restart) stop; start ;;
  test)
    shift || true
    cd "$here" || exit 1
    suites=("$@"); [ ${#suites[@]} -gt 0 ] || suites=(core access assistant git images backups secrets gateway safety telegram platform restart recovery)
    curl -sf http://127.0.0.1:7700/healthz >/dev/null || start || exit 1
    failed=0
    # platform and assistant change fleet-wide settings and answer requests, and restart takes the server away, so each of those runs alone.
    # recovery also wipes the data.
    together=(); alone=()
    for s in "${suites[@]}"; do case $s in platform|assistant|restart|recovery|telegram) alone+=("$s") ;; *) together+=("$s") ;; esac; done
    pids=(); for s in "${together[@]}"; do timeout "${LIMIT:-300}" bun test "$s.test.ts" >"$ADJ_DATA/$s.log" 2>&1 & pids+=($!); done
    for p in "${pids[@]}"; do wait "$p" || failed=1; done
    for s in "${alone[@]}"; do timeout "${LIMIT:-300}" bun test "$s.test.ts" >"$ADJ_DATA/$s.log" 2>&1 || failed=1; done
    for s in "${suites[@]}"; do echo "== $s"; grep -E "^\((pass|fail)\)|^error|^ *[0-9]+ (pass|fail)$|Received|Expected|timed out|^      [0-9a-z]" "$ADJ_DATA/$s.log" | cut -c1-400 | head -80; done
    exit $failed ;;
  *) echo "usage: $0 start|stop|restart|test [suite ...]"; exit 2 ;;
esac
