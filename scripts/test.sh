#!/bin/bash
# Run the test suite in debug, then release (C ABI boundary rule). Fails on first failure.
set -euo pipefail
cd "$(dirname "$0")/.."
swift test --disable-sandbox
swift test --disable-sandbox -c release
