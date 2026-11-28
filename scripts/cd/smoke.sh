#!/bin/bash
# Stage 5: the new exe's own live check, run from the build folder before anything is swapped. --selftest writes selftest.txt beside the exe (it prints nothing).
D=$(dirname "$EXE"); rm -f "$D/selftest.txt"
timeout 60 "$EXE" --selftest >/dev/null 2>&1
for i in 1 2 3 4 5 6 7 8 9 10; do [ -s "$D/selftest.txt" ] && break; sleep 1; done
SO=$(tr '\n' ' ' <"$D/selftest.txt" 2>/dev/null)
echo "$SO" | grep -q "installed" || { echo "selftest wrote no 'installed' line to $D/selftest.txt: ${SO:-empty}"; exit 1; }
echo "smoke ok: $SO"
