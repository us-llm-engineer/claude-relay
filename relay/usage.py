"""Usage numbers for ClaudeRelay: fetch (undocumented OAuth endpoint, parsed defensively), a sample log, and burn per 10 minutes."""
import datetime as dt, hashlib, json, os, time, urllib.error, urllib.request

URL = "https://api.anthropic.com/api/oauth/usage"
PROFILE_URL = "https://api.anthropic.com/api/oauth/profile"
BILLING_TTL, BILLING_RETRY = 6 * 3600, 1800   # seconds: a good answer is kept 6 h; a failed one is retried after 30 min
LOG_MIN_GAP = 60  # seconds between logged samples per account


def normalize(raw):
    """-> {five_hour:{pct,resets_at}, weekly:{...}, weekly_opus|weekly_sonnet when present}. Anything odd is dropped, never raised."""
    out = {}
    if not isinstance(raw, dict):
        return out
    for key, name in (("five_hour", "five_hour"), ("seven_day", "weekly"), ("seven_day_opus", "weekly_opus"), ("seven_day_sonnet", "weekly_sonnet")):
        w = raw.get(key)
        if isinstance(w, dict) and isinstance(w.get("utilization"), (int, float)) and not isinstance(w.get("utilization"), bool):
            pct = float(w["utilization"])
            out[name] = {"pct": min(max(pct, 0.0), 100.0), "resets_at": w.get("resets_at") if isinstance(w.get("resets_at"), str) else None}
    return out


def fetch(token, timeout=8, opener=urllib.request.urlopen):
    """{ok, usage} or {ok:false, error}. A bad token, a 429, a timeout or garbage all come back as an error value."""
    req = urllib.request.Request(URL, headers={"Authorization": "Bearer " + token, "anthropic-beta": "oauth-2025-04-20", "User-Agent": "claude-relay/0.1"})
    try:
        with opener(req, timeout=timeout) as r:
            body = r.read()
        u = normalize(json.loads(body))
    except Exception as e:  # network, HTTP error, bad JSON: all the same to the caller
        out = {"ok": False, "error": "%s %s" % (type(e).__name__, getattr(e, "code", ""))}
        try:   # a 429 names how long to wait; the gate honours it instead of guessing
            ra = (getattr(e, "headers", None) or {}).get("Retry-After")
            if ra is not None: out["retry_after"] = max(1.0, float(ra))
        except (TypeError, ValueError):
            pass
        return out
    return {"ok": bool(u), "usage": u} if u else {"ok": False, "error": "no usage windows in the answer"}


TOKEN_URL = "https://platform.claude.com/v1/oauth/token"
CLIENT_ID = "9d1c250a-e61b-44d9-88ed-5944d1962f5e"       # Claude Code's own public OAuth client
SCOPES = "org:create_api_key user:profile user:inference user:sessions:claude_code user:mcp_servers user:file_upload user:plugins"


def refresh(oauth, now=None, timeout=15, opener=urllib.request.urlopen):
    """Trades a stored refresh token for a fresh access token (the same call Claude Code makes). -> {"ok": True, "oauth": new claudeAiOauth dict} or
    {"ok": False, "error": ..., "dead": True when the refresh token itself is no longer accepted (the account must be signed in again)}.
    Tokens are never logged or put in an error text."""
    now = now or time.time()
    rt = oauth.get("refreshToken") if isinstance(oauth, dict) else None
    if not rt:
        return {"ok": False, "error": "no refresh token stored", "dead": True}
    body = json.dumps({"grant_type": "refresh_token", "refresh_token": rt, "client_id": CLIENT_ID,
                       "scope": " ".join(oauth.get("scopes") or SCOPES.split())}).encode()
    req = urllib.request.Request(TOKEN_URL, data=body, method="POST", headers={"Content-Type": "application/json", "User-Agent": "claude-relay/0.1"})
    try:
        with opener(req, timeout=timeout) as r:
            ans = json.loads(r.read())
    except urllib.error.HTTPError as e:
        try:
            err = json.loads(e.read()).get("error")
            err = err.get("type") if isinstance(err, dict) else err
        except Exception:
            err = None
        return {"ok": False, "error": "HTTP %s %s" % (e.code, err or ""), "dead": e.code in (400, 401) and err in ("invalid_grant", "invalid_request", "authentication_error", "invalid_client")}
    except Exception as e:
        return {"ok": False, "error": "%s" % type(e).__name__, "dead": False}          # network trouble is never a reason to forget an account
    if not isinstance(ans, dict) or not ans.get("access_token"):
        return {"ok": False, "error": "no access token in the answer", "dead": False}
    new = dict(oauth, accessToken=ans["access_token"], refreshToken=ans.get("refresh_token") or rt,
               expiresAt=int((now + float(ans.get("expires_in") or 3600)) * 1000))
    if ans.get("scope"):
        new["scopes"] = str(ans["scope"]).split()
    return {"ok": True, "oauth": new}


def read_token(config_dir, now=None):
    """(token, expired) from .credentials.json; (None, False) when there is none. The token is never logged or printed."""
    try:
        o = json.load(open(os.path.join(config_dir, ".credentials.json")))["claudeAiOauth"]
        return o["accessToken"], (o.get("expiresAt") or 0) / 1000.0 < (now or time.time())
    except (OSError, KeyError, ValueError, TypeError):
        return None, False


