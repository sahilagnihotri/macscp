#!/bin/bash
# Disposable OpenSSH server with PAM that asks for more than a password. Only ever a container, never the host.
# Usage: otp-server.sh ensure|start|stop|status   (ensure starts it only when it is not up)
# NAME=other PORT=2224 otp-server.sh start gives a second one, for example to try a change here while others test. The tests find it through
# MACSCP_TEST_OTP_CONTAINER and MACSCP_TEST_OTP_PORT.
# Listens on 127.0.0.1:$PORT (default 2223). Each user is asked something else, see otp/sshd.pam. The password of all is testpass, the key is the
# one of sftp-server.sh, which must have been started once.
set -euo pipefail
HERE="$(cd "$(dirname "$0")" && pwd)"
NAME="${NAME:-macscp-test-otp}"
# Raise the tag when something in otp/ changes, so that old images are rebuilt.
IMAGE="macscp-test-otp:3"
PORT="${PORT:-2223}"
KEYDIR="${KEYDIR:-$HERE/.keys}"

ensure_image() {
  docker image inspect "$IMAGE" >/dev/null 2>&1 && return
  [ -f "$KEYDIR/id_ed25519.pub" ] || { echo "no test keys yet: run sftp-server.sh start first" >&2; exit 1; }
  local ctx; ctx="$(mktemp -d)"
  cp "$HERE"/otp/* "$ctx/"
  cp "$KEYDIR/id_ed25519.pub" "$ctx/authorized_keys"
  docker build -q -t "$IMAGE" "$ctx"
  rm -rf "$ctx"
}

case "${1:-}" in
  ensure) [ -n "$(docker ps -q --filter "name=^$NAME\$" --filter "ancestor=$IMAGE")" ] || exec "$BASH" "$0" start ;;
  start)
    ensure_image
    docker rm -f "$NAME" >/dev/null 2>&1 || true
    docker run -d --name "$NAME" -p "127.0.0.1:$PORT:22" "$IMAGE" >/dev/null
    for _ in $(seq 1 30); do
      if ssh-keyscan -p "$PORT" 127.0.0.1 2>/dev/null | grep -q ssh-; then echo "one time code test server up on 127.0.0.1:$PORT"; exit 0; fi
      sleep 0.5
    done
    echo "server did not come up" >&2; docker logs "$NAME" >&2 || true; exit 1 ;;
  stop)   docker rm -f "$NAME" >/dev/null 2>&1 || true; echo stopped ;;
  status) docker ps --filter "name=$NAME" --format '{{.Names}} {{.Status}} {{.Ports}}' ;;
  *) echo "usage: $0 ensure|start|stop|status" >&2; exit 2 ;;
esac
