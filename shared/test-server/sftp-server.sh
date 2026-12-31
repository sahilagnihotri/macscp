#!/bin/bash
# Disposable OpenSSH/SFTP server for integration tests. Only ever a container, never the host.
# Usage: sftp-server.sh start|stop|status|reset
# Listens on 127.0.0.1:$PORT (default 2222). User: tester / password: testpass, or key in $KEYDIR.
# User limited, same password: a server that refuses to set times and permissions.
# Self-healing: generates the test keys and builds the image when either is missing. Used by both platforms
# (on Windows run it from Git Bash).
set -euo pipefail
HERE="$(cd "$(dirname "$0")" && pwd)"
NAME="macscp-test-sftp"
# Raise the tag when the Dockerfile changes, so that old images are rebuilt.
IMAGE="macscp-test-sftp:3"
PORT="${PORT:-2222}"
KEYDIR="${KEYDIR:-$HERE/.keys}"

ensure_key() {
  mkdir -p "$KEYDIR"
  if [ ! -f "$KEYDIR/id_ed25519" ]; then
    ssh-keygen -q -t ed25519 -N "" -C macscp-test -f "$KEYDIR/id_ed25519"
  fi
  # Second key with a passphrase, for passphrase-prompt tests.
  if [ ! -f "$KEYDIR/id_ed25519_pass" ]; then
    ssh-keygen -q -t ed25519 -N "testphrase" -C macscp-test-pass -f "$KEYDIR/id_ed25519_pass"
  fi
}

ensure_image() {
  # The image holds the public keys, so an image without its local private keys is useless: rebuild it.
  if [ ! -f "$KEYDIR/id_ed25519" ] || [ ! -f "$KEYDIR/id_ed25519_pass" ] || ! docker image inspect "$IMAGE" >/dev/null 2>&1; then
    ensure_key
    local ctx; ctx="$(mktemp -d)"
    cp "$HERE/Dockerfile" "$ctx/"
    cat "$KEYDIR/id_ed25519.pub" "$KEYDIR/id_ed25519_pass.pub" > "$ctx/authorized_keys"
    docker build -q -t "$IMAGE" "$ctx"
    rm -rf "$ctx"
  fi
}

case "${1:-}" in
  start)
    ensure_image
    docker rm -f "$NAME" >/dev/null 2>&1 || true
    docker run -d --name "$NAME" -p "127.0.0.1:$PORT:22" "$IMAGE" >/dev/null
    for _ in $(seq 1 30); do
      if ssh-keyscan -p "$PORT" 127.0.0.1 2>/dev/null | grep -q ssh-; then
        echo "sftp test server up on 127.0.0.1:$PORT (user tester, password testpass, key $KEYDIR/id_ed25519)"; exit 0
      fi
      sleep 0.5
    done
    echo "server did not come up" >&2; docker logs "$NAME" >&2 || true; exit 1 ;;
  stop)   docker rm -f "$NAME" >/dev/null 2>&1 || true; echo stopped ;;
  reset)  docker rm -f "$NAME" >/dev/null 2>&1 || true; docker rmi "$IMAGE" >/dev/null 2>&1 || true; rm -rf "$KEYDIR"; echo reset ;;
  status) docker ps --filter "name=$NAME" --format '{{.Names}} {{.Status}} {{.Ports}}' ;;
  *) echo "usage: $0 start|stop|status|reset" >&2; exit 2 ;;
esac
