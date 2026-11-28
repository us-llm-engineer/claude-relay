#!/bin/bash
# Deploy stage: runs NO tests (the gate already proved the sha). Back up the Desktop exe, stop Relay, swap, start ONE instance, verify; roll back on failure.
DESK=${RELAY_DESKTOP_DIR:-"/mnt/c/Users/USER/Desktop/Claude Relay"}; WINDESK='C:\Users\USER\Desktop\Claude Relay\ClaudeRelay.exe'
live(){ tasklist.exe 2>/dev/null | grep -ci ClaudeRelay; }
start_relay(){ (cd /mnt/c && setsid timeout 20 powershell.exe -NoProfile -Command "Start-Process -FilePath '$WINDESK'" </dev/null >/dev/null 2>&1 &); sleep 5; }
BAK="$DESK/ClaudeRelay-prev-$(date +%H%M).exe.bak"; [ -f "$DESK/ClaudeRelay.exe" ] && cp "$DESK/ClaudeRelay.exe" "$BAK"
timeout 30 taskkill.exe /IM ClaudeRelay.exe /F >/dev/null 2>&1; sleep 2
if ! cp "$EXE" "$DESK/ClaudeRelay.exe"; then [ -f "$BAK" ] && cp "$BAK" "$DESK/ClaudeRelay.exe"; start_relay; echo "could not replace the Desktop exe (locked); old build restarted"; exit 1; fi
cp "$EXE" /mnt/c/ClaudeRelay/ClaudeRelay.exe 2>/dev/null
start_relay; N=$(live)
if [ "$N" != "1" ]; then
  timeout 30 taskkill.exe /IM ClaudeRelay.exe /F >/dev/null 2>&1; sleep 2; [ -f "$BAK" ] && cp "$BAK" "$DESK/ClaudeRelay.exe"; start_relay
  echo "expected 1 Relay instance, saw $N; rolled back to $(basename "$BAK") ($(live) running now)"; exit 1
fi
# one name per line (-d '\n'): the Desktop folder's path has spaces, and a plain xargs split it into words, so old backups were never removed (found 2026-11-25)
ls -t /mnt/c/ClaudeRelay/build/*.exe 2>/dev/null | tail -n +4 | xargs -r -d '\n' rm -f; ls -t "$DESK"/ClaudeRelay-prev-*.exe.bak 2>/dev/null | tail -n +6 | xargs -r -d '\n' rm -f
echo "ship ok: 1 Relay instance running the new exe; previous kept as $(basename "$BAK")"
