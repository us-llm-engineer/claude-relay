#!/usr/bin/env python3
"""ClaudeRelay WSL-side helper. Stdlib only. Every command prints one JSON document on stdout.

  sessions                  live Claude Code sessions (registry + liveness + tty + backend queue)
  queue <pid>               prompts the backend holds for one session and the current turn's activity
  inject <pid> [--no-enter] text on stdin is pasted into the session's TUI, then Enter
  key <pid> <name>          one key: enter esc ctrl-c up down left right tab
  _tiocsti <tty>            internal: root-only, bytes on stdin go into <tty>'s input queue

Injection only ever targets a pid that is in the Claude registry, alive, and whose start time matches the record.
"""
import glob, json, os, re, subprocess, sys, time

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
CONFIG = os.environ.get("CLAUDE_CONFIG_DIR") or os.path.expanduser("~/.claude")
KEYS = {"ctrl-b": b"\x02", "enter": b"\r", "esc": b"\x1b", "ctrl-c": b"\x03", "up": b"\x1b[A", "down": b"\x1b[B",
        "right": b"\x1b[C", "left": b"\x1b[D", "tab": b"\t"}
PASTE_OPEN, PASTE_CLOSE = b"\x1b[200~", b"\x1b[201~"


# ---------------------------------------------------------------- sessions
def proc_start(pid, proc="/proc"):
    """Field 22 of /proc/<pid>/stat (start time in clock ticks), or None when the process is gone."""
    try:
        raw = open("%s/%d/stat" % (proc, pid)).read()
    except OSError:
        return None
    return raw[raw.rindex(")") + 2:].split()[19]  # fields after the comm; index 19 is field 22


def tty_of(pid, proc="/proc"):
    try:
        t = os.readlink("%s/%d/fd/0" % (proc, pid))
    except OSError:
        return None
    return t if t.startswith("/dev/pts/") else None


def live_sessions(config=CONFIG, proc="/proc"):
    """Registry records whose process is alive and is the same process (start time matches)."""
    out = []
    for f in glob.glob(os.path.join(config, "sessions", "*.json")):
        try:
            rec = json.load(open(f))
            pid = int(rec["pid"])
        except (OSError, ValueError, KeyError, TypeError):
            continue
        start = proc_start(pid, proc)
        if start is None:
            continue
        if rec.get("procStart") and str(rec["procStart"]) != start:
            continue  # the pid was reused by another process
        rec["tty"] = tty_of(pid, proc)
        out.append(rec)
    return out


COMPACT_AT = 0.37                 # a session above this share of its context window is compacted before it resumes
RESUME_TEXT = "resume your build with my feedback"   # the prompt sent after a switch


def context_fraction(events):
    """Share of the context window used by the newest API request in the transcript: input + cache read + cache write over the window
    (1M when the model name carries [1m], else 200k). None when the transcript has no request yet. An estimate: the exact figure is /context."""
    for e in reversed(events):
        if e.get("type") != "assistant":
            continue
        m = e.get("message") or {}
        u = m.get("usage") or {}
        if not u or m.get("model") in (None, "<synthetic>"):
            continue
        used = (u.get("input_tokens") or 0) + (u.get("cache_read_input_tokens") or 0) + (u.get("cache_creation_input_tokens") or 0)
        window = 1_000_000 if "[1m]" in str(m.get("model")) else 200_000
        return used / window
    return None


def compact_count(events):
    """How many finished compactions the transcript holds (each leaves a system compact_boundary event)."""
    return sum(1 for e in events if e.get("type") == "system" and e.get("subtype") == "compact_boundary")


def transcript_path(session_id, config=CONFIG):
    hits = glob.glob(os.path.join(config, "projects", "*", session_id + ".jsonl"))
    return hits[0] if hits else None


# ---------------------------------------------------------------- transcript / queue
def tail_events(path, max_bytes=3_000_000):
    """Parsed JSON events from the last max_bytes of the file (a cut first line is dropped)."""
    size = os.path.getsize(path)
    with open(path, "rb") as fh:
        if size > max_bytes:
            fh.seek(size - max_bytes)
            fh.readline()
        data = fh.read()
    events = []
    for line in data.splitlines():
        try:
            events.append(json.loads(line))
        except ValueError:
            pass
    return events


def read_new(path, pos, first_bytes=8_000_000):
    """Events appended since byte offset `pos` (None: the last `first_bytes`). Returns (events, new_pos); a half-written last line is left for the next read."""
    size = os.path.getsize(path)
    start = max(0, size - first_bytes) if pos is None or pos > size else pos
    with open(path, "rb") as fh:
        fh.seek(start)
        data = fh.read()
    skipped = 0
    if (pos is None or pos > size) and start > 0:        # we landed in the middle of a line: drop it
        nl = data.find(b"\n")
        skipped = len(data) if nl < 0 else nl + 1
        data = data[skipped:]
    end = data.rfind(b"\n")
    if end < 0:
        return [], start + skipped
    events = []
    for line in data[:end + 1].splitlines():
        try:
            events.append(json.loads(line))
        except ValueError:
            pass
    return events, start + skipped + end + 1


def pending_queue(events):
    """Prompts the backend still holds: enqueue adds, dequeue pops the oldest, remove drops the matching one."""
    q = []
    for e in events:
        if e.get("type") != "queue-operation":
            continue
        op = e.get("operation")
        if op == "enqueue":
            q.append({"text": e.get("content", ""), "at": e.get("timestamp")})
        elif op == "dequeue" and q:
            q.pop(0)
        elif op == "remove":
            for i, item in enumerate(q):
                if item["text"] == e.get("content", ""):
                    del q[i]
                    break
    return q


def _text_of(msg):
    c = msg.get("content") if isinstance(msg, dict) else None
    if isinstance(c, str):
        return c
    if isinstance(c, list):
        return "\n".join(b.get("text", "") for b in c if isinstance(b, dict) and b.get("type") == "text")
    return ""


def is_prompt(e):
    """A user event that a person (or a queued prompt) wrote: text, and no tool result in it."""
    if e.get("type") != "user" or e.get("isMeta"):
        return False
    c = (e.get("message") or {}).get("content")
    if isinstance(c, str):
        return bool(c.strip())
    if isinstance(c, list):
        kinds = [b.get("type") for b in c if isinstance(b, dict)]
        return "text" in kinds and "tool_result" not in kinds
    return False


