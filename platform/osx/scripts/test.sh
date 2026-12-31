#!/bin/bash
# Run the test suite in debug, then release (C ABI boundary rule). Fails on first failure.
set -euo pipefail
cd "$(dirname "$0")/.."
scripts/deps/build-deps.sh
SERVER=../../shared/test-server/sftp-server.sh
"$SERVER" status | grep -q macscp-test-sftp || "$SERVER" start
swift test --disable-sandbox
swift test --disable-sandbox -c release
scripts/test-x86.sh
