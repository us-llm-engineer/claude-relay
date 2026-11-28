#!/usr/bin/env python3
"""Presses ctrl+b in a live local Claude Code TUI whose foreground Bash tool call has run too long (Claude then moves it to the background).

A press needs ALL of these (so it never hits a prompt, a permission dialog or an already-backgrounded task):
  1. a live CLI session (registry + start time match) with a pts terminal;
  2. the session's transcript ends in a Bash tool_use with no tool_result yet, and run_in_background is not set;
  3. that command's shell is a direct child of the claude process and has run for at least --after seconds.
Each tool_use id is pressed once. Cloud (sdk) sessions and background-kind sessions are skipped.

  ctrlb.py --once [--dry-run] [--after 12]     one pass, prints one JSON line per decision
  ctrlb.py [--interval 3]                       loop forever (events appended to ~/.local/share/claude-relay/ctrlb.jsonl)
"""
import argparse, fcntl, json, os, sys, time
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import relay

LOG = os.path.expanduser("~/.local/share/claude-relay/ctrlb.jsonl")


def pending_bash(events):
    """The last Bash tool_use id that has no tool_result yet and is a foreground call, else None."""
    pending = {}
    for e in events:
        msg = e.get("message") or {}
        content = msg.get("content")
        if not isinstance(content, list):
            continue
        for b in content:
            if not isinstance(b, dict):
                continue
            if b.get("type") == "tool_use":
                pending[b["id"]] = b
            elif b.get("type") == "tool_result":
                pending.pop(b.get("tool_use_id"), None)
    last = [b for b in pending.values() if b.get("name") == "Bash" and not (b.get("input") or {}).get("run_in_background")]
    return last[-1]["id"] if last else None


def proc_age(pid, proc="/proc"):
    st = relay.proc_start(pid, proc)
    if st is None:
        return None
    up = float(open("%s/uptime" % proc).read().split()[0])
    return up - int(st) / os.sysconf("SC_CLK_TCK")


def shell_children(pid, proc="/proc"):
    """Ages (seconds) of the direct `bash -c` children of pid: the Bash tool's shells (MCP servers are node/python)."""
    out = []
    try:
        names = os.listdir(proc)
    except OSError:
        return out
    for n in names:
        if not n.isdigit():
            continue
        try:
            raw = open("%s/%s/stat" % (proc, n)).read()
            ppid = int(raw[raw.rindex(")") + 2:].split()[1])
            if ppid != pid:
                continue
            cmd = open("%s/%s/cmdline" % (proc, n), "rb").read().split(b"\0")
        except (OSError, ValueError):
            continue
        if cmd and os.path.basename(cmd[0].decode("utf-8", "replace")) == "bash" and b"-c" in cmd[:3]:
            a = proc_age(int(n), proc)
            if a is not None:
                out.append((int(n), a))
    return out


def scan(after=12.0, dry=False, done=None, config=relay.CONFIG, proc="/proc", pusher=relay.push):
    done = set() if done is None else done
    results = []
    for s in relay.live_sessions(config, proc):
        if s.get("entrypoint") != "cli" or s.get("kind") == "bg" or not s.get("tty"):
            continue
        path = relay.transcript_path(s.get("sessionId", ""), config)
        if not path:
            continue
        tid = pending_bash(relay.tail_events(path, 400_000))
        if not tid or tid in done:
            continue
        ages = [a for _, a in shell_children(int(s["pid"]), proc)]
        if not ages or max(ages) < after:
            continue
        rec = {"at": time.time(), "pid": s["pid"], "tty": s["tty"], "tool_use": tid, "running_s": round(max(ages), 1), "dry_run": dry}
        if not dry:
            pusher(s["tty"], relay.KEYS["ctrl-b"])
        done.add(tid)
        results.append(rec)
    return results


def config_dirs(proc="/proc", home=None, default=relay.CONFIG):
    """Every Claude config folder that holds live sessions: the default one, each ~/.claude* folder with a sessions/ registry, and the CLAUDE_CONFIG_DIR of every running claude process (another account's scratch folder, for example)."""
    home = home or os.path.expanduser("~")
    found = [default]
    try:
        for n in sorted(os.listdir(home)):
            d = os.path.join(home, n)
            if n.startswith(".claude") and os.path.isdir(os.path.join(d, "sessions")):
                found.append(d)
    except OSError:
        pass
    try:
        names = os.listdir(proc)
    except OSError:
        names = []
    for n in names:
        if not n.isdigit():
            continue
        try:
            if open("%s/%s/comm" % (proc, n)).read().strip() != "claude":
                continue
            for kv in open("%s/%s/environ" % (proc, n), "rb").read().split(b"\0"):
                if kv.startswith(b"CLAUDE_CONFIG_DIR="):
                    found.append(kv.split(b"=", 1)[1].decode("utf-8", "replace"))
        except OSError:
            continue   # a process of another user: its environment is not readable
    out = []
    for d in found:
        d = os.path.abspath(d)
        if d not in out and os.path.isdir(os.path.join(d, "sessions")):
            out.append(d)
    return out


def scan_all(after=12.0, dry=False, done=None, proc="/proc", pusher=relay.push, configs=None):
    """One pass over every live CLI session of every config folder; a pid seen in two folders is handled once."""
    done = set() if done is None else done
    results, seen = [], set()
    for c in (configs if configs is not None else config_dirs(proc)):
        for r in scan(after, dry, done, config=c, proc=proc, pusher=pusher):
            if r["pid"] not in seen:
                seen.add(r["pid"]); results.append(r)
    return results


_LOCK = None


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--once", action="store_true")
    ap.add_argument("--dry-run", action="store_true")
    ap.add_argument("--after", type=float, default=12.0)
    ap.add_argument("--interval", type=float, default=3.0)
    a = ap.parse_args()
    done = set()
    os.makedirs(os.path.dirname(LOG), exist_ok=True)
    if not a.once:   # one watcher only: a second copy exits at once (the lock dies with its process)
        global _LOCK
        _LOCK = open(os.path.join(os.path.dirname(LOG), "ctrlb.lock"), "w")
        try: fcntl.flock(_LOCK, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except OSError: print("ctrlb already running", flush=True); return
    while True:
        try:
            batch = scan_all(a.after, a.dry_run, done)
        except Exception:   # one bad scan must not end the watcher (it had been restarted ~1,900 times, pressing nothing since 2026-11-19): record why and go on
            import traceback
            open(os.path.join(os.path.dirname(LOG), "ctrlb-errors.log"), "a").write(time.strftime("%Y-%m-%dT%H:%M:%S ") + traceback.format_exc() + "\n")
            batch = []
        for r in batch:
            line = json.dumps(r)
            print(line, flush=True)
            open(LOG, "a").write(line + "\n")
        if a.once:
            return
        time.sleep(a.interval)


if __name__ == "__main__":
    main()