def current_turn(events, limit=40):
    """Activity since the last real user prompt: assistant text and tool calls, newest last."""
    start = 0
    for i, e in enumerate(events):
        if is_prompt(e):
            start = i + 1
    items = []
    for e in events[start:]:
        if e.get("type") != "assistant":
            continue
        for b in (e.get("message") or {}).get("content") or []:
            if not isinstance(b, dict):
                continue
            if b.get("type") == "text" and b.get("text", "").strip():
                items.append({"kind": "text", "at": e.get("timestamp"), "text": b["text"][:4000]})
            elif b.get("type") == "tool_use":
                inp = b.get("input") or {}
                desc = next((str(inp[k]) for k in ("description", "command", "file_path", "pattern", "query", "url", "prompt") if inp.get(k)), "")
                items.append({"kind": "tool", "at": e.get("timestamp"), "name": b.get("name"), "text": desc[:300]})
    return items[-limit:]


# ---------------------------------------------------------------- injection
def build_payload(text, enter=True):
    """Text goes in as one bracketed paste (so no character is read as a key); Enter is separate."""
    body = text.rstrip("\r\n").encode("utf-8")
    return (PASTE_OPEN + body + PASTE_CLOSE) if body else b""


def find_session(pid, config=CONFIG, proc="/proc"):
    for s in live_sessions(config, proc):
        if s["pid"] == pid:
            return s
    return None


TTY_BUF = 4095        # the kernel's input queue per terminal; bytes beyond it are silently dropped
HIGH_WATER = 2500     # wait for the TUI to read before the queue gets this full


def _tiocsti(tty, data, patience=10.0):
    """Types data into a tty one byte at a time, pacing against the terminal's own queue so a slow (laggy) TUI never loses bytes.
    Raises BufferError, saying how many bytes went in, if the TUI stops reading for `patience` seconds."""
    import fcntl, struct, termios
    fd = os.open(tty, os.O_RDWR | os.O_NOCTTY)
    try:
        for i, b in enumerate(data):
            if i % 128 == 0:
                waited = 0.0
                while struct.unpack("i", fcntl.ioctl(fd, termios.FIONREAD, b"\0\0\0\0"))[0] > HIGH_WATER:
                    if waited >= patience:
                        raise BufferError("terminal is not reading input: %d of %d bytes delivered" % (i, len(data)))
                    time.sleep(0.02)
                    waited += 0.02
            fcntl.ioctl(fd, termios.TIOCSTI, bytes([b]))
    finally:
        os.close(fd)


TTY_INJECT = "/usr/local/libexec/claude-tty-inject"   # root-owned and outside the home folder; types only into this user's own Claude sessions
HELPER_CHUNK = 512


def session_of_tty(tty, config=CONFIG, proc="/proc"):
    """The id of the one live Claude Code session whose terminal is `tty`, or None (none, or two: never guess)."""
    ids = {r.get("sessionId") for r in live_sessions(config, proc) if r.get("tty") == tty and r.get("sessionId")}
    return next(iter(ids)) if len(ids) == 1 else None


def push_via_helper(tty, data, helper=TTY_INJECT, sudo=("sudo", "-n"), config=CONFIG, proc="/proc", patience=10.0):
    """Types `data` through the root-owned helper. True when every byte went in; False when the helper cannot serve this terminal and NOTHING was typed (the caller falls back).
    Once typing has started and then fails it raises: typing the text twice is worse than not typing it. Paced like _tiocsti: the terminal's own queue length is read first."""
    import fcntl, struct, termios
    sid = session_of_tty(tty, config, proc)
    if not sid or not os.path.exists(helper):
        return False
    try:
        fd = os.open(tty, os.O_RDWR | os.O_NOCTTY)   # the terminal is the user's own: reading its queue length needs no root
        p = subprocess.Popen([*sudo, helper, sid], stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE)
    except OSError:
        return False
    sent = 0
    try:
        for i in range(0, len(data), HELPER_CHUNK):
            waited = 0.0
            while struct.unpack("i", fcntl.ioctl(fd, termios.FIONREAD, b"\0\0\0\0"))[0] > HIGH_WATER:
                if waited >= patience:
                    raise BufferError("terminal is not reading input: %d of %d bytes delivered" % (sent, len(data)))
                time.sleep(0.02)
                waited += 0.02
            chunk = data[i:i + HELPER_CHUNK]
            p.stdin.write((chunk.hex() + "\n").encode())
            p.stdin.flush()
            if p.stdout.readline().strip() != b"ok":
                if sent == 0:
                    return False
                raise RuntimeError("typing stopped after %d of %d bytes: %s" % (sent, len(data), p.stderr.read().decode("utf-8", "replace").strip()))
            sent += len(chunk)
        return True
    finally:
        os.close(fd)
        try:
            p.stdin.close()
        except OSError:
            pass
        try:
            p.wait(timeout=5)
        except subprocess.TimeoutExpired:
            p.kill()


def push(tty, data):
    """Sends bytes into a tty; root is needed for a terminal that is not ours. The root-owned helper goes first; the old sudo rule below is only the fallback, and goes when the human removes it."""
    if os.geteuid() == 0:
        _tiocsti(tty, data)
        return
    try:
        if push_via_helper(tty, data):
            return
    except BufferError as e:
        raise RuntimeError("injection failed: " + str(e))   # the same kind of error the sudo path raises
    r = subprocess.run(["sudo", "-n", "env", "RELAY_PATIENCE=" + os.environ.get("RELAY_PATIENCE", "10"), sys.executable, os.path.abspath(__file__), "_tiocsti", tty],
                       input=data, capture_output=True, timeout=60)
    if r.returncode != 0:
        raise RuntimeError("sudo injection failed: " + (r.stderr.decode("utf-8", "replace").strip() or "needs a passwordless sudo"))


def inject(pid, text, enter=True, config=CONFIG, proc="/proc", pusher=push, pause=0.15):
    s = find_session(pid, config, proc)
    if not s:
        return {"ok": False, "error": "session %d is not a live Claude Code session" % pid}
    if not s.get("tty"):
        return {"ok": False, "error": "session %d has no terminal to type into" % pid}
    payload = build_payload(text)
    if not payload and not enter:
        return {"ok": False, "error": "nothing to send"}
    if payload:
        pusher(s["tty"], payload)
    if enter:
        if payload:
            time.sleep(pause)  # the TUI must finish the paste before Enter arrives
        pusher(s["tty"], KEYS["enter"])
    return {"ok": True, "pid": pid, "tty": s["tty"], "at": time.time()}


def press(pid, name, config=CONFIG, proc="/proc", pusher=push):
    if name not in KEYS:
        return {"ok": False, "error": "unknown key %r" % name}
    s = find_session(pid, config, proc)
    if not s or not s.get("tty"):
        return {"ok": False, "error": "session %d cannot take keys" % pid}
    pusher(s["tty"], KEYS[name])
    return {"ok": True}


