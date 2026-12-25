#!/usr/bin/env bash
# Starts the ModDeck server inside a GitHub Codespace (run automatically on start).
set -euo pipefail
cd "$(dirname "$0")/.."

export MODDECK_HOST="${MODDECK_HOST:-0.0.0.0}"
export MODDECK_PORT="${MODDECK_PORT:-8080}"
export MODDECK_DATA_DIR="${MODDECK_DATA_DIR:-$PWD/data}"
# Codespaces forwards ports over HTTPS, so keep the session cookie HTTPS-only.
export MODDECK_SECURE_COOKIES="${MODDECK_SECURE_COOKIES:-1}"

PID_FILE="/tmp/moddeck-server.pid"
LOG_FILE="/tmp/moddeck-server.log"

if [ -f "$PID_FILE" ] && kill -0 "$(cat "$PID_FILE")" 2>/dev/null; then
  echo "ModDeck server is already running (PID $(cat "$PID_FILE"))."
  exit 0
fi

nohup python3 server.py --host "$MODDECK_HOST" --port "$MODDECK_PORT" --data-dir "$MODDECK_DATA_DIR" >"$LOG_FILE" 2>&1 &
echo $! >"$PID_FILE"

for _ in 1 2 3 4 5 6 7 8 9 10 11 12 13 14 15 16 17 18 19 20; do
  if curl -fsS "http://127.0.0.1:${MODDECK_PORT}/api/health" >/dev/null 2>&1; then
    echo "ModDeck server started on port ${MODDECK_PORT} (PID $(cat "$PID_FILE"))."
    if [ -n "${CODESPACE_NAME:-}" ] && [ -n "${GITHUB_CODESPACES_PORT_FORWARDING_DOMAIN:-}" ]; then
      echo "Live inside GitHub: https://${CODESPACE_NAME}-${MODDECK_PORT}.${GITHUB_CODESPACES_PORT_FORWARDING_DOMAIN}"
    fi
    echo "Logs: ${LOG_FILE}"
    exit 0
  fi
  sleep 0.25
done

echo "ModDeck server did not become healthy. Recent log output:"
tail -n 30 "$LOG_FILE" || true
exit 1
