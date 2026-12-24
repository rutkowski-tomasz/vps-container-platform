#!/bin/bash
# What a fresh Adjutant, Dokploy and Coolify use while nothing happens, each alone on a throwaway server
# (the image of tests/e2e/fleet: Debian, systemd, Docker). Follows their own installers step by step.
#   ADJ_BIN=…/adj ./others.sh up         boot the three servers and install
#   ./others.sh measure [seconds]        all three at the same time, default 300
#   ./others.sh down
# Needs a privileged Docker daemon, internet access and the image adj-vps, which ../e2e/fleet.sh up builds.
set -eu
here=$(cd "$(dirname "$0")" && pwd)
bin=${ADJ_BIN:-$here/../../artifacts/adj}
dokploy="dokploy/dokploy:latest postgres:16 traefik:v3.8.0"
coolify="ghcr.io/coollabsio/coolify:latest postgres:15-alpine redis:7-alpine"

boot() {
  docker run -d --name "vps-$1" --hostname "vps-$1" --privileged --cgroupns=private --tmpfs /run --tmpfs /run/lock adj-vps >/dev/null
  for _ in $(seq 60); do docker exec "vps-$1" docker info >/dev/null 2>&1 && break; sleep .5; done
}
give() { # through this machine's Docker, so that the servers need no way to the internet
  local to=$1; shift
  for i in "$@"; do docker image inspect "$i" >/dev/null 2>&1 || docker pull -q "$i" >/dev/null; done
  docker save "$@" | docker exec -i "$to" docker load -q >/dev/null
}

install_dokploy() { docker exec -i vps-dokploy bash -s <<'S'
set -e
docker swarm init --advertise-addr "$(hostname -i | cut -d' ' -f1)" >/dev/null
docker network create --driver overlay --attachable dokploy-network >/dev/null
mkdir -p /etc/dokploy
openssl rand -hex 16 | docker secret create dokploy_postgres_password - >/dev/null
openssl rand -hex 32 | docker secret create dokploy_auth_secret - >/dev/null
# dnsrr is what their installer uses on kernels without IPVS.
new() { docker service create -d --no-resolve-image --endpoint-mode dnsrr --constraint 'node.role==manager' --network dokploy-network --secret source=dokploy_postgres_password,target=/run/secrets/postgres_password -e POSTGRES_PASSWORD_FILE=/run/secrets/postgres_password "$@" >/dev/null; }
new --name dokploy-postgres -e POSTGRES_USER=dokploy -e POSTGRES_DB=dokploy --mount type=volume,source=dokploy-postgres,target=/var/lib/postgresql/data postgres:16
new --name dokploy --mount type=bind,source=/var/run/docker.sock,target=/var/run/docker.sock --mount type=bind,source=/etc/dokploy,target=/etc/dokploy --mount type=volume,source=dokploy,target=/root/.docker --secret source=dokploy_auth_secret,target=/run/secrets/dokploy_auth_secret --publish published=3000,target=3000,mode=host -e RELEASE_TAG=latest -e BETTER_AUTH_SECRET_FILE=/run/secrets/dokploy_auth_secret dokploy/dokploy:latest
until [ -f /etc/dokploy/traefik/traefik.yml ] && curl -s -o /dev/null http://127.0.0.1:3000/; do sleep 1; done
docker run -d --name dokploy-traefik --restart always --network dokploy-network -v /etc/dokploy/traefik/traefik.yml:/etc/traefik/traefik.yml -v /etc/dokploy/traefik/dynamic:/etc/dokploy/traefik/dynamic -v /var/run/docker.sock:/var/run/docker.sock:ro -p 80:80/tcp -p 443:443/tcp -p 443:443/udp traefik:v3.8.0 >/dev/null
S
}