# ---------------------------------------------------------------- /mcp from files
def mcp_servers(cwd, config=CONFIG, claude_json=None, now=None):
    """MCP servers Claude Code would load for `cwd`, from its files only: user and local scope in ~/.claude.json, project scope in <cwd>/.mcp.json.
    Marks the ones waiting for authentication and the OAuth state of those that have a login. Secrets (env, args, tokens) are never returned."""
    now = now or time.time()
    cj = claude_json or os.path.join(os.path.dirname(config.rstrip("/")), ".claude.json")
    def load(p):
        try:
            return json.load(open(p))
        except (OSError, ValueError):
            return {}
    data, found = load(cj), {}
    for name, sv in (data.get("mcpServers") or {}).items():
        found[name] = ("user", sv)
    for name, sv in (((data.get("projects") or {}).get(cwd) or {}).get("mcpServers") or {}).items():
        found[name] = ("local", sv)
    for name, sv in (load(os.path.join(cwd or "/", ".mcp.json")).get("mcpServers") or {}).items():
        found.setdefault(name, ("project", sv))
    needs = load(os.path.join(config, "mcp-needs-auth-cache.json"))
    creds = (load(os.path.join(config, ".credentials.json")).get("mcpOAuth") or {})
    out = []
    for name in sorted(found):
        scope, sv = found[name]
        sv = sv if isinstance(sv, dict) else {}
        login = next((v for k, v in creds.items() if k.split("|")[0] == name and isinstance(v, dict)), None)
        row = {"name": name, "scope": scope, "type": sv.get("type") or ("stdio" if sv.get("command") else "http" if sv.get("url") else "?"),
               "target": os.path.basename(str(sv["command"])) if sv.get("command") else str(sv.get("url", "")).split("?")[0],
               "needsAuth": name in needs, "login": None}
        if login:
            exp = (login.get("expiresAt") or 0) / 1000.0
            row["login"] = {"expired": bool(exp) and exp < now, "refreshable": bool(login.get("refreshToken"))}
        out.append(row)
    return out


# ---------------------------------------------------------------- /btw as a managed, disposable fork
BTW_PROMPT = ("This is a side question asked while the main session keeps working. Answer it briefly from what this conversation already contains. "
              "Do not use tools, do not continue the main task, and say so if the conversation does not answer it.")


def btw(pid, question, config=CONFIG, proc="/proc", timeout=150, claude="claude", lock_dir=None):
    """Answers a side question from a fork of the live session. Each ask forks the transcript as it is on disk right now
    (so the answer is never behind the live session) and persists nothing (--no-session-persistence), so there is no copy to dispose of.
    One ask per session at a time; a hung child is killed at the time limit."""
    import fcntl
    s = find_session(pid, config, proc)
    if not s or not s.get("sessionId"):
        return {"ok": False, "error": "session %d is not a live Claude Code session" % pid}
    if not question.strip():
        return {"ok": False, "error": "empty question"}
    lock_dir = lock_dir or os.path.expanduser("~/.local/share/claude-relay/locks")
    os.makedirs(lock_dir, exist_ok=True)
    lk = open(os.path.join(lock_dir, "btw-%s.lock" % s["sessionId"]), "w")
    try:
        fcntl.flock(lk, fcntl.LOCK_EX | fcntl.LOCK_NB)
    except OSError:
        return {"ok": False, "error": "a side question is already running for this session"}
    t0 = time.time()
    cmd = [claude, "-p", "--resume", s["sessionId"], "--fork-session", "--no-session-persistence", "--output-format", "json", "--tools", "",
           "--strict-mcp-config", "--disable-slash-commands", "--max-budget-usd", "1", "--append-system-prompt", BTW_PROMPT]
    if s.get("cwd") and not os.path.isdir(s["cwd"]):
        lk.close()
        return {"ok": False, "error": "the session's folder no longer exists: " + s["cwd"]}
    try:
        p = subprocess.Popen(cmd, cwd=s.get("cwd") or None, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE, start_new_session=True)
    except OSError as e:
        lk.close()
        return {"ok": False, "error": "could not start claude: %s" % e}
    try:
        out, err = p.communicate(question.encode("utf-8"), timeout=timeout)
    except subprocess.TimeoutExpired:
        import signal
        os.killpg(p.pid, signal.SIGKILL)
        p.communicate()
        return {"ok": False, "error": "side question timed out after %d s (the fork was killed)" % timeout}
    finally:
        lk.close()
    try:
        res = json.loads(out)
    except ValueError:
        return {"ok": False, "error": (err.decode("utf-8", "replace").strip() or "no answer")[:300]}
    if res.get("is_error"):
        return {"ok": False, "error": str(res.get("result"))[:300]}
    return {"ok": True, "answer": res.get("result", ""), "seconds": round(time.time() - t0, 1), "cost": res.get("total_cost_usd")}


# ---------------------------------------------------------------- token packets (one per API request, from the transcript)
def _ms(ts):
    import datetime as dt
    try:
        return dt.datetime.fromisoformat(ts.replace("Z", "+00:00")).timestamp()
    except (ValueError, AttributeError):
        return None


def token_packets(events, limit=60):
    """One packet per API request: the usage Claude Code recorded for it. Streamed blocks of one request repeat the same usage, so they are grouped
    by request id (largest counts win). Synthetic rows (local errors) are skipped. Newest last."""
    by, order, prev_ts = {}, [], None
    for e in events:
        ts = _ms(e.get("timestamp"))
        if e.get("type") != "assistant":
            if ts and e.get("type") in ("user", "system"):
                prev_ts = ts
            continue
        m = e.get("message") or {}
        u = m.get("usage") or {}
        if not u or m.get("model") in (None, "<synthetic>"):
            continue
        key = e.get("requestId") or m.get("id") or e.get("uuid")
        p = by.get(key)
        if p is None:
            p = by[key] = {"id": key, "t": ts, "model": m.get("model"), "in": 0, "out": 0, "cache_read": 0, "cache_write": 0, "tools": [],
                           "stop": None, "side": bool(e.get("isSidechain")), "wait": (ts - prev_ts) if ts and prev_ts and ts >= prev_ts else None}
            order.append(key)
        p["in"] = max(p["in"], u.get("input_tokens") or 0)
        p["out"] = max(p["out"], u.get("output_tokens") or 0)
        p["cache_read"] = max(p["cache_read"], u.get("cache_read_input_tokens") or 0)
        p["cache_write"] = max(p["cache_write"], u.get("cache_creation_input_tokens") or 0)
        p["stop"] = m.get("stop_reason") or p["stop"]
        p["last_t"] = ts
        for b in m.get("content") or []:
            if isinstance(b, dict) and b.get("type") == "tool_use" and b.get("name") not in p["tools"]:
                p["tools"].append(b.get("name"))
        if ts:
            prev_ts = ts
    out = []
    for k in order[-limit:]:
        p = by[k]
        p["prompt"] = p["in"] + p["cache_read"] + p["cache_write"]
        p["hit"] = (p["cache_read"] / p["prompt"]) if p["prompt"] else None
        p["took"] = (p["last_t"] - p["t"]) if p.get("last_t") and p["t"] else None
        p["text"] = describe_packet(p)
        out.append(p)
    return out


