#!/bin/bash
# Build static OpenSSL and libssh2 from the vendored archives in Vendor/archives.
# Offline and idempotent. Builds each architecture into Vendor/prefix-<arch>, then lipos the static
# libraries into one universal set in Vendor/prefix/{include,lib}, which Package.swift links.
# Pass --force to rebuild. ARCHES="arm64 x86_64" by default; set ARCHES=arm64 for a quick local build.
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/../.." && pwd)"
ARCHES="${ARCHES:-arm64 x86_64}"
MIN_MACOS="${MIN_MACOS:-14.0}"
PREFIX="$ROOT/Vendor/prefix"
BUILD="$ROOT/Vendor/build"
JOBS="$(sysctl -n hw.ncpu)"
LIBS="libcrypto.a libssl.a libssh2.a"

if [ "${1:-}" = "--force" ]; then
  rm -rf "$PREFIX" "$BUILD"
  for a in $ARCHES; do rm -rf "$ROOT/Vendor/prefix-$a"; done
fi

have_universal() {
  local want; want="$(echo $ARCHES | tr ' ' '\n' | sort | tr '\n' ' ')"
  for l in $LIBS; do
    [ -f "$PREFIX/lib/$l" ] || return 1
    local got; got="$(lipo -archs "$PREFIX/lib/$l" | tr ' ' '\n' | sort | tr '\n' ' ')"
    [ "$got" = "$want" ] || return 1
  done
}

if have_universal; then
  echo "deps already built in $PREFIX for: $ARCHES (use --force to rebuild)"; exit 0
fi

(cd "$ROOT/Vendor/archives" && grep -v '^#' SHA256SUMS | shasum -a 256 -c -)

build_arch() {
  local arch="$1" p="$ROOT/Vendor/prefix-$1" b="$BUILD/$1"
  if [ -f "$p/lib/libssh2.a" ] && [ -f "$p/lib/libssl.a" ] && [ -f "$p/lib/libcrypto.a" ]; then
    echo "[$arch] already built"; return
  fi
  echo "[$arch] building"
  rm -rf "$p" "$b"; mkdir -p "$p" "$b"
  tar -xzf "$ROOT/Vendor/archives/openssl-3.5.10-trimmed.tar.gz" -C "$b"
  ( cd "$b/openssl-3.5.10"
    export MACOSX_DEPLOYMENT_TARGET="$MIN_MACOS"
    ./Configure "darwin64-${arch}-cc" no-shared no-tests no-apps no-docs no-module \
      --prefix="$p" --openssldir="$p/ssl" "-mmacosx-version-min=$MIN_MACOS"
    make -j"$JOBS"
    make install_sw )
  mkdir -p "$b/libssh2-1.11.1"
  tar -xzf "$ROOT/Vendor/archives/libssh2-1.11.1.tar.gz" -C "$b/libssh2-1.11.1" --strip-components=1
  cmake -S "$b/libssh2-1.11.1" -B "$b/libssh2-build" \
    -DCMAKE_INSTALL_PREFIX="$p" -DCMAKE_OSX_ARCHITECTURES="$arch" \
    -DCMAKE_OSX_DEPLOYMENT_TARGET="$MIN_MACOS" -DCMAKE_BUILD_TYPE=Release \
    -DBUILD_SHARED_LIBS=OFF -DBUILD_EXAMPLES=OFF -DBUILD_TESTING=OFF \
    -DCRYPTO_BACKEND=OpenSSL -DOPENSSL_ROOT_DIR="$p" -DOPENSSL_USE_STATIC_LIBS=ON \
    -DENABLE_ZLIB_COMPRESSION=OFF
  cmake --build "$b/libssh2-build" -j"$JOBS"
  cmake --install "$b/libssh2-build"
}

for a in $ARCHES; do build_arch "$a"; done

# Assemble the universal prefix. Headers come from the first architecture (they are arch independent
# for the parts we use).
first="${ARCHES%% *}"
rm -rf "$PREFIX"; mkdir -p "$PREFIX/lib"
cp -R "$ROOT/Vendor/prefix-$first/include" "$PREFIX/include"
for l in $LIBS; do
  inputs=(); for a in $ARCHES; do inputs+=("$ROOT/Vendor/prefix-$a/lib/$l"); done
  lipo -create "${inputs[@]}" -output "$PREFIX/lib/$l"
done

mkdir -p "$ROOT/Sources/CSSH/include"
cp "$PREFIX/include/"{libssh2.h,libssh2_sftp.h,libssh2_publickey.h} "$ROOT/Sources/CSSH/include/"
echo "built: $(for l in $LIBS; do echo -n "$l($(lipo -archs "$PREFIX/lib/$l")) "; done)"
