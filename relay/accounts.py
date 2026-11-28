"""Account rules for ClaudeRelay. Pure functions plus a small credential vault. No network.

Rule (human 11-11): switch when any window of the active account reaches TRIGGER percent. The next account is chosen by
oldest registration first, then most weekly room, then most 5-hour room. If the active account is nearly out of weekly
room while its 5-hour window is almost empty, the weekly room can never be used for long work: offer to wait or to use another account.
"""
import datetime as dt, json, os, shutil, stat, time

TRIGGER = 97.0       # switch at or above this percent in any window
WEEK_WARN = 95.0     # weekly at or above this with a nearly empty 5-hour window -> wait-or-switch
FIVE_LOW = 10.0      # "nearly empty" 5-hour window
PRE_LOGIN = 90.0     # at or above this, with no stored account to switch to, start the next sign-in early so the swap at TRIGGER is instant


def parse_iso(s):
    if not s:
        return None
    try:
        return dt.datetime.fromisoformat(s.replace("Z", "+00:00"))
    except ValueError:
        return None


def window_pct(win, now):
    """Percent used in a window; a window whose reset time has passed counts as 0 (it has reset)."""
    if not win or win.get("pct") is None:
        return None
    r = parse_iso(win.get("resets_at"))
    if r and r <= now:
        return 0.0
    return float(win["pct"])


def worst(acct, now):
    vals = [v for v in (window_pct(acct.get("five_hour"), now), window_pct(acct.get("weekly"), now)) if v is not None]
    return max(vals) if vals else None


def has_read(acct):
    """True when at least one window was actually read: an account with a read is never 'unknown', whatever its other window says."""
    return any((acct.get(k) or {}).get("pct") is not None for k in ("five_hour", "weekly"))


def room_used(win, now):
    """Percent used for ranking and the trigger: a window that is missing, has no reset time or whose reset has passed is 'anytime' (0% used).
    The 5-hour window only starts at the first message, and a weekly window simply restarts, so neither is ever 'spent' without a read saying so."""
    v = window_pct(win, now)
    return 0.0 if v is None else v


def _rank(acct, now):
    created = parse_iso(acct.get("created_at")) or dt.datetime.max.replace(tzinfo=dt.timezone.utc)
    week, five = room_used(acct.get("weekly"), now), room_used(acct.get("five_hour"), now)
    return (created, -(100 - week), -(100 - five))


def candidates(accounts, current, now, trigger=TRIGGER):
    """Accounts other than the current one that are below the trigger in every known window, best first.
    An account with no readable usage is not a candidate: switching blind could land on a spent account."""
    ok = [a for a in accounts if a["label"] != current and has_read(a) and max(room_used(a.get("five_hour"), now), room_used(a.get("weekly"), now)) < trigger]
    return sorted(ok, key=lambda a: _rank(a, now))


def best(accounts, now=None, trigger=TRIGGER):
    """The account the swap strategy would pick if it chose from scratch: the best-ranked one (oldest account, then most weekly and 5-hour room) among
    those below the trigger in every known window and with a read. The current account competes too; None when every account is spent or unread."""
    now = now or dt.datetime.now(dt.timezone.utc)
    ok = [a for a in accounts if has_read(a) and max(room_used(a.get("five_hour"), now), room_used(a.get("weekly"), now)) < trigger]
    return min(ok, key=lambda a: _rank(a, now)) if ok else None


_FAR = dt.datetime.max.replace(tzinfo=dt.timezone.utc)


def available_at(acct, now, trigger=TRIGGER, forced=()):
    """When this account can be used again. None = anytime (no window blocks it); a datetime = the latest reset among its blocking windows;
    _FAR = blocked by a window whose reset time is unknown. `forced` names windows that are treated as full (the current account's, at the moment its limit hits)."""
    out = None
    for key in ("five_hour", "weekly"):
        win = acct.get(key)
        if key not in forced and room_used(win, now) < trigger:
            continue                                     # not blocking: expired, not started, or has room
        r = parse_iso((win or {}).get("resets_at"))
        r = r if r and r > now else _FAR
        out = r if out is None else max(out, r)
    return out


def _mins_to_full(pct, rate10):
    return None if pct is None or not rate10 or rate10 <= 0 else max(0.0, (100.0 - pct) / rate10 * 10.0)


def estimate_wait(accounts, current, now=None, burn=None, trigger=TRIGGER):
    """If the current account hits its limit, how long until Claude can be used again (soonest over ALL accounts, the current one included)?
    The limit hits at H = the earlier of the current 5-hour mark (its reset) and the moment the burn rate would fill the 5-hour or weekly window
    (`burn` = {"five": pct per 10 min, "week": pct per 10 min}). Each account is usable again at the latest reset among its blocking windows, or
    'anytime'. wait = soonest - H, never negative; anytime -> 0. Pure brute force, no guessing beyond the burn rate."""
    now = now or dt.datetime.now(dt.timezone.utc)
    cur = next((a for a in accounts if a["label"] == current), None)
    if cur is None:
        return None
    burn = burn or {}
    five, week = cur.get("five_hour") or {}, cur.get("weekly") or {}
    cands = []
    mark = parse_iso(five.get("resets_at"))
    if mark and mark > now:
        cands.append((mark, "five_mark"))
    for key, win, label in (("five", five, "burn_five"), ("week", week, "burn_weekly")):
        m = _mins_to_full(room_used(win, now), burn.get(key))
        if m is not None:
            cands.append((now + dt.timedelta(minutes=m), label))
    hit, basis = min(cands) if cands else (now, "now")
    forced = {"five_hour"} if basis in ("five_mark", "burn_five") else {"weekly"} if basis == "burn_weekly" else ()
    rows = []
    for a in accounts:
        if not has_read(a):
            rows.append({"label": a["label"], "at": "unknown"})
            continue
        t = available_at(a, now, trigger, forced if a["label"] == current else ())
        rows.append({"label": a["label"], "at": None if t is None else "unknown" if t == _FAR else t.isoformat()})
    known = [(None if r["at"] is None else parse_iso(r["at"]), r["label"]) for r in rows if r["at"] != "unknown"]
    if not known:
        return {"hit_at": hit.isoformat(), "hit_basis": basis, "soonest": None, "soonest_at": None, "anytime": False, "wait_s": None, "accounts": rows}
    soonest, label = min(known, key=lambda x: (x[0] is not None, x[0] or hit, x[1]))          # an unblocked ('anytime') account beats any dated one
    wait = 0 if soonest is None else max(0, int((soonest - hit).total_seconds()))
    return {"hit_at": hit.isoformat(), "hit_basis": basis, "soonest": label, "soonest_at": soonest.isoformat() if soonest else None,
            "anytime": soonest is None, "wait_s": wait, "accounts": rows}