def _k(n):
    return "%.1fk" % (n / 1000.0) if n >= 1000 else str(n)


def describe_packet(p):
    """One sentence on what happened at this request."""
    bits = ["Sent a %s-token prompt" % _k(p["prompt"])]
    if p["hit"] is not None:
        bits.append("%d%% of it read from cache" % round(p["hit"] * 100))
    if p["cache_write"]:
        bits.append("%s newly cached" % _k(p["cache_write"]))
    if p["in"]:
        bits.append("%s uncached input" % _k(p["in"]))
    s = ", ".join(bits) + "; the model wrote %s token%s" % (_k(p["out"]), "" if p["out"] == 1 else "s")
    s += {"tool_use": ", then asked for " + (", ".join(p["tools"]) or "a tool"), "end_turn": " and ended its turn", "max_tokens": " and hit the output limit"}.get(p["stop"], "")
    if p.get("side"):
        s += " (a sub-agent request)"
    return s + (" in %.1f s" % p["took"] if p.get("took") else "") + "."


def session_cost(events):
    for e in reversed(events):
        if e.get("type") == "cost-state":
            try:
                return float(e.get("totalCostUSD"))
            except (TypeError, ValueError):
                return None
    return None


# ---------------------------------------------------------------- sign-in of further accounts without touching live sessions
GROUP_FILE = os.path.expanduser("~/.claude/mcp-servers/claude-in-gcp/group_1.accounts.json")


# the relay only uses these accounts. The shared group file lists more (grace, heidi), and the relay must never try to sign
# those in. ~/.local/share/claude-relay/roster.json ({"accounts": [...]}) overrides the list.
DEFAULT_ROSTER = ("alice@example.com", "bob@example.com", "carol@example.com", "dave@example.com", "erin@example.com", "frank@example.com")
ROSTER_FILE = os.path.expanduser("~/.local/share/claude-relay/roster.json")


def roster(path=ROSTER_FILE):
    try:
        got = [e.lower() for e in json.load(open(path)).get("accounts", []) if isinstance(e, str)]
        if got:
            return got
    except (OSError, ValueError, TypeError, AttributeError):
        pass
    return list(DEFAULT_ROSTER)


def group_emails(path=GROUP_FILE, roster_file=ROSTER_FILE):
    allowed = set(roster(roster_file))
    try:
        return [a["email"] for a in json.load(open(path)).get("accounts", []) if isinstance(a, dict) and a.get("email") and a["email"].lower() in allowed]
    except (OSError, ValueError, TypeError):
        return []


def add_login(email, vault, scratch, claude="claude", timeout=240, opener=None, open_after=8, authorizer=None, status=None):
    """`claude auth login --email <email>` in its own scratch config dir (CLAUDE_CONFIG_DIR), so the signed-in account and every live session stay
    untouched. When the login lands it is copied into the vault and the scratch dir is deleted.

    Two ways to get the approval:
      * authorizer(url, email) -> "code#state": drives a browser (browser_login.authorize), and the code is pasted into the waiting `claude auth login`.
        The process is kept alive for the whole time (its PKCE secret lives there) and the CLI is told not to open a browser of its own.
      * no authorizer: the sign-in URL is opened in the Windows browser and one click by the person finishes it (the original behaviour).
    `status(phase, detail)` hears each step. Passwords and CAPTCHAs are never handled here."""
    import accounts, re, shutil, signal, hashlib
    say = status or (lambda *a: None)
    if claude == "claude":                                    # a systemd user unit has no ~/.local/bin on its PATH
        claude = shutil.which("claude") or next((c for c in (os.path.expanduser("~/.local/bin/claude"), "/usr/local/bin/claude") if os.access(c, os.X_OK)), "claude")
    d = os.path.join(scratch, hashlib.sha1(email.encode()).hexdigest()[:8])
    shutil.rmtree(d, ignore_errors=True)
    os.makedirs(d, mode=0o700)
    env = dict(os.environ, CLAUDE_CONFIG_DIR=d)
    if authorizer:
        env["BROWSER"] = "/bin/true"                      # the script owns the browser; the CLI must not open a second window
    try:
        p = subprocess.Popen([claude, "auth", "login", "--email", email], env=env, stdin=subprocess.PIPE if authorizer else subprocess.DEVNULL,
                             stdout=subprocess.PIPE, stderr=subprocess.STDOUT, start_new_session=True)
    except OSError as e:
        shutil.rmtree(d, ignore_errors=True)
        return {"ok": False, "error": "could not start claude: %s" % e}
    import select
    t0, seen, opened, out = time.time(), b"", False, None
    cred, cj = os.path.join(d, ".credentials.json"), os.path.join(d, ".claude.json")
    url_re = re.compile(rb"https://[^\s\x1b\x07]+(?=[\s\x1b\x07])")        # complete only once something follows it: the URL arrives in chunks
    pasted_at = None
    try:
        while time.time() - t0 < timeout or (pasted_at and time.time() - pasted_at < 90):
            if select.select([p.stdout], [], [], 0.5)[0]:
                chunk = os.read(p.stdout.fileno(), 4096)
                seen += chunk
            m = url_re.search(seen) if not opened else None
            if m and not os.path.exists(cred) and (authorizer or time.time() - t0 > open_after):
                opened = True
                url = m.group(0).decode()
                try:                                  # the app can show/open it too if the daemon's own opener cannot reach Windows
                    open(os.path.join(scratch, "current-url.txt"), "w").write(url)
                except OSError:
                    pass
                if authorizer:
                    say("signin_url", "sign-in link ready for %s" % email)
                    try:
                        code = authorizer(url, email)
                    except Exception as e:             # LoginError and anything else: the run ends, nothing is half-stored
                        out = {"ok": False, "error": str(e), "kind": getattr(e, "kind", "error")}
                        break
                    try:
                        p.stdin.write((code + "\n").encode()); p.stdin.flush()
                    except (OSError, ValueError):
                        out = {"ok": False, "error": "claude no longer waited for the code: " + seen.decode("utf-8", "replace").strip()[-200:]}
                        break
                    say("pasting", "code handed to claude")
                    pasted_at = time.time()
                else:
                    try:
                        (opener or (lambda u: subprocess.Popen(["explorer.exe", u])))(url)
                    except OSError:
                        pass
            if os.path.exists(cred) and os.path.exists(cj):
                time.sleep(1.0)  # let claude finish writing both files
                try:
                    got = accounts.capture(vault, d, cj)
                except (OSError, KeyError, ValueError):
                    continue
                out = {"ok": True, "email": got, "asked": email, "same": got.lower() == email.lower()}
                say("done", got)
                break
            if p.poll() is not None and not os.path.exists(cred):
                out = {"ok": False, "error": "claude ended without a login: " + seen.decode("utf-8", "replace").strip()[-200:]}
                break
        if out is None:
            out = {"ok": False, "error": "no approval in the browser within %d s" % timeout}
    finally:
        try:
            os.killpg(p.pid, signal.SIGKILL)
        except OSError:
            pass
        p.wait()
        shutil.rmtree(d, ignore_errors=True)
        try:
            os.remove(os.path.join(scratch, "current-url.txt"))
        except OSError:
            pass
    return out


