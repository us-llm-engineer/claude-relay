#!/bin/bash
# Stage 0: probe by doing the tiny real job, never only presence. Class A repairs are logged; a Class C fault exits 125 with the exact fix.
fault(){ echo "DOCTOR: $1 -> $2"; exit 125; }
git rev-parse --git-dir >/dev/null 2>&1 || fault "not a git checkout" "run from the claude-relay repo"
[ "$(cmd.exe /c echo ok 2>/dev/null | tr -d '\r\n')" = "ok" ] || fault "cmd.exe cannot run from this shell (PATH or WSL interop)" "put /mnt/c/WINDOWS/system32 on PATH; systemd user units start without it (relay-cd.service sets it)"
[ "$(powershell.exe -NoProfile -Command 'Write-Output ok' 2>/dev/null | tr -d '\r\n')" = "ok" ] || fault "powershell.exe cannot run" "WSL interop is off or PATH lacks WindowsPowerShell"
CSC=/mnt/c/Windows/Microsoft.NET/Framework64/v4.0.30319/csc.exe; [ -x "$CSC" ] || fault "csc.exe missing at $CSC" "the in-box .NET Framework compiler is needed (build.sh)"
timeout 20 taskkill.exe /? >/dev/null 2>&1 || fault "taskkill.exe cannot run" "PATH lacks system32"
python3 -c "import pytest" 2>/dev/null || fault "python3 pytest missing" "pip install pytest"
DESK=${RELAY_DESKTOP_DIR:-"/mnt/c/Users/USER/Desktop/Claude Relay"}
T="$DESK/.cd-probe.$$"; { : >"$T" && rm -f "$T"; } 2>/dev/null || fault "Desktop folder is not writable: $DESK" "OneDrive may be paused or the folder moved"
B=/mnt/c/ClaudeRelay/build; mkdir -p "$B" 2>/dev/null; T="$B/.cd-probe.$$"; { : >"$T" && rm -f "$T"; } 2>/dev/null || fault "build folder not writable: $B" "check C:\\ClaudeRelay permissions"
FREE=$(df -Pm /mnt/c | awk 'NR==2{print $4}'); [ "${FREE:-0}" -ge 500 ] || fault "less than 500 MB free on C: ($FREE MB)" "free disk space"
echo "doctor ok: interop, csc, taskkill, pytest, Desktop and build folders writable, ${FREE} MB free"
