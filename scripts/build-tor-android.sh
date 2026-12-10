#!/usr/bin/env bash
# Build tor for Android (arm64-v8a and x86_64) from official upstream sources, statically
# linking OpenSSL and libevent so the result is a single self-contained file that Android
# will execute from nativeLibraryDir.
#
# Why this exists: Wasabi upstream ships tor as a desktop OS child process
# (TorProcessManager -> Process.Start + LD_LIBRARY_PATH). Android 10+ forbids exec from the
# app data directory and only extracts jniLibs/*/lib*.so to nativeLibraryDir, so the binary
# must be named libtor.so, be statically linked, and be shipped inside the APK.
#
# Usage: build-tor-android.sh <abi> <output-dir>
#   abi: arm64-v8a | armeabi-v7a | x86_64
set -euo pipefail

ABI="${1:?abi required: arm64-v8a | armeabi-v7a | x86_64}"
OUT="${2:?output dir required}"
API="${ANDROID_API:-24}"

TOR_VERSION="${TOR_VERSION:-0.4.9.18}"
OPENSSL_VERSION="${OPENSSL_VERSION:-3.0.16}"
LIBEVENT_VERSION="${LIBEVENT_VERSION:-2.1.12-stable}"

case "$ABI" in
  arm64-v8a)   CC_PREFIX=aarch64-linux-android;      HOST=aarch64-linux-android; OPENSSL_TARGET=android-arm64;  NDK_ARCH=aarch64 ;;
  # 32-bit ARM: the ABI most entry-level phones actually run. The NDK names its compiler
  # "armv7a-linux-androideabi<API>-clang" while autoconf wants the "arm-linux-androideabi"
  # triplet, so the two strings are kept apart instead of being forced to match.
  armeabi-v7a) CC_PREFIX=armv7a-linux-androideabi;   HOST=arm-linux-androideabi; OPENSSL_TARGET=android-arm;    NDK_ARCH=arm     ;;
  x86_64)      CC_PREFIX=x86_64-linux-android;      HOST=x86_64-linux-android;  OPENSSL_TARGET=android-x86_64; NDK_ARCH=x86_64  ;;
  *) echo "unsupported abi: $ABI"; exit 2 ;;
esac

: "${ANDROID_NDK_ROOT:?ANDROID_NDK_ROOT must be set}"
TOOLCHAIN="$ANDROID_NDK_ROOT/toolchains/llvm/prebuilt/linux-x86_64"
export PATH="$TOOLCHAIN/bin:$PATH"
export CC="$TOOLCHAIN/bin/${CC_PREFIX}${API}-clang"
export CXX="$TOOLCHAIN/bin/${CC_PREFIX}${API}-clang++"
export AR="$TOOLCHAIN/bin/llvm-ar"
export RANLIB="$TOOLCHAIN/bin/llvm-ranlib"
export STRIP="$TOOLCHAIN/bin/llvm-strip"
export CFLAGS="-O2 -fPIC -D__ANDROID_API__=$API"
export CXXFLAGS="$CFLAGS"

# Resolve OUT before any cd: the build chdir()s into temp directories.
mkdir -p "$OUT"
OUT="$(cd "$OUT" && pwd)"

WORK="$(mktemp -d)"
PREFIX="$WORK/prefix"
mkdir -p "$PREFIX" "$OUT"
echo "== tor $TOR_VERSION | openssl $OPENSSL_VERSION | libevent $LIBEVENT_VERSION =="
echo "== abi $ABI cc-prefix $CC_PREFIX host $HOST api $API =="
echo "== cc: $CC =="
"$CC" --version | head -1

# ---------------------------------------------------------------- OpenSSL (static)
echo "== [1/3] OpenSSL =="
cd "$WORK"
curl -sSL "https://www.openssl.org/source/openssl-${OPENSSL_VERSION}.tar.gz" -o openssl.tar.gz
tar xf openssl.tar.gz
cd "openssl-${OPENSSL_VERSION}"
export ANDROID_NDK_ROOT
./Configure "$OPENSSL_TARGET" \
  -D__ANDROID_API__="$API" \
  no-shared no-tests no-legacy no-engine no-ui-console \
  --prefix="$PREFIX" --openssldir="$PREFIX/ssl"
make -j"$(nproc)" build_libs
make install_dev

# ---------------------------------------------------------------- libevent (static)
echo "== [2/3] libevent =="
cd "$WORK"
curl -sSL "https://github.com/libevent/libevent/releases/download/release-${LIBEVENT_VERSION}/libevent-${LIBEVENT_VERSION}.tar.gz" -o libevent.tar.gz
tar xf libevent.tar.gz
cd "libevent-${LIBEVENT_VERSION}"
./configure \
  --host="$HOST" --prefix="$PREFIX" \
  --disable-shared --enable-static --with-pic \
  --disable-openssl --disable-mbedtls \
  --disable-samples --disable-libevent-regress --disable-clock-gettime
make -j"$(nproc)"
make install

# ---------------------------------------------------------------- tor
echo "== [3/3] tor =="
cd "$WORK"
curl -sSL "https://dist.torproject.org/tor-${TOR_VERSION}.tar.gz" -o tor.tar.gz
tar xf tor.tar.gz
cd "tor-${TOR_VERSION}"
./configure \
  --host="$HOST" \
  --prefix="$PREFIX" \
  --with-openssl-dir="$PREFIX" \
  --with-libevent-dir="$PREFIX" \
  --disable-asciidoc --disable-manpage --disable-html-manual \
  --disable-system-torrc \
  --disable-zstd --disable-lzma --disable-seccomp \
  --disable-module-dirauth \
  --disable-unittests \
  --disable-tool-name-check
make -j"$(nproc)"

BIN="src/app/tor"
test -x "$BIN" || { echo "FAILED: tor binary not produced at $BIN"; find . -name tor -type f | head; exit 1; }

"$STRIP" --strip-unneeded "$BIN"
cp "$BIN" "$OUT/libtor.so"
echo "== produced $OUT/libtor.so =="
ls -l "$OUT/libtor.so"
file "$OUT/libtor.so" || true
# The result must be a PIE executable for Android, not a host binary.
if command -v readelf >/dev/null; then
  echo "-- interpreter / deps --"
  readelf -l "$OUT/libtor.so" | grep -A1 INTERP || true
  readelf -d "$OUT/libtor.so" | grep NEEDED || true
fi
echo "== done =="