# ---------------------------------------------------------------- what the app uses to talk to relayd (it only reads state and drops requests)
SHARE = os.path.expanduser("~/.local/share/claude-relay")


def read_state(share=SHARE, now=None):
    now = now or time.time()
    try:
        st = json.load(open(os.path.join(share, "state.json")))
    except (OSError, ValueError):
        return {"daemon": {"alive": False}, "error": "relayd has not written any state yet"}
    d = st.setdefault("daemon", {})
    pid = d.get("pid")
    d["alive"] = bool(pid) and os.path.isdir("/proc/%s" % pid) and now - st.get("updatedAt", 0) < 3 * (d.get("interval") or 60) + 30
    d["age"] = round(now - st.get("updatedAt", 0), 1)
    return st


def harness():
    """Everything the "Claude harness" tab shows, in one read: grants, Gemini records, MCP servers, restart timings, the feed,
    refusals and the claude-manage command tree. Read-only; a part that cannot be read comes back empty with its error."""
    import glob, subprocess
    home = os.path.expanduser("~"); out = {"t": time.time(), "errors": []}
    def part(name, fn):
        try:
            out[name] = fn()
        except Exception as e:  # one unreadable source must not blank the tab
            out[name] = None; out["errors"].append("%s: %s" % (name, type(e).__name__))
    def tty():
        g = []
        for f in sorted(glob.glob("/etc/claude-tty-allow.d/*")):
            try:
                g.append({"session": os.path.basename(f), "until": float(open(f).read().strip())})
            except (OSError, ValueError):
                pass
        return g
    gem = os.path.join(home, ".claude/state/ask-gemini")
    def gemini():
        recs = []
        for f in glob.glob(os.path.join(gem, "conversations", "*.json")):
            try:
                recs.append(json.load(open(f)))
            except (OSError, ValueError):
                pass
        try:
            lock = json.load(open(os.path.join(home, ".claude/state/ask-gate.json"))).get("lock")
        except (OSError, ValueError):
            lock = None
        try:
            browsers = json.load(open(os.path.join(gem, "browsers.json")))
        except (OSError, ValueError):
            browsers = {}
        return {"conversations": sorted(recs, key=lambda r: r.get("updated", ""), reverse=True), "lock": lock, "browsers": browsers}
    def manage(*a):
        r = subprocess.run([sys.executable, os.path.join(home, ".claude/harness/claude_manage.py"), *a, "--json"], capture_output=True, text=True, timeout=20, env=dict(os.environ, CLAUDE_MANAGE_NO_FEED="1"))
        return json.loads(r.stdout or "null")
    def tail(path, n):
        try:
            return [json.loads(l) for l in open(path).read().splitlines()[-n:] if l.strip()]
        except (OSError, ValueError):
            return []
    part("tty", tty); part("gemini", gemini)
    part("mcp", lambda: manage("mcp", "status"))
    part("restarts", lambda: tail(os.path.join(home, ".cache/claude-terminal/restart.jsonl"), 16))
    part("feed", lambda: tail(os.path.join(SHARE, "harness.jsonl"), 60))
    part("tree", lambda: manage("help"))
    def refused():
        j = subprocess.run(["journalctl", "--no-pager", "-q", "-t", "claude-tty-inject", "--since", "today"], capture_output=True, text=True, timeout=10)
        return {"tty": sum(1 for l in j.stdout.splitlines() if "refused" in l)}
    part("refused", refused)
    def requests():   # grants an agent asked the human for (claude-manage grants request): pending ones, and the last decided ones
        rs = manage("grants", "list", "all") or []
        pend = [r for r in rs if r.get("status") == "pending"]
        return {"pending": pend, "recent": [r for r in rs if r.get("status") != "pending"][:8]}
    part("requests", requests)
    # Worker permissions of Workflow projects: what is granted, for the Worker permissions tab; None until the harness has the workers command (the tab says so)
    part("workers", lambda: manage("workers", "list"))
    # Revert and message approval: what was granted (the Management tab) and each session's auto-accept tick (Claude communication); None until the harness has the commands
    part("applied", lambda: manage("applied", "list"))
    part("messages", lambda: manage("messages", "agents"))
    def autogrant():   # the window the human opened with claude-manage autogrant on: until when, how many requests it granted (None when closed)
        try:
            d = json.load(open(os.path.join(home, ".local/share/claude-relay/auto-grant.json")))
        except (OSError, ValueError):
            return None
        return d if d.get("until", 0) > time.time() else None
    part("autogrant", autogrant)
    def install():   # the signed install: which sealed files changed since the human last sealed them; the panel offers Show changes and Seal
        r = subprocess.run([sys.executable, os.path.join(home, ".claude/harness/claude_manage.py"), "signing", "verify"], capture_output=True, text=True, timeout=30,
                           env=dict(os.environ, NO_COLOR="1", CLAUDE_MANAGE_NO_FEED="1", CLAUDE_MANAGE_NO_DIFF="1"))
        lines = r.stdout.splitlines(); stripped = [l.strip() for l in lines]; drift = []
        if "DRIFT:" in stripped:
            for l in lines[stripped.index("DRIFT:") + 1:]:
                if not l.startswith("  "): break
                drift.append(l.strip())
        return {"signed": any(l.startswith("mode: signed") for l in lines), "intact": "install intact" in r.stdout, "drift": drift}
    part("install", install)
    return out


