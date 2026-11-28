#!/bin/bash
# Stage 3: build the exe as an explicit artifact (EXE, WINEXE from the Makefile) so "exe missing" can never be a later failure.
rm -f "$EXE"; OUT=$(sh ./build.sh "$WINEXE" 2>&1); echo "$OUT" | grep -E "error" | head -10
if echo "$OUT" | grep -q "error CS" || [ ! -s "$EXE" ]; then echo "build produced no exe (see errors above)"; exit 1; fi
S=$(stat -c %s "$EXE"); [ "$S" -gt 100000 ] || { echo "exe too small: $S bytes"; exit 1; }
echo "build ok: $S bytes, $(echo "$OUT" | grep -c warning) warning(s)"
