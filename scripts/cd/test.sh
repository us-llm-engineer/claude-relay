#!/bin/bash
# Stage 4: the slim test set, with a count floor: a green run in which few tests ran is a broken command (exit 125), not success.
OUT=$(timeout 300 python3 -m pytest -q -p no:cacheprovider $TESTS 2>&1); RC=$?; echo "$OUT" | tail -15
[ $RC -eq 0 ] || exit 1
N=$(echo "$OUT" | grep -oE '[0-9]+ passed' | grep -oE '[0-9]+' | tail -1); [ "${N:-0}" -ge "$FLOOR" ] || { echo "only ${N:-0} tests ran, floor is $FLOOR: the suite did not run"; exit 125; }
echo "test ok: $N passed (floor $FLOOR)"