def post_request(kind, args, share=SHARE):
    """kind: use <email> | set_auto <on|off> | hold | add_logins <email...|all> | resync <email|all> | add_account [email] [confirmed] | remove_account <email>"""
    req = {"kind": kind}
    if kind == "use" and args:
        req["email"] = args[0]
    elif kind == "set_auto":
        req["value"] = bool(args) and args[0] == "on"
    elif kind == "add_logins":
        req["emails"] = group_emails() if args == ["all"] else args
    elif kind == "resync":
        req["email"] = args[0] if args else "all"
        req["rebalance"] = req["email"] == "all"          # the app's Sync button: read everything, then pick the best account
    elif kind == "add_account":
        # the person pressed Add account / Sync account and allowed the automated sign-in in the app's dialog
        req["email"] = next((a for a in args if a != "confirmed"), "")
        req["confirmed"] = "confirmed" in args
    elif kind == "remove_account":
        if not args:
            return {"ok": False, "error": "remove_account needs an email"}
        req["email"] = args[0]
    elif kind != "hold":
        return {"ok": False, "error": "unknown request"}
    d = os.path.join(share, "requests")
    os.makedirs(d, exist_ok=True)
    name = "%d-%d.json" % (time.time() * 1000, os.getpid())
    tmp = os.path.join(d, "." + name)
    json.dump(req, open(tmp, "w"))
    os.replace(tmp, os.path.join(d, name))   # the dot-prefixed temp name is skipped by the daemon until it is whole
    return {"ok": True}


