#!/usr/bin/env python3
"""relayd: the background process behind Claude Relay. Runs in WSL from systemd at distro start-up.

It polls usage, keeps the credential vault current, swaps the signed-in account at the trigger, signs in further accounts when asked, and writes
what it sees to state.json and events.jsonl. The Windows app only reads those files and drops request files into requests/; it never touches credentials.
"""
import fcntl, json, os, re, signal, sys, threading, time

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import accounts, relay, usage, watch

SHARE = os.path.expanduser("~/.local/share/claude-relay")
COOLDOWN = 300           # seconds between automatic swaps
LOGIN_RETRIES = 3     # a failed sign-in is started again three times only, then it ends (4 tries in all)
LOGIN_RETRY = 30      # seconds between two tries of the same sign-in (each try opens a browser window)
LOGIN_NO_RETRY = ("google_password", "account_not_in_browser", "no_browser")   # only the person can fix these

OTHER_TTL = 300          # non-active accounts are re-read at most this often
OTHER_TTL_FOCUS = 150    # ... and this often while the app is in front (one account per pass, so never a burst)
REFRESH_AHEAD = 600      # a stored (not signed-in) account's access token is renewed when less than this is left
REFRESH_RETRY = 1800     # wait this long after a refresh that failed for a network reason
LOGIN_TIMEOUT = 1200     # one automatic sign-in may take this long (two CAPTCHAs are solved by the person during it)


def atomic(path, obj):
    os.makedirs(os.path.dirname(path), exist_ok=True)
    tmp = path + ".tmp%d" % os.getpid()
    with open(tmp, "w") as f:
        json.dump(obj, f)
    os.replace(tmp, path)


class Gate:
    """Keeps the undocumented usage endpoint from rate-limiting us (it answers 429 when polled hard). Good answers are cached on disk, so a restart does not
    re-ask; a call inside the minimum gap gets the cached answer; after a 429 THAT ACCOUNT is not asked again until its Retry-After (or a growing back-off)
    ends, and its last good numbers are served, marked stale.
    the block used to be ONE for all accounts, so a 429 on any account froze every account for up to
    30 minutes, and Retry-After was ignored. Now each account has its own block and back-off, and the gap is shorter while the app is in focus."""
    MIN_GAP, FOCUS_GAP, BACKOFF0, BACKOFF_MAX = 120, 45, 180, 900

    def __init__(self, share, fetch, now=time.time, focused=lambda: False):
        self.path, self.fetch, self.now, self.focused = os.path.join(share, "usage-cache.json"), fetch, now, focused
        self.block_until, self.backoff = {}, {}
        self.log_path = os.path.join(share, "usage-gate.jsonl")
        try:
            self.cache = json.load(open(self.path))
        except (OSError, ValueError):
            self.cache = {}

    def _save(self):
        try:
            atomic(self.path, self.cache)
        except OSError:
            pass

    def _log(self, **kv):
        """One line per real request to the endpoint (/logging-to-improve): who, result, seconds, the wait it asked for, focus. Capped by size."""
        try:
            if os.path.exists(self.log_path) and os.path.getsize(self.log_path) > 1_000_000:
                os.replace(self.log_path, self.log_path + ".1")
            with open(self.log_path, "a") as f:
                f.write(json.dumps(dict(t=round(self.now(), 1), **kv)) + "\n")
        except OSError:
            pass

    def blocked(self, token):
        return self.now() < self.block_until.get(usage.acct_key(token[:40]), 0.0)

    def __call__(self, token, gap=None):
        key, t = usage.acct_key(token[:40]), self.now()
        c = self.cache.get(key)
        gap = gap if gap is not None else (self.FOCUS_GAP if self.focused() else self.MIN_GAP)
        if c and t - c["t"] < gap:
            return c["res"]
        until = self.block_until.get(key, 0.0)
        if t < until:
            return dict(c["res"], stale=round(t - c["t"])) if c else {"ok": False, "error": "rate limited; retrying in %d s" % (until - t)}
        t0 = time.time(); r = self.fetch(token); secs = round(time.time() - t0, 2)
        if r.get("ok"):
            self.cache[key] = {"t": t, "res": r}; self.backoff[key] = self.BACKOFF0; self._save()
            self._log(key=key, ok=True, secs=secs, focused=self.focused())
            return r
        if "429" in str(r.get("error")):
            b = self.backoff.get(key, self.BACKOFF0)
            wait = r.get("retry_after") or b
            self.block_until[key] = t + wait; self.backoff[key] = min(b * 2, self.BACKOFF_MAX)
            self._log(key=key, ok=False, secs=secs, error="429", wait=round(wait), retry_after=r.get("retry_after"), focused=self.focused())
        else:
            self._log(key=key, ok=False, secs=secs, error=str(r.get("error"))[:80], focused=self.focused())
        return dict(c["res"], stale=round(t - c["t"])) if c else r


