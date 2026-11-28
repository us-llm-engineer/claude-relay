#!/bin/bash
# Stage 2: static checks, no install needed. py_compile every shipped python file; refuse an obvious secret in tracked files.
set -e
for f in relay/*.py; do case $f in */test_*|*/conftest.py) continue;; esac; python3 -B -c 'import sys; compile(open(sys.argv[1], encoding="utf-8").read(), sys.argv[1], "exec")' "$f" || { echo "compile failed: $f"; exit 1; }; done   # in memory: relay/ is root-owned (protected), so nothing may write a .pyc there
if git grep -n -I -E "sk-ant-[A-Za-z0-9_-]{20,}|-----BEGIN [A-Z ]*PRIVATE KEY-----" -- . ':!scripts/cd/static.sh' >/dev/null; then echo "a secret-looking string is tracked"; git grep -n -I -E "sk-ant-[A-Za-z0-9_-]{20,}|-----BEGIN [A-Z ]*PRIVATE KEY-----" -- . ':!scripts/cd/static.sh' | cut -c1-80; exit 1; fi
echo "static ok: relay/*.py compile, no secret-looking string"
