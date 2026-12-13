#!/bin/bash
# Run the test suite in debug, then release (C ABI boundary rule). Fails on first failure.
set -euo pipefail
cd "$(dirname "$0")/.."
scripts/deps/build-deps.sh
scripts/test/sftp-server.sh status | grep -q macscp-test-sftp || scripts/test/sftp-server.sh start
swift test --disable-sandbox
swift test --disable-sandbox -c release
scripts/test-x86.sh
