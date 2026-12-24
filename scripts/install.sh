#!/bin/sh
# Installs Adjutant on this server, or updates it. Safe to run again.
#
#   curl -fsSL https://github.com/rutkowski-tomasz/vps-container-platform/releases/latest/download/install.sh | sudo sh
#   sudo ADJ_BINARY=./artifacts/adj sh scripts/install.sh          # with a program you built yourself
#   … | sudo sh -s -- recover --endpoint … --bucket … --access-key …   # rebuild a lost control plane, see docs/ARCHITECTURE.md
set -eu

releases=${ADJ_RELEASES:-https://github.com/rutkowski-tomasz/vps-container-platform/releases/latest/download}
data=${ADJ_DATA:-/var/lib/adjutant}
bin=/usr/local/bin/adj

say() { printf '%s\n' "$*"; }
fail() { printf '%s\n' "$*" >&2; exit 1; }

# The whole script is read before any of it runs, so a download that breaks off halfway does nothing.
main() {
  [ "$(id -u)" = 0 ] || fail "Run this as root, for example with sudo."
  [ "$(uname -s)" = Linux ] || fail "Adjutant runs on Linux servers. On your own computer, copy the adj program and use 'adj login'."
  [ -d /run/systemd/system ] || fail "This server does not use systemd, which the installer needs."
  case "$(uname -m)" in x86_64) arch=x64 ;; aarch64 | arm64) arch=arm64 ;; *) fail "There is no build for this processor: $(uname -m)." ;; esac

  if [ ! -e /etc/systemd/system/adjutant.service ]; then
    for port in 80 443 7443 7700; do
      if ss -Hltn "sport = :$port" 2>/dev/null | grep -q .; then
        fail "Port $port is taken by $(ss -Hltnp "sport = :$port" | grep -o '"[^"]*"' | head -n 1 | tr -d '"' || true). Adjutant answers web traffic itself, so stop that first."
      fi
    done
  elif [ -e "$data/membership.json" ]; then
    fail "This server already belongs to a fleet as a node. Update it from the control room instead."
  fi

  for tool in git curl; do command -v "$tool" >/dev/null || packages "$tool"; done
  if ! command -v docker >/dev/null; then
    say "Installing Docker"
    curl -fsSL https://get.docker.com | sh >/dev/null
  fi
  systemctl enable --now docker >/dev/null 2>&1 || true
  docker version >/dev/null 2>&1 || fail "Docker is installed but does not answer. See: systemctl status docker"

  tmp=$(mktemp -d)
  trap 'rm -rf "$tmp"' EXIT
  if [ -n "${ADJ_BINARY:-}" ]; then
    cp "$ADJ_BINARY" "$tmp/adj"
  else
    say "Downloading adj for $arch"
    curl -fsSL "$releases/adj-linux-$arch" -o "$tmp/adj" || fail "The download failed. Is there a release at $releases ?"
    curl -fsSL "$releases/SHA256SUMS" -o "$tmp/sums"
    want=$(awk -v f="adj-linux-$arch" '$2 == f || $2 == "*" f { print $1 }' "$tmp/sums")
    got=$(sha256sum "$tmp/adj" | cut -d ' ' -f 1)
    [ -n "$want" ] && [ "$want" = "$got" ] || fail "The download is damaged: its checksum does not match."
  fi
  chmod 755 "$tmp/adj"
  "$tmp/adj" version >/dev/null || fail "The program does not run on this system."
  # Replaced by rename, so a running copy keeps its file.
  cp "$tmp/adj" "$bin.new" && mv "$bin.new" "$bin"

  address
  if [ "${1:-}" = recover ]; then
    shift
    "$bin" recover --data "$data" "$@"
  fi
  "$bin" install server --data "$data"

  if command -v ufw >/dev/null && ufw status 2>/dev/null | grep -q '^Status: active'; then
    for port in 80 443 7443 7700; do ufw allow "$port/tcp" >/dev/null; done
    say "Opened ports 80, 443, 7443 and 7700 in ufw."
  fi

  say ""
  link=$(ADJ_DATA="$data" "$bin" setup-link)
  case "$link" in
    http*)
      say "Open this to finish. It works once:"
      say ""
      say "  $link"
      say ""
      say "Your browser will warn you, because the certificate is this server's own. That stops once HTTPS is set up."
      say "If nothing loads, open ports 80, 443, 7443 and 7700 in your provider's firewall."
      ;;
    *) say "Adjutant is up to date." ;;
  esac
}

# Some clouds give a server only a private address and forward the public one. Links and generated names need the public one.
# ADJ_IP overrides the guess.
address() {
  ip=${ADJ_IP:-}
  if [ -z "$ip" ]; then
    # An update keeps the address: generated names contain it.
    if [ -e /etc/systemd/system/adjutant.service ]; then return; fi
    case "$(ip -4 route get 1.1.1.1 2>/dev/null | sed -n 's/.* src \([0-9.]*\).*/\1/p')" in
      10.* | 192.168.* | 172.1[6-9].* | 172.2[0-9].* | 172.3[01].* | 100.6[4-9].* | 100.[7-9][0-9].* | 100.1[01][0-9].* | 100.12[0-7].*)
        # A metadata service means this is a cloud and not somebody's living room.
        if curl -s -o /dev/null -m 2 http://169.254.169.254/; then ip=$(curl -fsS4 -m 5 https://checkip.amazonaws.com || true); fi ;;
    esac
  fi
  case "$ip" in *[!0-9.]*) fail "This does not look like an IPv4 address: $ip" ;; '') return ;; esac
  mkdir -p /etc/systemd/system/adjutant.service.d
  printf '[Service]\nEnvironment=ADJ_IP=%s\n' "$ip" >/etc/systemd/system/adjutant.service.d/address.conf
  say "Using $ip as the public address."
}

packages() {
  if command -v apt-get >/dev/null; then apt-get update -qq && apt-get install -y -qq "$@" >/dev/null
  elif command -v dnf >/dev/null; then dnf install -y -q "$@"
  elif command -v apk >/dev/null; then apk add -q "$@"
  else fail "Please install $* first."; fi
}

main "$@"