def ensure_daemon():
    """Start relayd if it is not running: through systemd when the unit exists, otherwise detached."""
    if read_state()["daemon"].get("alive"):
        return {"ok": True, "started": False}
    r = subprocess.run(["systemctl", "--user", "start", "claude-relayd"], capture_output=True)
    if r.returncode != 0:
        subprocess.Popen([sys.executable, os.path.join(os.path.dirname(os.path.abspath(__file__)), "relayd.py")], start_new_session=True,
                         stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    return {"ok": True, "started": True}


# ---------------------------------------------------------------- cli
DAEMON = "http://127.0.0.1:18020/api/sessions"


def cloud_sessions(opener=None, timeout=2):
    """Sessions hosted by claude-in-gcp (Perch, OpenCode Go, Haiku in the cloud). [] when the daemon is not running."""
    import urllib.request
    try:
        with (opener or urllib.request.urlopen)(DAEMON, timeout=timeout) as r:
            data = json.loads(r.read())
        return [x for x in data if isinstance(x, dict) and x.get("sessionId")]
    except Exception:
        return []


def where(rec):
    """local = an interactive terminal session; cloud = hosted through claude-in-gcp (SDK-driven, no terminal of ours)."""
    if rec.get("entrypoint") == "cli" and rec.get("kind") != "bg" and rec.get("tty"):
        return "local"
    return "cloud" if str(rec.get("entrypoint", "")).startswith("sdk") else "other"


def _recent(ts, seconds):
    """True when the ISO time `ts` is within `seconds` of now; an unknown or unreadable time is not recent."""
    import datetime
    try:
        t = datetime.datetime.fromisoformat(str(ts).replace("Z", "+00:00"))
        return (datetime.datetime.now(datetime.timezone.utc) - t).total_seconds() < seconds
    except Exception:
        return False


def describe(config=CONFIG):
    rows = []
    for s in live_sessions(config):
        tp = transcript_path(s.get("sessionId", ""), config) if s.get("sessionId") else None
        queued = 0
        if tp:
            try:
                queued = len(pending_queue(tail_events(tp)))
            except OSError:
                pass
        rows.append({"pid": s["pid"], "sessionId": s.get("sessionId"), "name": s.get("name") or "", "cwd": s.get("cwd"),
                     "status": s.get("status"), "version": s.get("version"), "tty": s.get("tty"), "where": where(s),
                     "injectable": where(s) == "local", "queued": queued, "updatedAt": s.get("updatedAt")})
    for c in cloud_sessions():  # the daemon's own list is the live truth for cloud sessions
        rows.append({"pid": 0, "sessionId": c["sessionId"], "name": c.get("title") or "", "cwd": c.get("folder"),
                     "status": c.get("state"), "version": None, "tty": None, "where": "cloud", "injectable": False, "queued": 0,
                     "updatedAt": None, "model": c.get("model"), "alert": (c.get("alert") or {}).get("kind"), "lastActivity": c.get("lastActivity")})
    rows = [r for r in rows if not (r["where"] == "cloud" and r["pid"] != 0)]  # SDK-driven registry rows duplicate the daemon's
    # the daemon remembers cloud sessions after the VM stops; only one active in the last 15 minutes is live
    rows = [r for r in rows if r["where"] != "cloud" or _recent(r.get("lastActivity"), 900)]
    rows.sort(key=lambda r: (r["where"] != "local", -(r.get("updatedAt") or 0)))
    return rows


def account_state(config=CONFIG, claude_json=None, vault=None, log=None, fetcher=None, pool_fetcher=None, prefer=(), dead=(), billing=True, billing_fetcher=None):
    """Active account + usage, every vault account's last-known usage, and the rules' decision. Captures the active account into the vault."""
    import accounts, usage
    home = os.path.expanduser("~")
    claude_json = claude_json or os.path.join(home, ".claude.json")
    share = os.path.join(home, ".local/share/claude-relay")
    vault, log = vault or os.path.join(share, "vault"), log or os.path.join(share, "usage.jsonl")
    ident = accounts.active_identity(claude_json)
    out = {"active": ident, "usage": None, "error": None, "pool": [], "decision": None}
    if not ident:
        out["error"] = "no signed-in account"
        return out
    token, expired = usage.read_token(config)
    if token and not expired:
        res = (fetcher or usage.fetch)(token)
        if res.get("ok"):
            out["usage"] = res["usage"]
            if res.get("stale"):
                out["stale_age"] = res["stale"]                      # an old answer served while the endpoint is rate limiting: shown as stale, never logged as a new sample
            else:
                usage.log_sample(log, ident["email"], res["usage"])
        else:
            out["error"] = res.get("error")
    elif expired:
        out["error"] = "token expired; Claude Code refreshes it on its next request"
    try:
        accounts.capture(vault, config, claude_json)
    except (OSError, KeyError, ValueError):
        pass
    now = time.time()
    if out["usage"] is None:    # endpoint blocked or token expired: fall back to the newest logged sample, flagged as stale (no reset times known)
        last = usage.read_samples(log, now - 6 * 3600, usage.acct_key(ident["email"]))[-1:]
        if last and last[0].get("five") is not None and last[0].get("week") is not None:
            out["usage"] = {"five_hour": {"pct": last[0]["five"], "resets_at": None}, "weekly": {"pct": last[0]["week"], "resets_at": None}}
            out["stale_age"] = round(now - last[0]["t"])
    pool = []
    for email in sorted(os.listdir(vault)) if os.path.isdir(vault) else []:
        try:
            snap = json.load(open(os.path.join(vault, email, "account.json")))
        except (OSError, ValueError):
            continue
        a = {"label": email, "email": email, "created_at": snap["oauthAccount"].get("accountCreatedAt")}
        btok = None
        if email == ident["email"] and out["usage"]:
            a.update(out["usage"])
            btok = token if token and not expired else None
        else:
            tok = snap["claudeAiOauth"]
            if (tok.get("expiresAt") or 0) / 1000.0 > now:
                btok = tok["accessToken"]
                r = (pool_fetcher or fetcher or usage.fetch)(tok["accessToken"])
                if r.get("ok"):
                    a.update(r["usage"])
        if btok and billing:
            a["billing"] = (billing_fetcher or usage.billing_for)(email, btok)
        pool.append(a)
    out["pool"] = [{k: v for k, v in a.items()} for a in pool]
    have = {a["email"].lower() for a in pool}
    out["missing"] = [e for e in group_emails() if e.lower() not in have]
    out["missing"] += [e for e in dead if e.lower() != ident["email"].lower() and e not in out["missing"]]      # stored, but its login was refused: signed in again like a missing one
    out["dead"] = [e for e in dead]
    pref = [e.lower() for e in prefer or ()]
    unlogged = sorted(out["missing"], key=lambda e: (pref.index(e.lower()) if e.lower() in pref else len(pref), out["missing"].index(e)))
    out["decision"] = accounts.decide(pool, ident["email"], unlogged=unlogged)
    out["samples"] = usage.read_samples(log, now - 7200, usage.acct_key(ident["email"]))
    out["burn10"] = {f: usage.burn_rate(out["samples"], f, now) for f in ("five", "week")}
    out["wait_estimate"] = accounts.estimate_wait(pool, ident["email"], burn=out["burn10"])
    out["buckets"] = usage.burn_buckets(out["samples"], "five", now)
    return out


# ---------------------------------------------------------------- the commit gate
APPROVALS = os.path.expanduser("~/.claude/state/commit-approvals")
WORKFLOW_URL = os.environ.get("VWF_URL", "http://127.0.0.1:18640")
UUID_RE = re.compile(r"^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$")


def list_commits(directory=None):
    """Every held add_commits of every Workflow project (one JSON file each, written by the server), newest first. A torn or unreadable file is skipped."""
    directory = directory or APPROVALS
    rows = []
    try:
        names = os.listdir(directory)
    except OSError:
        names = []
    for n in names:
        if not n.endswith(".json"):
            continue
        try:
            with open(os.path.join(directory, n), encoding="utf-8") as f:
                r = json.load(f)
        except (OSError, ValueError):
            continue
        if isinstance(r, dict) and UUID_RE.match(str(r.get("uuid", ""))):
            rows.append(r)
    rows.sort(key=lambda r: str(r.get("created_at", "")), reverse=True)
    return {"ok": True, "approvals": rows[:600], "total": len(rows)}


def decide_commit(uuid, decision, directory=None, url=None, opener=None, timeout=170):
    """The human's click: tell the Workflow server to record (approved) or drop (rejected) one held add_commits. The server runs the recording and the gates, then alerts the session."""
    if not UUID_RE.match(uuid or "") or decision not in ("approved", "rejected"):
        return {"ok": False, "error": "usage: commit-decide <approval uuid> approved|rejected"}
    path = os.path.join(directory or APPROVALS, uuid + ".json")
    try:
        with open(path, encoding="utf-8") as f:
            rec = json.load(f)
        alias = rec["project"]["alias"]
    except (OSError, ValueError, KeyError, TypeError):
        return {"ok": False, "error": "no such approval file for " + uuid}
    if not re.match(r"^[A-Za-z0-9._-]{1,80}$", str(alias)):
        return {"ok": False, "error": "the approval names no valid project"}
    import urllib.request, urllib.error
    base = (url or WORKFLOW_URL).rstrip("/")
    req = urllib.request.Request("%s/api/projects/%s/commit-approvals/%s/decide" % (base, alias, uuid), method="POST",
                                 data=json.dumps({"decision": decision, "by": "human (Claude Relay)"}).encode(),
                                 headers={"content-type": "application/json", "origin": base})
    try:
        with (opener or urllib.request.urlopen)(req, timeout=timeout) as r:
            body = json.loads(r.read().decode("utf-8") or "{}")
    except urllib.error.HTTPError as e:
        try:
            msg = json.loads(e.read().decode("utf-8")).get("error") or str(e)
        except (ValueError, OSError):
            msg = str(e)
        return {"ok": False, "error": msg[:400]}
    except (OSError, ValueError) as e:
        return {"ok": False, "error": "the Workflow server did not answer: " + str(e)[:200]}
    result = body.get("result") if isinstance(body, dict) else None
    return {"ok": bool(body.get("ok")), "status": body.get("status", ""), "error": (result or {}).get("error", "") if isinstance(result, dict) else ""}


def view_commit(alias, repo, sha, url=None, opener=None, timeout=60):
    """The View button: the content of one commit (message, diff, and the code extractions linked to it with their comments), read from the Workflow server. Read only."""
    if not re.match(r"^[A-Za-z0-9._-]{1,80}$", alias or "") or not re.match(r"^[A-Za-z0-9._-]{1,64}$", repo or "") or not re.match(r"^[0-9a-fA-F]{7,40}$", sha or ""):
        return {"ok": False, "error": "usage: commit-view <project alias> <repository> <sha>"}
    import urllib.request, urllib.error
    base = (url or WORKFLOW_URL).rstrip("/")
    req = urllib.request.Request("%s/api/projects/%s/commit-view?repo=%s&sha=%s" % (base, alias, repo, sha))
    try:
        with (opener or urllib.request.urlopen)(req, timeout=timeout) as r:
            body = json.loads(r.read().decode("utf-8") or "{}")
    except urllib.error.HTTPError as e:
        try:
            msg = json.loads(e.read().decode("utf-8")).get("error") or str(e)
        except (ValueError, OSError):
            msg = str(e)
        return {"ok": False, "error": msg[:400]}
    except (OSError, ValueError) as e:
        return {"ok": False, "error": "the Workflow server did not answer: " + str(e)[:200]}
    if not isinstance(body, dict) or "sha" not in body:
        return {"ok": False, "error": "unexpected answer from the Workflow server"}
    body["ok"] = True
    return body


def main(argv):
    cmd = argv[1] if len(argv) > 1 else ""
    if cmd == "_tiocsti":
        try:
            _tiocsti(argv[2], sys.stdin.buffer.read(), float(os.environ.get("RELAY_PATIENCE", "10")))
        except BufferError as e:
            sys.stderr.write(str(e))
            return 3
        return 0
    if cmd == "sessions":
        out = describe()
    elif cmd == "queue":
        s = find_session(int(argv[2]))
        tp = transcript_path(s["sessionId"]) if s else None
        ev = tail_events(tp) if tp else []
        out = {"queue": pending_queue(ev), "turn": current_turn(ev), "status": s.get("status") if s else None}
    elif cmd == "inject":
        out = inject(int(argv[2]), sys.stdin.buffer.read().decode("utf-8"), enter="--no-enter" not in argv)
    elif cmd == "key":
        out = press(int(argv[2]), argv[3])
    elif cmd == "tokens":
        sv = find_session(int(argv[2]))
        tp = transcript_path(sv["sessionId"]) if sv else None
        ev = tail_events(tp, 16_000_000) if tp else []
        out = {"packets": token_packets(ev), "cost": session_cost(ev)}
    elif cmd == "insights":
        import watch
        sv = find_session(int(argv[2]))
        tp = transcript_path(sv["sessionId"]) if sv else None
        out = watch.session_insights(tail_events(tp, 16_000_000)) if tp else {"tools": [], "turns": [], "errors": [], "calls": []}
    elif cmd == "addlogin":
        share = os.path.expanduser("~/.local/share/claude-relay")
        out = add_login(argv[2], os.path.join(share, "vault"), os.path.join(share, "logins"))
    elif cmd == "mcp":
        sv = find_session(int(argv[2]))
        out = mcp_servers(sv.get("cwd") if sv else "") if True else []
    elif cmd == "btw":
        out = btw(int(argv[2]), sys.stdin.buffer.read().decode("utf-8"))
    elif cmd == "state":
        if "--focused" in argv[2:]:      # the app is in front: the daemon reads usage live (relayd.focused), without a burst
            try:
                p = os.path.join(SHARE, "app-focus"); open(p, "a").close(); os.utime(p, None)
            except OSError:
                pass
        out = read_state()
    elif cmd == "codebase":   # every code citation of every system of references with its cited lines, for the Claude codebase tab
        import subprocess
        r = subprocess.run([sys.executable, os.path.expanduser("~/.claude/harness/claude_manage.py"), "citations", "list", "--json"], capture_output=True, text=True, timeout=120, env=dict(os.environ, NO_COLOR="1", CLAUDE_MANAGE_NO_FEED="1"))
        try: out = {"ok": r.returncode == 0, "docs": json.loads(r.stdout or "[]")}
        except ValueError: out = {"ok": False, "error": (r.stdout + r.stderr)[-500:]}
    elif cmd == "commits":   # every held add_commits, for the Claude codebase tab (Commits)
        out = list_commits()
    elif cmd == "commit-decide":   # Approve or Reject one: commit-decide <approval uuid> approved|rejected
        out = decide_commit(argv[2] if len(argv) > 2 else "", argv[3] if len(argv) > 3 else "")
    elif cmd == "commit-view":   # the View button of a commit: commit-view <project alias> <repository> <sha>
        out = view_commit(argv[2] if len(argv) > 2 else "", argv[3] if len(argv) > 3 else "", argv[4] if len(argv) > 4 else "")
    elif cmd == "harness":
        out = harness()
    elif cmd == "exe-path":
        # the app tells the helper where it lives (Windows path on stdin), so `claude-manage grants request` can signal it: ClaudeRelay.exe --event requests
        import subprocess
        win = sys.stdin.read().strip()
        wsl = subprocess.run(["wslpath", "-u", win], capture_output=True, text=True).stdout.strip()
        if wsl and os.path.exists(wsl):
            os.makedirs(SHARE, exist_ok=True); open(os.path.join(SHARE, "exe-path"), "w").write(wsl + "\n"); out = {"ok": True, "path": wsl}
        else:
            out = {"ok": False, "error": "no such file"}
    elif cmd == "manage":
        # the app's pop-up runs ONLY read-only claude-manage commands here; grants, lifts and anything interactive open a terminal instead
        READ = {("hosts", "list"), ("kinds", "list"), ("grants", "list"), ("tty", "list"), ("listeners", "list"), ("listeners", "show"), ("signing", "verify"), ("gemini", "status"),
                ("mcp", "status"), ("mcp", "logs"), ("terminal", "list"), ("terminal", "screen"), ("session", "list"), ("gateway-ops", "status"),
                ("tunnels", "urls"), ("tunnels", "status"), ("logs", "failed"), ("logs", "feed"), ("logs", "mcp"), ("workers", "list"),
                ("applied", "list"), ("messages", "agents")}
        # start-workflow: restarting the local daemons needs no password, so the pop-up may run these sub-commands (and open <project>, a plain name)
        RUN = {("start-workflow", "all"), ("start-workflow", "gcp"), ("start-workflow", "watch"), ("start-workflow", "projects"), ("autogrant", "off")}   # autogrant off only closes the auto-grant window: it never grants anything and needs no password
        a = argv[2:]
        run_ok = len(a) == 2 and (a[0], a[1]) in RUN
        reject = len(a) == 4 and a[0] == "grants" and a[1] == "decide" and a[3] == "rejected"   # a Reject needs no password; a Grant opens a terminal (the sudo password)
        if len(a) < 2 or ((a[0], a[1]) not in READ and not reject and not run_ok) or any(not re.fullmatch(r"[A-Za-z0-9_.@:/=+-]{1,120}", x) for x in a):
            out = {"ok": False, "error": "not a read-only claude-manage command"}
        else:
            import subprocess
            r = subprocess.run([sys.executable, os.path.expanduser("~/.claude/harness/claude_manage.py"), *a], capture_output=True, text=True, timeout=150 if a[0] == "start-workflow" else 60, env=dict(os.environ, NO_COLOR="1"))
            out = {"ok": r.returncode == 0, "text": (r.stdout + r.stderr)[-20000:]}
    elif cmd == "request":
        out = post_request(argv[2], argv[3:])
    elif cmd == "ensure-daemon":
        out = ensure_daemon()
    elif cmd == "account":
        out = account_state()
    elif cmd == "switch":
        import accounts
        home = os.path.expanduser("~")
        share = os.path.join(home, ".local/share/claude-relay")
        try:
            out = dict(ok=True, **accounts.switch(os.path.join(share, "vault"), argv[2], CONFIG, os.path.join(home, ".claude.json"), os.path.join(share, "backups")))
        except (ValueError, OSError) as e:
            out = {"ok": False, "error": str(e)}
    else:
        out = {"ok": False, "error": "unknown command"}
    sys.stdout.write(json.dumps(out))
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