class TokenLog:
    """Token packets of every live session, kept just long enough to draw the burn trajectory.
    tokens.jsonl: one row per request, kept RAW_KEEP seconds. buckets.json: 10-minute sums, kept BUCKET_KEEP seconds. Both are size-capped."""
    RAW_KEEP, BUCKET_KEEP, BUCKET_S, FINAL_AFTER, RAW_MAX_BYTES = 24 * 3600, 8 * 24 * 3600, 600, 20, 2_000_000

    def __init__(self, share, now=time.time):
        self.raw, self.bk, self.now = os.path.join(share, "tokens.jsonl"), os.path.join(share, "buckets.json"), now
        self.seen = set()
        self.pos, self.pending = {}, {}
        self.buckets = {}
        try:
            self.buckets = {int(k): v for k, v in json.load(open(self.bk)).items()}
        except (OSError, ValueError):
            pass
        for r in self._rows():
            self.seen.add(r["id"])

    def _rows(self):
        try:
            with open(self.raw, "rb") as f:
                for line in f:
                    try:
                        r = json.loads(line)
                        if isinstance(r, dict) and "id" in r and "t" in r:
                            yield r
                    except ValueError:
                        continue          # a half-written or corrupt line is skipped, never fatal
        except OSError:
            return

    def ingest(self, sessions, config=relay.CONFIG):
        """Adds finished packets (not touched for FINAL_AFTER s) that are not logged yet. Returns the number added."""
        new, t = [], self.now()
        for s in sessions:
            sid = s.get("sessionId")
            tp = relay.transcript_path(sid, config) if sid else None
            if not tp:
                continue
            try:
                ev, self.pos[tp] = relay.read_new(tp, self.pos.get(tp))      # only what was appended since the last pass
                fresh = relay.token_packets(ev, limit=400)
            except OSError:
                continue
            for p in fresh:                                               # a packet still streaming waits here until it is finished
                old = self.pending.get(p["id"])
                if old is None or (p.get("last_t") or 0) >= (old.get("last_t") or 0):
                    self.pending[p["id"]] = dict(p, sid=sid)
            packets = [p for p in self.pending.values() if p["sid"] == sid]
            for p in packets:
                if p["id"] in self.seen or not p.get("t") or p["t"] < t - self.RAW_KEEP:
                    self.pending.pop(p["id"], None)
                    continue
                if (p.get("last_t") or p["t"]) > t - self.FINAL_AFTER:
                    continue
                self.pending.pop(p["id"], None)
                self.seen.add(p["id"])
                new.append({"t": round(p["t"], 1), "id": p["id"], "s": sid[:8], "m": (p.get("model") or "")[-24:], "i": p["in"], "o": p["out"], "cr": p["cache_read"], "cw": p["cache_write"], "st": p.get("stop")})
        if new:
            os.makedirs(os.path.dirname(self.raw), exist_ok=True)
            with open(self.raw, "a") as f:
                for r in new:
                    f.write(json.dumps(r, separators=(",", ":")) + "\n")
            for r in new:
                b = self.buckets.setdefault(int(r["t"] // self.BUCKET_S * self.BUCKET_S), {"fresh": 0, "out": 0, "cr": 0, "n": 0})
                b["fresh"] += r["i"] + r["cw"] + r["o"]; b["out"] += r["o"]; b["cr"] += r["cr"]; b["n"] += 1
        self.prune()
        return len(new)

    def prune(self):
        t = self.now()
        try:
            old = os.path.exists(self.raw) and (os.path.getsize(self.raw) > self.RAW_MAX_BYTES or any(r["t"] < t - self.RAW_KEEP for r in list(self._rows())[:1]))
        except OSError:
            old = False
        if old:
            keep = [r for r in self._rows() if r["t"] >= t - self.RAW_KEEP]
            while keep and len(keep) * 120 > self.RAW_MAX_BYTES:       # still too big: drop the oldest first
                keep = keep[len(keep) // 10 + 1:]
            tmp = self.raw + ".tmp"
            with open(tmp, "w") as f:
                for r in keep:
                    f.write(json.dumps(r, separators=(",", ":")) + "\n")
            os.replace(tmp, self.raw)
            self.seen = {r["id"] for r in keep}
        self.buckets = {k: v for k, v in self.buckets.items() if k >= t - self.BUCKET_KEEP}
        atomic(self.bk, {str(k): v for k, v in self.buckets.items()})

    def trajectory(self, hours=24):
        """Points for the graph: every 10-minute bucket of the last `hours`, empty buckets as zeros so the line is honest about quiet periods."""
        t = self.now(); end = int(t // self.BUCKET_S * self.BUCKET_S); start = end - hours * 3600
        return [dict({"t": k}, **self.buckets.get(k, {"fresh": 0, "out": 0, "cr": 0, "n": 0})) for k in range(start, end + 1, self.BUCKET_S)]


class Daemon:
    def __init__(self, share=SHARE, config=relay.CONFIG, claude_json=None, fetcher=None, now=time.time, interval=60, refresher=None):
        self.share, self.config, self.now, self.interval = share, config, now, interval
        self.claude_json = claude_json or os.path.join(os.path.expanduser("~"), ".claude.json")
        self.focus_file = os.path.join(share, "app-focus")   # the app touches it every few seconds while its window is in front
        self.fetch = fetcher or Gate(share, usage.fetch, now, focused=self.focused)
        self.refresher = refresher or usage.refresh
        self.rebalance = False                                                       # set by the app's Sync button: after the reads, move to the best account
        self.refresh_tried, self.dead, self.resync_q, self.unread = {}, set(), set(), set()   # dead: stored accounts whose refresh token was refused (need the browser sign-in again)
        self.vault, self.log = os.path.join(share, "vault"), os.path.join(share, "usage.jsonl")
        self.state_path, self.events_path = os.path.join(share, "state.json"), os.path.join(share, "events.jsonl")
        self.req_dir, self.conf_path = os.path.join(share, "requests"), os.path.join(share, "config.json")
        os.makedirs(self.req_dir, exist_ok=True)
        self.last_switch, self.hold_sig, self.last_sig, self.cache = 0.0, None, None, {}
        self.recheck = threading.Event()
        self.logins = {"queue": [], "current": None, "phase": None}
        self.pool_budget = 1
        self.limit_hit = None
        self.lock = threading.Lock()
        self.tokens = TokenLog(share, now)
        self.inc = watch.Incidents(share, now)
        self.netlog = watch.NetLog(share, now)
        self.status, self.status_at = None, 0.0

    # ---- small things
    def conf(self):
        try:
            return {"auto_switch": True, **json.load(open(self.conf_path))}
        except (OSError, ValueError):
            return {"auto_switch": True}

    def event(self, kind, detail=""):
        row = {"t": self.now(), "kind": kind, "detail": detail}
        try:
            if os.path.exists(self.events_path) and os.path.getsize(self.events_path) > 500_000:
                os.replace(self.events_path, self.events_path + ".old")
            with open(self.events_path, "a") as f:
                f.write(json.dumps(row) + "\n")
        except OSError:
            pass
        return row

    def events_tail(self, n=8):
        try:
            lines = open(self.events_path).read().splitlines()[-n:]
        except OSError:
            return []
        out = []
        for l in lines:
            try:
                out.append(json.loads(l))
            except ValueError:
                pass
        return out

    def focused(self):
        """The person is looking at the app right now."""
        try:
            return self.now() - os.path.getmtime(self.focus_file) < 15
        except OSError:
            return False

    def cached_fetch(self, token):
        t = self.now()
        hit = self.cache.get(token)
        if hit and t - hit[0] < (OTHER_TTL_FOCUS if self.focused() else OTHER_TTL):
            return hit[1]
        if self.pool_budget <= 0 or (hasattr(self.fetch, "blocked") and self.fetch.blocked(token)):
            return hit[1] if hit else {"ok": False, "error": "waiting its turn (one account is read per pass)"}
        self.pool_budget -= 1
        r = self.fetch(token)
        self.cache[token] = (t, r)
        return r

    # ---- actions
    def start_resume(self):
        """Runs the post-switch resume in its own thread (a stub in the test guard: no test types into a terminal by accident)."""
        threading.Thread(target=self.resume_after_switch, daemon=True).start()

    def resume_after_switch(self, inject=None, sleep=time.sleep, wait_s=300, poll_s=3):
        """After a switch: every live local session is checked for its context share. Above relay.COMPACT_AT it gets /compact first and
        the resume prompt once the compaction has finished (or after wait_s); below it, only the resume prompt. Runs in its own thread."""
        inject = inject or relay.inject
        for rec in relay.live_sessions(self.config):
            sid, pid = rec.get("sessionId"), rec.get("pid")
            path = relay.transcript_path(sid, self.config) if sid else None
            if not path or not pid:
                continue
            try:
                events = relay.tail_events(path)
                frac = relay.context_fraction(events)
                if frac is not None and frac >= relay.COMPACT_AT:
                    before = relay.compact_count(events)
                    inject(pid, "/compact")
                    waited = 0
                    while waited < wait_s and relay.compact_count(relay.tail_events(path)) <= before:
                        sleep(poll_s); waited += poll_s
                    self.event("compacted", "%s at %d%% context: compacted before resuming" % (sid[:8], round(frac * 100)))
                r = inject(pid, relay.RESUME_TEXT)
                self.event("resumed", "%s: resume prompt sent%s" % (sid[:8], "" if r.get("ok") else " (%s)" % r.get("error")))
            except Exception as e:
                self.event("resume_error", "%s: %s: %s" % (str(sid)[:8], type(e).__name__, e))

    def do_switch(self, email, why):
        before = accounts.active_identity(self.claude_json)
        try:
            accounts.switch(self.vault, email, self.config, self.claude_json, os.path.join(self.share, "backups"))
        except (ValueError, OSError) as e:
            self.event("switch_failed", "%s: %s" % (email, e))
            return False
        after = accounts.active_identity(self.claude_json)
        if not after or after["email"] != email:
            self.event("switch_failed", "%s: identity did not change" % email)
            return False
        self.last_switch = self.now()
        self.event("switched", "%s -> %s (%s)" % (before and before["email"], email, why))
        self.start_resume()
        return True

    # ---- keeping every stored account's numbers current
    def _stored(self):
        for email in sorted(os.listdir(self.vault)) if os.path.isdir(self.vault) else []:
            try:
                yield email, json.load(open(os.path.join(self.vault, email, "account.json")))
            except (OSError, ValueError):
                continue

    def read_now(self, email):
        """Reads one stored account's 5-hour and weekly numbers right away (no cache) and returns a short text; a logged-in account must never sit without them."""
        snap = dict(self._stored()).get(email)
        tok = ((snap or {}).get("claudeAiOauth") or {}).get("accessToken") or ""
        if tok and hasattr(self.fetch, "blocked") and self.fetch.blocked(tok):
            self.unread.add(email)
            return "NOT READ (this account is rate limited; its turn comes when its wait ends)"
        r = self.fetch(tok, gap=0) if tok and hasattr(self.fetch, "blocked") else self.fetch(tok) if tok else {"ok": False, "error": "no token"}
        if r.get("ok"):
            self.cache[tok] = (self.now(), r)
            u = r["usage"]
            self.unread.discard(email)
            return "5-hour %s%%, weekly %s%%" % ((u.get("five_hour") or {}).get("pct"), (u.get("weekly") or {}).get("pct"))
        self.unread.add(email)
        return "NOT READ (%s)" % r.get("error")

    def refresh_pool(self, force=()):
        """Renews the access token of every stored account that is not the signed-in one (Claude Code renews that itself), so the 5-hour and weekly
        numbers of the whole pool stay readable and the fail-over always has a starting point. A refused refresh token marks the account `dead`:
        the browser sign-in then treats it like a missing account."""
        ident = accounts.active_identity(self.claude_json)
        act, t = (ident["email"].lower() if ident and ident.get("email") else None), self.now()
        for email, snap in self._stored():
            if email.lower() == act:
                continue
            oa = snap.get("claudeAiOauth") or {}
            forced = email in force
            if not forced and ((oa.get("expiresAt") or 0) / 1000.0 - t > REFRESH_AHEAD or email in self.dead or t - self.refresh_tried.get(email, -1e9) < REFRESH_RETRY):
                continue
            self.refresh_tried[email] = t
            r = self.refresher(oa)
            if r.get("ok"):
                try:
                    accounts.store_oauth(self.vault, email, r["oauth"])
                except (OSError, ValueError, KeyError) as e:
                    self.event("refresh_failed", "%s: could not store the new token (%s)" % (email, type(e).__name__))
                    continue
                self.dead.discard(email)
                self.event("token_refreshed", "%s: %s" % (email, self.read_now(email)))
            elif r.get("dead"):
                self.dead.add(email)
                self.event("login_dead", "%s: its stored login was refused (%s); sign-ins are off, so re-add it by hand" % (email, r.get("error")))
            else:
                self.event("refresh_failed", "%s: %s" % (email, r.get("error")))

    def do_resync(self):
        """The app's Reset: for the chosen account(s) forget every cached answer, renew the token, read the 5-hour and weekly numbers again now."""
        q, self.resync_q = self.resync_q, set()
        for email in sorted(q):
            snap = dict(self._stored()).get(email)
            if snap is None:
                self.event("resync_failed", "%s: not in the vault (press Add account; the app asks before the automated sign-in opens)" % email)
                continue
            if email in self.dead or not ((snap.get("claudeAiOauth") or {}).get("refreshToken")):
                self.event("login_needs_permission", "%s has no usable saved login: allow the automated sign-in in the app (Sync account asks you)" % email)
                continue
            tok = (snap.get("claudeAiOauth") or {}).get("accessToken") or ""
            self.cache.pop(tok, None)
            if hasattr(self.fetch, "cache"):
                self.fetch.cache.pop(usage.acct_key(tok[:40]), None)
            self.refresh_pool(force={email})
            snap = dict(self._stored()).get(email) or snap
            tok = (snap.get("claudeAiOauth") or {}).get("accessToken") or ""
            if hasattr(self.fetch, "cache"):
                self.fetch.cache.pop(usage.acct_key(tok[:40]), None)
            r = self.fetch(tok) if tok else {"ok": False, "error": "no token"}
            if r.get("ok"):
                u = r["usage"]
                self.cache[tok] = (self.now(), r)
                self.event("resynced", "%s: 5-hour %s%%, weekly %s%%" % (email, (u.get("five_hour") or {}).get("pct"), (u.get("weekly") or {}).get("pct")))
            else:
                self.event("resync_failed", "%s: %s" % (email, r.get("error")))

    def _phase(self, email, phase, detail=""):
        """What the sign-in in progress is doing right now (shown in the app: 'solve the CAPTCHA in Chrome' is the one that needs the person)."""
        with self.lock:
            self.logins["phase"] = {"email": email, "phase": phase, "detail": str(detail)[:160], "t": self.now()}
        if phase in ("captcha", "retry"):
            self.event("login_" + phase, "%s: %s" % (email, detail))

    def rebalance_now(self, st):
        """The app's Sync: every account was just read again, so choose the best account from scratch and move to it. The current account is the best
        when nothing outranks it, and then nothing is switched. This is the person's own request, so neither the auto-swap switch nor the cooldown applies."""
        def state():
            return relay.account_state(self.config, self.claude_json, self.vault, self.log, fetcher=self.fetch, pool_fetcher=self.cached_fetch, prefer=self.conf().get("prefer") or (), dead=sorted(self.dead))
        cur = (st.get("active") or {}).get("email")
        b = accounts.best(st.get("pool") or [])
        if b is None:
            self.event("sync_kept", "no account is below the trigger; nothing to move to")
            return st
        if str(b["label"]).lower() == str(cur).lower():
            self.event("sync_kept", "%s is the best account; no swap" % cur)
            return st
        self.read_now(b["label"])                                          # the chosen account is read again just now
        st2 = state()
        b2 = accounts.best(st2.get("pool") or [])
        if b2 is None or str(b2["label"]).lower() == str(cur).lower():
            self.event("sync_kept", "%s stays the best account after a fresh read; no swap" % cur)
            return st2
        if self.do_switch(b2["label"], "sync: best account"):
            self.event("sync_switched", "%s -> %s (best account after the sync)" % (cur, b2["label"]))
            return state()
        return st2

    def handle_requests(self):
        for name in sorted(os.listdir(self.req_dir)):
            if name.startswith('.'):
                continue
            p = os.path.join(self.req_dir, name)
            try:
                req = json.load(open(p))
            except (OSError, ValueError):
                req = {}
            try:
                os.remove(p)
            except OSError:
                pass
            kind = req.get("kind")
            if kind == "use" and isinstance(req.get("email"), str):
                self.do_switch(req["email"], "chosen in the app")
            elif kind == "set_auto":
                c = self.conf(); c["auto_switch"] = bool(req.get("value"))
                atomic(self.conf_path, c); self.event("auto_switch", "on" if c["auto_switch"] else "off")
            elif kind == "hold":
                self.hold_sig = self.last_sig; self.event("holding", "waiting chosen; no automatic swap for this situation")
            elif kind == "resync":
                em = req.get("email")
                self.resync_q.update([e for e, _ in self._stored()] if em in (None, "", "all") else [em] if isinstance(em, str) else [])
                self.rebalance = self.rebalance or bool(req.get("rebalance"))
                self.event("resync", "asked for %s" % (em or "all"))
            elif kind in ("add_logins", "add_account"):
                self.add_account(str(req.get("email") or "").strip(), confirmed=req.get("confirmed") is True)
            elif kind == "remove_account":
                self.remove_account(str(req.get("email") or "").strip())
            else:
                self.event("bad_request", name)

    # ---- adding and removing accounts by hand
    def add_account(self, email, confirmed=False):
        """Add an account: with a saved login it is read again at once; without one, the automated browser sign-in (browser_login.authorize) runs in
        its own thread, so the main pass never waits for a person to solve a CAPTCHA. An empty email captures the account Claude Code is signed in with."""
        if not email:
            try:
                em = accounts.capture(self.vault, os.path.dirname(self.config) if os.path.isfile(self.config) else self.config, self.claude_json)
                self.event("account_added", "%s: the signed-in account was stored" % em); self.resync_q.add(em)
            except Exception as e:
                self.event("add_failed", "could not store the signed-in account (%s)" % type(e).__name__)
            return
        if not re.fullmatch(r"[^@\s]+@[^@\s]+\.[^@\s]+", email):
            self.event("add_failed", "%r is not an email address" % email); return
        snap = dict(self._stored()).get(email)
        if snap and ((snap.get("claudeAiOauth") or {}).get("refreshToken")) and email not in self.dead:
            self.event("account_known", "%s already has a saved login: reading its numbers again" % email); self.resync_q.add(email); return
        if not confirmed:
            # the automated sign-in opens ONLY when the person pressed "Add account" or "Sync account" and agreed in the app's
            # permission dialog; the daemon never decides on its own to open it.
            self.event("login_needs_permission", "%s has no usable saved login: press Add account or Sync account in the app and allow the automated sign-in" % email); return
        with self.lock:
            if email in self.logins["queue"] or self.logins["current"] == email:
                self.event("add_queued", "%s is already being signed in" % email); return
            self.logins["queue"].append(email)
        self.event("add_queued", "%s: no saved login, starting the automated sign-in" % email)
        if not getattr(self, "_login_thread", None) or not self._login_thread.is_alive():
            self._login_thread = threading.Thread(target=self._login_worker, daemon=True); self._login_thread.start()

    def _login_worker(self, sleep=time.sleep):
        import browser_login
        while True:
            with self.lock:
                if not self.logins["queue"]:
                    self.logins["current"] = None; return
                email = self.logins["queue"].pop(0); self.logins["current"] = email
            for retried in range(LOGIN_RETRIES + 1):
                try:
                    r = relay.add_login(email, self.vault, os.path.join(self.share, "logins"),
                                        authorizer=lambda url, em: browser_login.authorize(url, em, say=lambda ph, d="": self._phase(em, ph, d)),
                                        status=lambda ph, d="": self._phase(email, ph, d))
                except Exception as e:
                    r = {"ok": False, "error": "%s: %s" % (type(e).__name__, e)}
                if r.get("ok") or r.get("kind") in LOGIN_NO_RETRY or retried == LOGIN_RETRIES:
                    break
                self.event("login_retry", "%s: sign-in failed (%s); retry %d of %d in %d s" % (email, str(r.get("error"))[:110], retried + 1, LOGIN_RETRIES, LOGIN_RETRY))
                sleep(LOGIN_RETRY)
            if r.get("ok"):
                self.dead.discard(email); self.resync_q.add(email); self.event("account_added", "%s: signed in and stored" % email)
            else:
                self.event("login_failed", "%s: %s%s" % (email, str(r.get("error"))[:160], " (gave up after %d retries)" % retried if retried else ""))
            self.recheck.set()

    def remove_account(self, email):
        """Remove a stored account. It is MOVED to vault/.removed/<email>-<time> (not deleted), so a mistake can be undone; the signed-in account cannot be removed."""
        ident = accounts.active_identity(self.claude_json)
        if ident and str(ident.get("email", "")).lower() == email.lower():
            self.event("remove_refused", "%s is the signed-in account; switch to another one first" % email); return
        src = os.path.join(self.vault, email)
        if not email or not os.path.isdir(src) or os.sep in email or email.startswith("."):
            self.event("remove_failed", "%r is not a stored account" % email); return
        dst = os.path.join(self.vault, ".removed", "%s-%d" % (email, int(self.now())))
        os.makedirs(os.path.dirname(dst), mode=0o700, exist_ok=True); os.replace(src, dst)
        self.unread.discard(email); self.dead.discard(email)
        self.event("account_removed", "%s moved to %s" % (email, dst))

    # ---- network probes run in their own thread so a slow endpoint never delays the main pass
    def net_loop(self, stop, every=30):
        while not stop.is_set():
            t = self.now()
            try:
                self.netlog.add([dict(t=t, ep=name, **watch.probe(host, port, kind)) for name, host, port, kind in watch.ENDPOINTS])
                if t - self.status_at > 300:
                    self.status, self.status_at = watch.fetch_status() or self.status, t
            except Exception as e:
                self.event("net_error", "%s: %s" % (type(e).__name__, e))
            stop.wait(every)

    # ---- what is worth a notification
    def evaluate(self, st, sessions):
        inc, t = self.inc, self.now()
        for win, label in (("five_hour", "5-hour"), ("weekly", "Weekly")):
            w = (st.get("usage") or {}).get(win) or {}
            p = w.get("pct")
            if p is None:
                continue
            for level, sev in ((95, "critical"), (90, "warn"), (80, "info")):
                if p >= level:
                    inc.raise_(sev, "usage_%d" % level, "%s usage is at %d%%" % (label, level), "%.0f%% used, resets %s" % (p, w.get("resets_at")), key="usage:%s:%d:%s" % (win, level, w.get("resets_at")))
                    break
        d = st.get("decision") or {}
        if d.get("action") == "wait":
            inc.raise_("warn", "no_account", "Every stored account is at or above 97%", d.get("reason", ""), key="no_account")
        ph = (self.logins.get("phase") or {})
        if ph.get("phase") == "captcha" and t - ph.get("t", 0) < 300:
            inc.raise_("critical", "captcha", "Solve the CAPTCHA in Chrome to finish signing in %s" % ph.get("email"),
                       "The sign-in is waiting for you in the Chrome window (it shows up to twice). It continues by itself afterwards.", key="captcha:%s" % ph.get("email"))
        if d.get("action") == "wait_or_switch":
            inc.raise_("warn", "weekly_nearly_spent", "Weekly room cannot carry long work", d.get("reason", ""), key="weekly_spent")
        for e in self.events_tail(12):
            if e["t"] > t - 120:
                k = e["kind"]
                if k == "switched":
                    inc.raise_("warn", "switched", "Account swapped", e["detail"], key="ev:%s:%s" % (k, e["t"]))
                elif k in ("switch_failed", "login_failed", "tick_error", "token_log_error", "net_error"):
                    inc.raise_("critical" if k == "switch_failed" else "warn", k, k.replace("_", " ").capitalize(), e["detail"], key="ev:%s" % k)
        for s in sessions:
            sid = s.get("sessionId"); tp = relay.transcript_path(sid, self.config) if sid else None
            if not tp:
                continue
            try:
                ev = relay.tail_events(tp)
                name = s.get("name") or sid[:8]
                for sev, kind, title, detail in watch.scan_events(ev, t):
                    inc.raise_(sev, kind, "%s: %s" % (name, title), detail, key="%s:%s" % (kind, sid), session=name)
                    if kind == "usage_limit" and t - self.last_switch > 60:
                        self.limit_hit = t        # a real limit beats any number: the next pass moves away even if the numbers are stale
                if s.get("status") == "busy" and t - os.path.getmtime(tp) > 600:
                    inc.raise_("warn", "stuck", "%s looks stuck" % name, "busy but nothing written to its transcript for %d min" % ((t - os.path.getmtime(tp)) // 60), key="stuck:%s" % sid, session=name)
                if watch.cache_collapse(relay.token_packets(ev, limit=60)):
                    inc.raise_("warn", "cache_collapse", "%s: prompt cache stopped hitting" % name, "the last requests read almost nothing from cache: each one is paying full price", key="cache:%s" % sid, session=name)
            except OSError:
                continue
        for c in relay.cloud_sessions():
            a = c.get("alert") or {}
            if a.get("kind"):
                at = watch._ts({"timestamp": a.get("at")}) if a.get("at") else None
                fresh = at is not None and t - at < 1800               # an alert left on a session hours ago is history, not news
                inc.raise_(("critical" if a["kind"] == "usage_limit" else "warn") if fresh else "info", "cloud_" + a["kind"], "Cloud session %s: %s" % (c.get("title"), a["kind"].replace("_", " ")), str(a.get("message") or a.get("at") or ""), key="cloud:%s:%s:%s" % (c.get("sessionId"), a["kind"], a.get("at")), session=c.get("title"))
        for sev, kind, title, detail in watch.net_incidents(self.netlog.summary(), self.status):
            inc.raise_(sev, kind, title, detail, key=kind)

    # ---- one pass
    def tick(self):
        self.pool_budget = 1            # one real read of a non-active account per pass
        self.handle_requests()
        try:
            self.do_resync()
            self.refresh_pool()
            for e in sorted(self.unread)[:1]:    # one per pass, and never while that account is blocked (read_now checks)
                self.read_now(e)
        except Exception as e:
            self.event("refresh_error", "%s: %s" % (type(e).__name__, e))
        st = relay.account_state(self.config, self.claude_json, self.vault, self.log, fetcher=self.fetch, pool_fetcher=self.cached_fetch, prefer=self.conf().get("prefer") or (), dead=sorted(self.dead))
        if self.rebalance:
            self.rebalance = False
            st = self.rebalance_now(st)
        d = st.get("decision") or {}
        sig = "%s|%s|%s" % (d.get("action"), d.get("to"), d.get("use"))
        if sig != self.last_sig:
            if d.get("action") in ("wait", "wait_or_switch", "switch"):
                self.event(d["action"], d.get("reason", ""))
            self.last_sig = sig
            if self.hold_sig != sig:
                self.hold_sig = None
        if d.get("action") == "switch" and self.conf()["auto_switch"] and self.now() - self.last_switch >= COOLDOWN and self.hold_sig is None:
            self.read_now(d["to"])                                         # the chosen account is read again just now: a cached number must not decide a swap
            st = relay.account_state(self.config, self.claude_json, self.vault, self.log, fetcher=self.fetch, pool_fetcher=self.cached_fetch, prefer=self.conf().get("prefer") or (), dead=sorted(self.dead))
            d = st.get("decision") or {}
            if d.get("action") == "switch" and self.do_switch(d["to"], d.get("reason", "")):
                st = relay.account_state(self.config, self.claude_json, self.vault, self.log, fetcher=self.fetch, pool_fetcher=self.cached_fetch, prefer=self.conf().get("prefer") or (), dead=sorted(self.dead))
        if self.limit_hit and self.conf()["auto_switch"] and self.hold_sig is None:
            # the switch broke because the usage read was stale (rate limited). A session that really hit its limit is proof enough.
            cur = str((st.get("active") or {}).get("email") or "").lower()
            b = accounts.best([a for a in (st.get("pool") or []) if str(a.get("label")).lower() != cur])
            self.limit_hit = None
            if b is None:
                self.event("switch_failed", "a session hit its usage limit, but no other account has room (or none was read)")
            elif self.do_switch(b["label"], "a live session hit its usage limit (the usage numbers may be stale)"):
                st = relay.account_state(self.config, self.claude_json, self.vault, self.log, fetcher=self.fetch, pool_fetcher=self.cached_fetch, prefer=self.conf().get("prefer") or (), dead=sorted(self.dead))
        try:
            self.tokens.ingest(relay.live_sessions(self.config), self.config)
        except Exception as e:
            self.event("token_log_error", "%s: %s" % (type(e).__name__, e))
        try:
            self.evaluate(st, relay.live_sessions(self.config))
        except Exception as e:
            self.event("evaluate_error", "%s: %s" % (type(e).__name__, e))
        with self.lock:
            lg = {"queue": list(self.logins["queue"]), "current": self.logins["current"], "phase": self.logins.get("phase")}
        try:
            lg["url"] = open(os.path.join(self.share, "logins", "current-url.txt")).read().strip() if lg["current"] else ""
        except OSError:
            lg["url"] = ""
        st["unread"] = sorted(self.unread)
        st.update({"daemon": {"pid": os.getpid(), "updatedAt": self.now(), "interval": self.interval, "auto_switch": self.conf()["auto_switch"],
                              "cooldown_left": max(0, round(COOLDOWN - (self.now() - self.last_switch))) if self.last_switch else 0, "holding": self.hold_sig is not None},
                   "events": self.events_tail(), "logins": lg, "trajectory": self.tokens.trajectory(24), "net": {"summary": self.netlog.summary(), "status": self.status}, "incidents": self.inc.recent(60), "updatedAt": self.now()})
        atomic(self.state_path, st)
        return st


def main():
    share = os.environ.get("RELAY_SHARE", SHARE)
    os.makedirs(share, exist_ok=True)
    lk = open(os.path.join(share, "relayd.lock"), "w")
    try:
        fcntl.flock(lk, fcntl.LOCK_EX | fcntl.LOCK_NB)
    except OSError:
        print("relayd is already running")
        return 0
    interval = float(os.environ.get("RELAY_INTERVAL", "60"))
    d = Daemon(share=share, interval=interval)
    stop = threading.Event()
    for sig in (signal.SIGTERM, signal.SIGINT):
        signal.signal(sig, lambda *a: stop.set())
    d.event("started", "pid %d" % os.getpid())
    threading.Thread(target=d.net_loop, args=(stop,), daemon=True).start()
    while not stop.is_set():
        try:
            d.tick()
        except Exception as e:  # one bad pass must never end the daemon
            d.event("tick_error", "%s: %s" % (type(e).__name__, e))
        for _ in range(int((min(interval, 20) if d.focused() else interval) * 5)):   # 0.2 s slices; a 20 s pass while the app is in front (the gate still limits real requests)
            if stop.is_set():
                break
            if [n for n in os.listdir(d.req_dir) if not n.startswith(".")] or d.recheck.is_set():
                d.recheck.clear()
                break
            time.sleep(0.2)
    d.event("stopped", "")
    return 0


if __name__ == "__main__":
    sys.exit(main())
