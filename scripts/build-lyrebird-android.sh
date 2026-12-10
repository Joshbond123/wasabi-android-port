#!/usr/bin/env bash
# Build lyrebird (the obfs4 pluggable transport, Tor Project's obfs4proxy successor) for Android.
#
# Why: plain Tor traffic is identifiable as Tor by anyone on the path who looks. An obfs4 bridge
# makes the connection look like nothing in particular — no Tor handshake on the wire. This script
# produces the client-side transport binary the app launches; tor drives it as a managed proxy.
#
# Usage:  bash scripts/build-lyrebird-android.sh <arm64-v8a|x86_64> <outdir>
# Env:    LYREBIRD_REF   git ref to build (default: main)
#
# Output: <outdir>/libLyrebird.so
#
# The name is not cosmetic: Android 10+ only allows execve() on files inside
# ApplicationInfo.nativeLibraryDir, which is populated solely from jniLibs/<abi>/lib*.so.
set -euo pipefail

ABI="${1:?usage: build-lyrebird-android.sh <arm64-v8a|x86_64> <outdir>}"
OUT="${2:?usage: build-lyrebird-android.sh <arm64-v8a|x86_64> <outdir>}"
LYREBIRD_REF="${LYREBIRD_REF:-main}"

case "$ABI" in
  arm64-v8a) GOARCH_="arm64"; GOARM_="" ;;
  armeabi-v7a) GOARCH_="arm"; GOARM_="7" ;;
  x86_64) GOARCH_="amd64"; GOARM_="" ;;
  x86) GOARCH_="386"; GOARM_="" ;;
  *) echo "unsupported ABI: $ABI" >&2; exit 2 ;;
esac

mkdir -p "$OUT"
OUT="$(cd "$OUT" && pwd)"

WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT

echo "== lyrebird @ $LYREBIRD_REF for $ABI (static GOOS=linux GOARCH=$GOARCH_) =="

git clone -q --depth 1 --branch "$LYREBIRD_REF" \
  https://gitlab.torproject.org/tpo/anti-censorship/pluggable-transports/lyrebird.git \
  "$WORK/lyrebird"

cd "$WORK/lyrebird"
echo "commit: $(git rev-parse HEAD)"

# Pure-Go transport: no cgo, no NDK needed. GOOS=linux rather than GOOS=android on purpose —
# Go's android target requires cgo (and therefore the NDK toolchain), while a CGO_ENABLED=0
# linux/arm64 binary is fully self-contained: static, no interpreter, no libc dependency, and it
# runs on the Android kernel exactly like Orbot's own obfs4proxy builds. It is still ELF/PIE-free
# static, which is why `readelf -d` below shows no NEEDED entries at all.
export CGO_ENABLED=0
export GOOS=linux
export GOARCH="$GOARCH_"
[ -n "$GOARM_" ] && export GOARM="$GOARM_"

go build -trimpath -buildvcs=false \
  -ldflags "-s -w -X main.version=$LYREBIRD_REF" \
  -o "$OUT/libLyrebird.so" ./cmd/lyrebird

chmod 755 "$OUT/libLyrebird.so"

echo "== result =="
ls -l "$OUT/libLyrebird.so"
file "$OUT/libLyrebird.so"
readelf -d "$OUT/libLyrebird.so" | grep NEEDED || echo "(no dynamic dependencies: static Go binary)"
