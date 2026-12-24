#!/bin/sh
# Builds SQLite as a static library so that `dotnet publish` links it into adj: one file, nothing beside it.
#   scripts/build-sqlite.sh [linux-x64|linux-arm64 ...]     default: this machine
# Cross-building arm64 on x64 needs gcc-aarch64-linux-gnu.
set -eu

version=3550000 year=2026
sha3=d1ae05ff834bde94ce8d795034d3727ea12fae09711b96703539ba580b824214

root=$(cd "$(dirname "$0")/.." && pwd)
case "$(uname -m)" in aarch64 | arm64) here=linux-arm64 ;; *) here=linux-x64 ;; esac
[ $# -gt 0 ] || set -- "$here"

tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
curl -fsSL "https://www.sqlite.org/$year/sqlite-amalgamation-$version.zip" -o "$tmp/sqlite.zip"
got=$(openssl dgst -sha3-256 "$tmp/sqlite.zip" | sed 's/.*= //')
[ "$got" = "$sha3" ] || { echo "sqlite-amalgamation-$version.zip has the wrong checksum: $got" >&2; exit 1; }
unzip -q -j "$tmp/sqlite.zip" -d "$tmp/src"

# The .NET provider also declares functions that only exist in encrypted builds or on Windows. Nothing calls them.
cat > "$tmp/src/stubs.c" <<'C'
int sqlite3_key(void *db, const void *k, int n) { return 1; }
int sqlite3_key_v2(void *db, const char *z, const void *k, int n) { return 1; }
int sqlite3_rekey(void *db, const void *k, int n) { return 1; }
int sqlite3_rekey_v2(void *db, const char *z, const void *k, int n) { return 1; }
int sqlite3_win32_set_directory(unsigned long t, void *v) { return 1; }
int sqlite3_win32_set_directory8(unsigned long t, const char *v) { return 1; }
int sqlite3_win32_set_directory16(unsigned long t, const void *v) { return 1; }
C

for rid in "$@"; do
  case "$rid" in
    "$here") cc=${CC:-cc} ar=${AR:-ar} ;;
    linux-arm64) cc=aarch64-linux-gnu-gcc ar=aarch64-linux-gnu-ar ;;
    linux-x64) cc=x86_64-linux-gnu-gcc ar=x86_64-linux-gnu-ar ;;
    *) echo "unknown target $rid" >&2; exit 2 ;;
  esac
  out="$root/native/$rid"
  mkdir -p "$out" "$tmp/$rid"
  for f in sqlite3 stubs; do
    "$cc" -O2 -fPIC -ffunction-sections -fdata-sections -w \
      -DSQLITE_THREADSAFE=1 -DSQLITE_DEFAULT_MEMSTATUS=0 -DSQLITE_DEFAULT_WAL_SYNCHRONOUS=1 -DSQLITE_DQS=0 \
      -DSQLITE_ENABLE_COLUMN_METADATA -DSQLITE_ENABLE_SNAPSHOT -DSQLITE_ENABLE_PREUPDATE_HOOK -DSQLITE_ENABLE_SESSION -DSQLITE_ENABLE_UNLOCK_NOTIFY -DSQLITE_USE_URI=1 -DHAVE_USLEEP=1 \
      -c "$tmp/src/$f.c" -o "$tmp/$rid/$f.o"
  done
  rm -f "$out/libe_sqlite3.a"
  "$ar" rcs "$out/libe_sqlite3.a" "$tmp/$rid/sqlite3.o" "$tmp/$rid/stubs.o"
  echo "native/$rid/libe_sqlite3.a ($(du -h "$out/libe_sqlite3.a" | cut -f1))"
done
