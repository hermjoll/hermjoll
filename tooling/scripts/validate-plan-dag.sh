#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd -P)"
SKILL_DIR="$ROOT_DIR/.github/skills/make-no-mistakes"
BIN="$SKILL_DIR/target/release/make-no-mistakes"
PLAN_PATH="${1:-$ROOT_DIR/docs/plan_dag.md}"

if [[ ! -x "$BIN" ]] || [[ -n "$(find "$SKILL_DIR/src" "$SKILL_DIR/Cargo.toml" "$SKILL_DIR/Cargo.lock" -newer "$BIN" 2>/dev/null)" ]]; then
  echo "==> Building make-no-mistakes Rust validator binary"
  cargo build --release --manifest-path "$SKILL_DIR/Cargo.toml"
fi

PORT="$(python3 -c 'import socket; s = socket.socket(); s.bind(("127.0.0.1", 0)); print(s.getsockname()[1]); s.close()')"
LOG_FILE="$(mktemp)"
SERVER_PID=""

cleanup() {
  if [[ -n "$SERVER_PID" ]]; then
    kill "$SERVER_PID" 2>/dev/null || true
    wait "$SERVER_PID" 2>/dev/null || true
  fi
  rm -f "$LOG_FILE"
}
trap cleanup EXIT

"$BIN" \
  --plan "$PLAN_PATH" \
  --repo "$ROOT_DIR" \
  --host 127.0.0.1 \
  --port "$PORT" >"$LOG_FILE" 2>&1 &
SERVER_PID=$!

python3 - "$PORT" "$LOG_FILE" <<'PY'
import json
import sys
import time
import urllib.error
import urllib.request

port = sys.argv[1]
log_file = sys.argv[2]
url = f"http://127.0.0.1:{port}/api/state"

last_error = None
state = None
for _ in range(100):
    try:
        with urllib.request.urlopen(url, timeout=1.0) as resp:
            if resp.status == 200:
                state = json.loads(resp.read().decode("utf-8"))
                break
    except Exception as exc:
        last_error = exc
        time.sleep(0.05)

if state is None:
    print(f"Failed to query {url}: {last_error}", file=sys.stderr)
    try:
        with open(log_file, "r", encoding="utf-8", errors="replace") as f:
            print(f.read(), file=sys.stderr)
    except OSError:
        pass
    sys.exit(1)

summary = state["summary"]
problems = state["problems"]
print({
    "title": state["title"],
    "total": summary["total"],
    "subdagParents": summary["subdagParents"],
    "problems": problems,
})

if problems or summary["subdagParents"] != summary["total"]:
    sys.exit(1)
PY