install_coolify() {
  docker exec vps-coolify mkdir -p /data/coolify/source
  for f in docker-compose.yml docker-compose.prod.yml; do curl -fsS "https://cdn.coollabs.io/coolify/$f" | docker exec -i vps-coolify sh -c "cat > /data/coolify/source/$f"; done
  docker exec -i vps-coolify bash -s <<'S'
set -e
cd /data/coolify/source
mkdir -p ../ssh/keys ../ssh/mux ../applications ../databases ../services ../backups ../images
{ echo "APP_NAME=Coolify"; echo "APP_KEY=base64:$(openssl rand -base64 32)"; echo "DB_USERNAME=coolify"; echo "REGISTRY_URL=ghcr.io"
  for k in APP_ID DB_PASSWORD REDIS_PASSWORD PUSHER_APP_ID PUSHER_APP_KEY PUSHER_APP_SECRET; do echo "$k=$(openssl rand -hex 16)"; done; } > .env
chown -R 9999:root /data/coolify; chmod -R 700 /data/coolify
docker network create --attachable coolify >/dev/null
docker compose --env-file .env -f docker-compose.yml -f docker-compose.prod.yml up -d --pull never >/dev/null 2>&1
if [ ! -e /proc/net/if_inet6 ]; then # its nginx insists on IPv6, which this kernel may not have
  sleep 5; docker exec coolify sh -c 'sed -i "/\[::\]/d" /etc/nginx/site-opts.d/http* /etc/nginx/sites-available/ssl-full*'
fi
until curl -sf -o /dev/null http://127.0.0.1:8000/api/health; do sleep 1; done
S
}

# Runs inside a server. CPU comes from the containers' own counters, which include their health checks.
measure() { docker exec -i "vps-$1" bash -s "$2" <<'S'
hz=$(getconf CLK_TCK)
tree() { for p in $1; do echo "$p"; tree "$(cat /proc/"$p"/task/*/children 2>/dev/null)"; done; }
ticks() { for p in $1; do cat "/proc/$p/stat"; done | sed 's/.*) //' | awk -v hz="$hz" '{ t += $12 + $13 + $14 + $15 } END { print t * 1000 / hz }'; }
adj=$(systemctl show -p MainPID --value adjutant 2>/dev/null | grep -v '^0$')
own() {
  if [ -n "$adj" ]; then ticks "$adj"; return; fi
  for id in $(docker ps -q --no-trunc); do curl -s --unix-socket /var/run/docker.sock "http://d/containers/$id/stats?stream=false&one-shot=1" | grep -o '"total_usage":[0-9]*' | head -1 | cut -d: -f2; done | awk '{ t += $1 } END { print t / 1e6 }'
}
engine=$(pidof dockerd containerd)
a=$(own); d=$(ticks "$engine"); s=$(date +%s%N); sleep "$1"
b=$(own); e=$(ticks "$engine"); t=$(date +%s%N)
if [ -n "$adj" ]; then all=$adj; else all=$(tree "$(docker inspect -f '{{.State.Pid}}' $(docker ps -q))" | sort -un); fi
sum() { for p in $all; do cat "/proc/$p/$1" 2>/dev/null; done | awk -v k="$2" '$1 ~ k { t += $2 } END { printf "%.0f", t / 1024 }'; }
awk -v h="$(hostname)" -v n="$(echo $all | wc -w)" -v p="$(sum smaps_rollup '^Pss:')" -v m="$(sum status '^Rss(Anon|Shmem):')" -v a="$a" -v b="$b" -v d="$d" -v e="$e" -v w="$(((t - s) / 1000))" \
  'BEGIN { printf "%s: %d processes, PSS %s MB, private %s MB, CPU %.3f%% of a core, Docker engine %.3f%%\n", h, n, p, m, (b - a) / w * 100000, (e - d) / w * 100000 }'
S
}

case ${1:-} in
  up)
    boot adj; docker cp -q "$bin" vps-adj:/usr/local/bin/adj; docker exec vps-adj adj install server >/dev/null
    # shellcheck disable=SC2086
    { boot dokploy; give vps-dokploy $dokploy; install_dokploy; }
    # shellcheck disable=SC2086
    { boot coolify; give vps-coolify $coolify; install_coolify; }
    docker ps --format '{{.Names}} {{.Status}}' --filter name=vps- ;;
  measure) for v in adj dokploy coolify; do measure "$v" "${2:-300}" & done; wait ;;
  down) docker rm -fv vps-adj vps-dokploy vps-coolify >/dev/null 2>&1 || true ;;
  *) echo "usage: $0 up|measure [seconds]|down" >&2; exit 2 ;;
esac
