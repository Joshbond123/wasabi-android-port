#!/usr/bin/env bash
# Build the three per-ABI debug APKs that a release ships.
#
# Why per-ABI: a universal APK carrying armeabi-v7a + arm64-v8a + x86_64 is ~176 MB, because the
# managed assembly store is ~41 MB per ABI. Per ABI the file is ~57 MB, under the 90 MB budget.
#
# Why all three: .NET 9+ defaults RuntimeIdentifiers to android-arm64;android-x64, so a plain
# `dotnet build` silently produces an APK that 32-bit phones refuse to install (that was v0.5.0).
#
# Usage: scripts/build-apks.sh [-c Debug|Release] [extra msbuild args...]
set -euo pipefail

CONFIG=Debug
if [ "${1:-}" = "-c" ]; then CONFIG="${2:?config required}"; shift 2; fi

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
PROJECT="$ROOT/src/Wasabi.Android/Wasabi.Android.csproj"

for rid in android-arm android-arm64 android-x64; do
  echo "== $rid =="
  dotnet build "$PROJECT" \
    -c "$CONFIG" \
    -p:RuntimeIdentifier="$rid" \
    -p:EmbedAssembliesIntoApk=true \
    -p:AndroidFastDeploymentType=None \
    "$@"
done

echo "== produced =="
find "$ROOT/src/Wasabi.Android/bin" -name '*-Signed.apk' -printf '%s %p\n' | sort -n
