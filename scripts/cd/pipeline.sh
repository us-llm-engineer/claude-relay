#!/bin/bash
# Claude Relay continuous delivery: a commit on main ships itself. Started by systemd (relay-cd.path), NOT by a git hook.
# This file only decides WHETHER to run and records the outcome; every stage command lives in the Makefile (`make ci`, `make ship`) per /ci-cd.
set -u
ROOT=$(cd "$(dirname "$0")/../.." && pwd); cd "$ROOT"
STATE=${RELAY_CD_STATE:-$HOME/.claude/state}; mkdir -p "$STATE"; export PATH="/usr/local/bin:/usr/bin:/bin:/mnt/c/WINDOWS/system32:/mnt/c/WINDOWS:/mnt/c/WINDOWS/System32/WindowsPowerShell/v1.0:$PATH"
exec 9>"$STATE/relay-cd.lock"; flock -w 900 9 || exit 0      # commits queue; one run at a time
FULL=$(git rev-parse HEAD); SHA=$(git rev-parse --short HEAD); EV=$STATE/relay-cd.jsonl
ev(){ python3 - "$SHA" "$1" "$2" "$3" >>"$EV" <<'P'
import json,sys,time; print(json.dumps({"ts":time.strftime("%Y-%m-%dT%H:%M:%SZ",time.gmtime()),"sha":sys.argv[1],"stage":sys.argv[2],"status":sys.argv[3],"detail":sys.argv[4][:600]}))
P
}
[ "${1:-}" = "--force" ] || { [ "$(cat "$STATE/relay-cd.last" 2>/dev/null)" = "$FULL" ] && exit 0; }    # the same commit runs once
SHIPPED=$(cat "$STATE/relay-cd.shipped" 2>/dev/null); git cat-file -e "${SHIPPED:-x}^{commit}" 2>/dev/null || SHIPPED=""   # compare with what is live, not with HEAD~1
if [ -n "$SHIPPED" ]; then CH=$(git diff --name-only "$SHIPPED" HEAD | tr '\n' ' '); else CH="(nothing shipped yet)"; fi
if [ "${1:-}" != "--force" ] && [ -n "$SHIPPED" ] && ! echo "$CH" | grep -qE '(^| )(app/|relay/[a-z_]+\.py|build\.sh|Makefile|scripts/cd/)'; then
  ev detect skip "no shipped file changed since ${SHIPPED:0:7}: $CH"; echo "$FULL" >"$STATE/relay-cd.last"; exit 0; fi
ev detect ok "$CH"
if make ci && make ship; then echo "$FULL" >"$STATE/relay-cd.last"; echo "$FULL" >"$STATE/relay-cd.shipped"; rm -f "$STATE/relay-cd.failed"; ev pipeline ok "live"; exit 0; fi
echo "$FULL" >"$STATE/relay-cd.last"; echo "$FULL" >"$STATE/relay-cd.failed"; ev pipeline fail "a stage failed; the live Relay is unchanged or rolled back (see stage lines above)"; exit 1