def decide(accounts, current, now=None, trigger=TRIGGER, unlogged=(), pre_login=PRE_LOGIN):
    """-> {action: stay|switch|wait_or_switch|wait, ...}. `current` is the active account's label.
    No sign-ins: every account that will ever be used is already stored, so `unlogged` is ignored."""
    now = now or dt.datetime.now(dt.timezone.utc)
    cur = next((a for a in accounts if a["label"] == current), None)
    if cur is None:
        return {"action": "stay", "reason": "active account is not in the pool"}
    w = worst(cur, now)
    best = candidates(accounts, current, now, trigger)
    unlogged = [e for e in unlogged if e and e.lower() != str(current).lower()]
    if w is not None and w >= trigger:
        if best:
            return {"action": "switch", "to": best[0]["label"], "reason": "%.1f%% >= %.0f%%" % (w, trigger)}
        resets = [parse_iso(x.get("resets_at")) for a in accounts for x in (a.get("five_hour"), a.get("weekly")) if x]
        resets = [r for r in resets if r and r > now]
        return {"action": "wait", "until": min(resets).isoformat() if resets else None, "reason": "every stored account is at or above %.0f%%" % trigger}
    week, five = window_pct(cur.get("weekly"), now), window_pct(cur.get("five_hour"), now)
    if week is not None and five is not None and week >= WEEK_WARN and five <= FIVE_LOW:
        wk_reset = (cur.get("weekly") or {}).get("resets_at")
        return {"action": "wait_or_switch", "wait": {"label": current, "until": wk_reset},
                "use": best[0]["label"] if best else None,
                "reason": "weekly %.1f%% with 5-hour %.1f%%: what is left cannot carry long work" % (week, five)}
    return {"action": "stay", "reason": "below %.0f%%" % trigger}


# ---------------------------------------------------------------- vault (credential snapshots, 0600)
def _atomic_write(path, text):
    tmp = path + ".tmp%d" % os.getpid()
    fd = os.open(tmp, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o600)
    with os.fdopen(fd, "w") as f:
        f.write(text)
    os.replace(tmp, path)


def _load(path):
    with open(path) as f:
        return json.load(f)


def active_identity(claude_json):
    """{email, uuid, created_at} of the signed-in account (from ~/.claude.json), or None."""
    try:
        oa = _load(claude_json)["oauthAccount"]
    except (OSError, KeyError, ValueError, TypeError):
        return None
    return {"email": oa.get("emailAddress"), "uuid": oa.get("accountUuid"), "created_at": oa.get("accountCreatedAt")}


def capture(vault, config_dir, claude_json):
    """Snapshot the signed-in account into vault/<email>/ (credentials + oauthAccount). Called after every normal /login."""
    creds = _load(os.path.join(config_dir, ".credentials.json"))
    oa = _load(claude_json)["oauthAccount"]
    email = oa["emailAddress"]
    d = os.path.join(vault, email)
    os.makedirs(d, mode=0o700, exist_ok=True)
    _atomic_write(os.path.join(d, "account.json"), json.dumps({"claudeAiOauth": creds["claudeAiOauth"], "oauthAccount": oa}))
    return email


def store_oauth(vault, email, oauth):
    """Replace only claudeAiOauth of a stored account (after a token refresh); the identity part stays. Written whole or not at all."""
    path = os.path.join(vault, email, "account.json")
    snap = _load(path)
    snap["claudeAiOauth"] = oauth
    _atomic_write(path, json.dumps(snap))


def switch(vault, email, config_dir, claude_json, backups):
    """Make `email` the signed-in account: replace only claudeAiOauth and oauthAccount, keep everything else (MCP logins, settings).
    Both files are copied to `backups` first. Refuses an account that is not in the vault."""
    src = os.path.join(vault, email, "account.json")
    if not os.path.isfile(src):
        raise ValueError("account %s is not in the vault" % email)
    snap = _load(src)
    cred_path = os.path.join(config_dir, ".credentials.json")
    creds, cj = _load(cred_path), _load(claude_json)
    os.makedirs(backups, mode=0o700, exist_ok=True)
    stamp = time.strftime("%Y%m%d-%H%M%S")
    for p, n in ((cred_path, "credentials"), (claude_json, "claude-json")):
        b = os.path.join(backups, "%s-%s.bak" % (n, stamp))
        shutil.copyfile(p, b)
        os.chmod(b, stat.S_IRUSR | stat.S_IWUSR)
    creds["claudeAiOauth"] = snap["claudeAiOauth"]
    cj["oauthAccount"] = snap["oauthAccount"]
    _atomic_write(cred_path, json.dumps(creds))
    _atomic_write(claude_json, json.dumps(cj))
    return {"email": email, "backups": backups}
