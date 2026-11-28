#!/bin/bash
# stage.sh NAME CMD...: run one stage, time it, append one JSON line to ~/.claude/state/relay-cd.jsonl on success AND failure (exit 125 = environment fault, not code).
NAME=$1; shift; STATE=${RELAY_CD_STATE:-$HOME/.claude/state}; mkdir -p "$STATE"; SHA=$(git rev-parse --short HEAD 2>/dev/null)
T0=$(date +%s%3N); OUT=$(mktemp); "$@" >"$OUT" 2>&1; RC=$?; MS=$(( $(date +%s%3N) - T0 ))
cat "$OUT"
python3 - "$SHA" "$NAME" "$RC" "$MS" "$OUT" >>"$STATE/relay-cd.jsonl" <<'P'
import json,sys,time
sha,name,rc,ms,out=sys.argv[1:6]; t=open(out,errors="replace").read().strip().splitlines()
print(json.dumps({"ts":time.strftime("%Y-%m-%dT%H:%M:%SZ",time.gmtime()),"sha":sha,"stage":name,"status":"ok" if rc=="0" else ("infra" if rc=="125" else "fail"),"rc":int(rc),"ms":int(ms),"detail":" | ".join(t[-3:])[:600]}))
P
rm -f "$OUT"; exit $RC
