#!/bin/bash
# Build all MacSCP targets (debug by default, pass -c release for release).
set -euo pipefail
cd "$(dirname "$0")/.."
swift build --disable-sandbox "$@"
