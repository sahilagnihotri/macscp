#!/bin/bash
# Run the unit tests for the x86_64 slice under Rosetta (the toolchain's own test runner is arm64 only,
# so the universal xctest binary runs the x86_64 test bundles directly). Needs the test SFTP server.
# Skips with a clear message, never silently, when Rosetta is not installed.
set -euo pipefail
cd "$(dirname "$0")/.."

if ! arch -x86_64 /usr/bin/true 2>/dev/null; then
  echo "SKIPPED x86_64 tests: Rosetta is not installed (softwareupdate --install-rosetta)"; exit 0
fi

scripts/deps/build-deps.sh
swift build --build-tests --arch x86_64 --disable-sandbox
status=0
for bundle in .build/out/Products/Debug/*.xctest; do
  [ "$(lipo -archs "$bundle/Contents/MacOS/$(basename "$bundle" .xctest)" 2>/dev/null)" = "x86_64" ] \
    || { echo "FAIL $bundle is not an x86_64 bundle"; exit 1; }
  echo "== x86_64: $(basename "$bundle")"
  arch -x86_64 /Applications/Xcode.app/Contents/Developer/usr/bin/xctest -XCTest All "$bundle" || status=$?
done
exit $status