def acct_key(email):
    return hashlib.sha1((email or "").encode()).hexdigest()[:8]


def log_sample(path, email, usage, now=None, min_gap=LOG_MIN_GAP):
    """Append one sample unless the last one for this account is younger than min_gap. Returns True when written."""
    now = now or time.time()
    k = acct_key(email)
    try:
        with open(path, "rb") as f:
            f.seek(max(0, os.path.getsize(path) - 20000))
            for line in reversed(f.read().splitlines()):
                try:
                    s = json.loads(line)
                except ValueError:
                    continue
                if s.get("k") == k:
                    if now - s["t"] < min_gap:
                        return False
                    break
    except OSError:
        pass
    os.makedirs(os.path.dirname(path), exist_ok=True)
    row = {"t": now, "k": k, "five": usage.get("five_hour", {}).get("pct"), "week": usage.get("weekly", {}).get("pct")}
    with open(path, "a") as f:
        f.write(json.dumps(row) + "\n")
    return True


def read_samples(path, since, key=None):
    out = []
    try:
        with open(path, "rb") as f:
            for line in f:
                try:
                    s = json.loads(line)
                except ValueError:
                    continue  # a half-written last line
                if s.get("t", 0) >= since and (key is None or s.get("k") == key):
                    out.append(s)
    except OSError:
        pass
    return sorted(out, key=lambda s: s["t"])


def burn_buckets(samples, field, now, buckets=12, width=600):
    """Percent points burned in each of the last `buckets` intervals of `width` s, oldest first. A drop (a reset) counts as 0 burn."""
    start = now - buckets * width
    out = [0.0] * buckets
    prev = None
    for s in samples:
        v = s.get(field)
        if v is None:
            continue
        if prev is not None and s["t"] >= start:
            i = min(buckets - 1, int((s["t"] - start) // width))
            out[i] += max(0.0, v - prev[1])
        prev = (s["t"], v)
    return out


def burn_rate(samples, field, now, span=1800):
    """Percent points per 10 minutes over the last `span` s; None with fewer than two usable samples."""
    pts = [(s["t"], s[field]) for s in samples if s.get(field) is not None and s["t"] >= now - span]
    if len(pts) < 2 or pts[-1][0] - pts[0][0] < 60:
        return None
    burned = sum(max(0.0, b[1] - a[1]) for a, b in zip(pts, pts[1:]))
    return burned / ((pts[-1][0] - pts[0][0]) / 600.0)


def minutes_to_full(pct, rate10):
    """Minutes until 100% at the current rate, or None when nothing is burning."""
    if rate10 is None or rate10 <= 0 or pct is None:
        return None
    return max(0.0, (100.0 - pct) / rate10 * 10.0)


def next_billing(start_iso, now=None):
    """The next monthly anniversary (a date, YYYY-MM-DD) of the subscription start, clamped to the month's last day; None when the start is unreadable.
    Stripe bills a monthly plan on that anniversary. It is an estimate: the API does not return the invoice date."""
    import calendar
    try:
        start = dt.datetime.fromisoformat(str(start_iso).replace("Z", "+00:00")).date()
    except (ValueError, TypeError):
        return None
    today = (now if isinstance(now, dt.datetime) else dt.datetime.now(dt.timezone.utc)).date()
    y, m = today.year, today.month
    while True:
        d = dt.date(y, m, min(start.day, calendar.monthrange(y, m)[1]))
        if d > today and d > start:
            return d.isoformat()
        y, m = (y + 1, 1) if m == 12 else (y, m + 1)


def billing_from_profile(profile, now=None):
    """{plan, status, since, next, basis} from an oauth/profile answer, or None. Nothing identifying is kept."""
    org = (profile or {}).get("organization") or {}
    since = org.get("subscription_created_at")
    nxt = next_billing(since, now) if since else None
    if not nxt and not org.get("subscription_status"):
        return None
    return {"plan": org.get("organization_type"), "status": org.get("subscription_status"), "billing_type": org.get("billing_type"), "since": (since or "")[:10] or None, "next": nxt, "basis": "monthly anniversary of the subscription start (estimate)"}


_BILL = {}   # email -> (fetched_at, value-or-None)


def billing_for(email, token, now=None, opener=urllib.request.urlopen, clock=time.time):
    """Cached billing info of one account (see billing_from_profile). The token is never logged. A failure is cached briefly and returns the last good value, if any."""
    t = clock()
    hit = _BILL.get(email)
    if hit and t - hit[0] < (BILLING_TTL if hit[1] else BILLING_RETRY):
        return hit[1]
    req = urllib.request.Request(PROFILE_URL, headers={"Authorization": "Bearer " + token, "anthropic-beta": "oauth-2025-04-20", "User-Agent": "claude-relay/0.1"})
    try:
        with opener(req, timeout=8) as r:
            val = billing_from_profile(json.loads(r.read()), now)
    except Exception:  # network, HTTP error, bad JSON
        val = None
    if val is None and hit and hit[1]:
        val = hit[1]                         # keep showing the last good date
        _BILL[email] = (t - BILLING_TTL + BILLING_RETRY, val)
    else:
        _BILL[email] = (t, val)
    return val
