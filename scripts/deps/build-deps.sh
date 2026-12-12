#!/bin/bash
# Build static OpenSSL and libssh2 from the vendored archives in Vendor/archives.
# Offline and idempotent. Output: Vendor/prefix/{include,lib}. Pass --force to rebuild.
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/../.." && pwd)"
ARCH="${ARCH:-arm64}"
MIN_MACOS="${MIN_MACOS:-14.0}"
PREFIX="$ROOT/Vendor/prefix"
BUILD="$ROOT/Vendor/build"
JOBS="$(sysctl -n hw.ncpu)"

[ "${1:-}" = "--force" ] && rm -rf "$PREFIX" "$BUILD"

if [ -f "$PREFIX/lib/libssh2.a" ] && [ -f "$PREFIX/lib/libssl.a" ] && [ -f "$PREFIX/lib/libcrypto.a" ]; then
  echo "deps already built in $PREFIX (use --force to rebuild)"; exit 0
fi

(cd "$ROOT/Vendor/archives" && grep -v '^#' SHA256SUMS | shasum -a 256 -c -)
mkdir -p "$PREFIX" "$BUILD"

if [ ! -f "$PREFIX/lib/libcrypto.a" ]; then
  rm -rf "$BUILD/openssl-3.5.10"
  tar -xzf "$ROOT/Vendor/archives/openssl-3.5.10-trimmed.tar.gz" -C "$BUILD"
  ( cd "$BUILD/openssl-3.5.10"
    export MACOSX_DEPLOYMENT_TARGET="$MIN_MACOS"
    ./Configure "darwin64-${ARCH}-cc" no-shared no-tests no-apps no-docs no-module \
      --prefix="$PREFIX" --openssldir="$PREFIX/ssl" "-mmacosx-version-min=$MIN_MACOS"
    make -j"$JOBS"
    make install_sw )
fi

rm -rf "$BUILD/libssh2-1.11.1"
mkdir -p "$BUILD/libssh2-1.11.1"
tar -xzf "$ROOT/Vendor/archives/libssh2-1.11.1.tar.gz" -C "$BUILD/libssh2-1.11.1" --strip-components=1
cmake -S "$BUILD/libssh2-1.11.1" -B "$BUILD/libssh2-build" \
  -DCMAKE_INSTALL_PREFIX="$PREFIX" -DCMAKE_OSX_ARCHITECTURES="$ARCH" \
  -DCMAKE_OSX_DEPLOYMENT_TARGET="$MIN_MACOS" -DCMAKE_BUILD_TYPE=Release \
  -DBUILD_SHARED_LIBS=OFF -DBUILD_EXAMPLES=OFF -DBUILD_TESTING=OFF \
  -DCRYPTO_BACKEND=OpenSSL -DOPENSSL_ROOT_DIR="$PREFIX" -DOPENSSL_USE_STATIC_LIBS=ON \
  -DENABLE_ZLIB_COMPRESSION=OFF
cmake --build "$BUILD/libssh2-build" -j"$JOBS"
cmake --install "$BUILD/libssh2-build"
mkdir -p "$ROOT/Sources/CSSH/include"
cp "$PREFIX/include/"{libssh2.h,libssh2_sftp.h,libssh2_publickey.h} "$ROOT/Sources/CSSH/include/"
echo "built: $(ls "$PREFIX/lib"/*.a | tr '\n' ' ')"
