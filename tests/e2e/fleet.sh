#!/bin/bash
# Three throwaway servers (Debian, systemd, Docker) in containers, with the published binary installed the real way.
#   ADJ_BIN=…/adj ./fleet.sh up      build, boot, install the control plane on vps1
#   ./fleet.sh test                  join the others and run fleet.test.ts
#   ./fleet.sh down
# Needs a privileged Docker daemon and a native (glibc) build of adj.
set -eu
here=$(cd "$(dirname "$0")" && pwd)
bin=${ADJ_BIN:-$here/../../artifacts/adj}
images="traefik/whoami:latest node:22-alpine postgres:17-alpine"
work=${TMPDIR:-/tmp}/adj-fleet

down() { docker rm -fv vps1 vps2 vps3 >/dev/null 2>&1 || true; docker network rm adj-fleet >/dev/null 2>&1 || true; rm -rf "$work"; }

up() {
  down; mkdir -p "$work"
  cp -r "$here/fleet/." "$work/image"
  if [ -n "${PROXY_CA:-}" ]; then cp "$PROXY_CA" "$work/image/ca.crt"; else : > "$work/image/ca.crt"; fi
  docker build -q --network host --build-arg http_proxy="${HTTPS_PROXY:-}" --build-arg https_proxy="${HTTPS_PROXY:-}" -t adj-vps "$work/image" >/dev/null
  docker network create --subnet 172.31.7.0/24 adj-fleet >/dev/null
  for i in $images; do docker image inspect "$i" >/dev/null 2>&1 || docker pull -q "$i" >/dev/null; done
  docker save $images -o "$work/images.tar"
  for n in 1 2 3; do (
    docker run -d --name "vps$n" --hostname "vps$n" --network adj-fleet --ip "172.31.7.1$n" --privileged --cgroupns=private --tmpfs /run --tmpfs /run/lock -v "$work/images.tar:/images.tar:ro" adj-vps >/dev/null
    for _ in $(seq 60); do docker exec "vps$n" docker info >/dev/null 2>&1 && break; sleep .5; done
    docker exec "vps$n" docker load -q -i /images.tar >/dev/null
  ) & done; wait
  docker cp -q "$bin" vps1:/usr/local/bin/adj
  docker exec vps1 adj install server
  for _ in $(seq 100); do docker exec vps1 curl -skf https://127.0.0.1:7700/healthz >/dev/null && break; sleep .1; done
}

case ${1:-} in
  up) up ;;
  down) down ;;
  test)
    export ADJ_URL=https://172.31.7.11:7700 ADJ_EDGE=http://172.31.7.11
    ADJ_TOKEN=$(docker exec vps1 cat /var/lib/adjutant/local-token); export ADJ_TOKEN
    ADJ_CA=$work/panel.pem; export ADJ_CA
    openssl s_client -connect 172.31.7.11:7700 </dev/null 2>/dev/null | openssl x509 >"$ADJ_CA"
    cd "$here"; exec bun test fleet.test.ts ;;
  *) echo "usage: $0 up|test|down" >&2; exit 2 ;;
esac
