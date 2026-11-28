"""Watchers for relayd: network latency probes, filtered incidents, per-session insights. Pure functions where possible; files are small and pruned."""
import json, os, socket, ssl, statistics, time, urllib.request

sys_path = os.path.dirname(os.path.abspath(__file__))

# ---------------------------------------------------------------- network latency
# Phases are timed separately (DNS, TCP connect, TLS handshake, time to first byte): a slow total hides which layer is slow.
ENDPOINTS = [("Anthropic API", "api.anthropic.com", 443, "https"), ("claude.ai", "claude.ai", 443, "https"),
             ("Internet baseline", "1.1.1.1", 443, "tcp"), ("Local daemon", "127.0.0.1", 18020, "http")]
STATUS_URL = "https://status.claude.com/api/v2/status.json"   # Atlassian Statuspage convention; parsed defensively


def _ms(t):
    return round((time.perf_counter() - t) * 1000.0, 1)


def probe(host, port, kind, timeout=5.0):
    """One measurement. Never raises; a failure is a row with ok False and the error class."""
    r = {"dns": None, "tcp": None, "tls": None, "ttfb": None, "ok": False, "err": None}
    s = None
    try:
        if host.replace(".", "").isdigit():
            ip = host
        else:
            t = time.perf_counter(); ip = socket.getaddrinfo(host, port, type=socket.SOCK_STREAM)[0][4][0]; r["dns"] = _ms(t)
        t = time.perf_counter(); s = socket.create_connection((ip, port), timeout); r["tcp"] = _ms(t)
        s.settimeout(timeout)
        if kind == "https":
            t = time.perf_counter(); s = ssl.create_default_context().wrap_socket(s, server_hostname=host); r["tls"] = _ms(t)
        if kind in ("https", "http"):
            t = time.perf_counter()
            s.sendall(("HEAD / HTTP/1.1\r\nHost: %s\r\nConnection: close\r\nUser-Agent: claude-relay\r\n\r\n" % host).encode())
            if not s.recv(1):
                raise ConnectionError("empty answer")
            r["ttfb"] = _ms(t)
        r["ok"] = True
    except Exception as e:
        r["err"] = type(e).__name__
    finally:
        try:
            s and s.close()
        except OSError:
            pass
    return r


def pct(vals, q):
    v = sorted(vals)
    if not v:
        return None
    return v[min(len(v) - 1, int(round(q * (len(v) - 1))))]


class NetLog:
    KEEP, MAX_BYTES = 24 * 3600, 1_500_000

    def __init__(self, share, now=time.time):
        self.path, self.now, self.n = os.path.join(share, "netlog.jsonl"), now, 0

    def add(self, rows):
        os.makedirs(os.path.dirname(self.path), exist_ok=True)
        with open(self.path, "a") as f:
            for r in rows:
                f.write(json.dumps(r, separators=(",", ":")) + "\n")
        self.n += len(rows)
        if self.n >= 100:
            self.n = 0
            self.prune()

    def rows(self):
        out = []
        try:
            with open(self.path, "rb") as f:
                for line in f:
                    try:
                        r = json.loads(line)
                        if isinstance(r, dict) and "t" in r and "ep" in r:
                            out.append(r)
                    except ValueError:
                        continue
        except OSError:
            pass
        return out

    def prune(self):
        t = self.now()
        keep = [r for r in self.rows() if r["t"] >= t - self.KEEP]
        while keep and len(keep) * 110 > self.MAX_BYTES:
            keep = keep[len(keep) // 10 + 1:]
        tmp = self.path + ".tmp"
        with open(tmp, "w") as f:
            for r in keep:
                f.write(json.dumps(r, separators=(",", ":")) + "\n")
        os.replace(tmp, self.path)

    def summary(self, hours=3, bucket=120):
        """Per endpoint: last probe, p50/p95 over the last hour, loss over the last 20 probes, and a median-per-bucket series for the graph."""
        t, rows, out = self.now(), self.rows(), {}
        for name in [e[0] for e in ENDPOINTS]:
            mine = [r for r in rows if r["ep"] == name]
            hour = [r for r in mine if r["t"] >= t - 3600 and r.get("ok")]
            last20 = [r for r in mine if r["t"] >= t - 3600][-20:]       # recent probes only: an old row must not dilute the loss figure
            series = {}
            for r in mine:
                if r["t"] >= t - hours * 3600:
                    series.setdefault(int(r["t"] // bucket * bucket), []).append(r)
            pts = []
            for k in sorted(series):
                ok = [x for x in series[k] if x.get("ok")]
                pts.append({"t": k, "tcp": statistics.median([x["tcp"] for x in ok if x.get("tcp") is not None]) if any(x.get("tcp") is not None for x in ok) else None,
                            "ttfb": statistics.median([x["ttfb"] for x in ok if x.get("ttfb") is not None]) if any(x.get("ttfb") is not None for x in ok) else None,
                            "fail": len(series[k]) - len(ok)})
            out[name] = {"last": mine[-1] if mine else None,
                         "tcp_p50": pct([r["tcp"] for r in hour if r.get("tcp") is not None], 0.5), "tcp_p95": pct([r["tcp"] for r in hour if r.get("tcp") is not None], 0.95),
                         "ttfb_p50": pct([r["ttfb"] for r in hour if r.get("ttfb") is not None], 0.5), "ttfb_p95": pct([r["ttfb"] for r in hour if r.get("ttfb") is not None], 0.95),
                         "loss": round(100.0 * sum(1 for r in last20 if not r.get("ok")) / len(last20), 1) if last20 else None, "series": pts}
        return out


def fetch_status(opener=urllib.request.urlopen, url=STATUS_URL, timeout=6):
    try:
        with opener(urllib.request.Request(url, headers={"User-Agent": "claude-relay"}), timeout=timeout) as r:
            d = json.loads(r.read())
        st = d["status"]
        return {"indicator": str(st.get("indicator")), "description": str(st.get("description"))[:120]}
    except Exception:
        return None


# ---------------------------------------------------------------- incidents: only what is worth a notification
SEV = {"info": 0, "warn": 1, "critical": 2}


class Incidents:
    """Rows: {id, t, last_t, sev, kind, title, detail, key, count, notify}. The same key inside its cooldown is one incident whose count grows,
    never a new row; only warn and critical notify; at most MAX_NOTIFY notifications per hour (the rest collapse into one summary row)."""
    KEEP, MAX_ROWS, MAX_NOTIFY = 7 * 86400, 400, 6
    COOLDOWN = {"info": 3600, "warn": 1800, "critical": 600}

    def __init__(self, share, now=time.time):
        self.path, self.now = os.path.join(share, "incidents.json"), now
        self.rows, self.next_id, self.sent = [], 1, []
        try:
            self.rows = json.load(open(self.path))
            self.next_id = max([r["id"] for r in self.rows] + [0]) + 1
        except (OSError, ValueError, KeyError, TypeError):
            self.rows = []

    def raise_(self, sev, kind, title, detail="", key=None, session=None):
        t, key = self.now(), key or kind
        for r in reversed(self.rows):
            if r["key"] == key and t - r["last_t"] < self.COOLDOWN[r["sev"]]:
                r["count"] += 1; r["last_t"] = t
                if SEV[sev] > SEV[r["sev"]]:
                    r["sev"] = sev            # an incident that got worse is upgraded in place
                self.save()
                return r
        self.sent = [x for x in self.sent if x > t - 3600]
        notify = SEV[sev] >= 1
        if notify and len(self.sent) >= self.MAX_NOTIFY:
            notify = False                     # over the hourly budget: still listed, not pushed
        if notify:
            self.sent.append(t)
        row = {"id": self.next_id, "t": t, "last_t": t, "sev": sev, "kind": kind, "title": title, "detail": detail[:300], "key": key, "count": 1, "notify": notify, "session": session}
        self.next_id += 1
        self.rows.append(row)
        self.save()
        return row

    def save(self):
        t = self.now()
        self.rows = [r for r in self.rows if r["last_t"] >= t - self.KEEP][-self.MAX_ROWS:]
        tmp = self.path + ".tmp"
        with open(tmp, "w") as f:
            json.dump(self.rows, f)
        os.replace(tmp, self.path)

    def recent(self, n=60):
        return sorted(self.rows, key=lambda r: -r["last_t"])[:n]


def _ts(e):
    import datetime as dt
    try:
        return dt.datetime.fromisoformat(e["timestamp"].replace("Z", "+00:00")).timestamp()
    except (KeyError, ValueError, AttributeError):
        return None


API_ERR = ("api_error", "api_retry")


def scan_events(events, now, window=600):
    """Strange things in the last `window` seconds of a transcript: API errors/retries, a usage-limit message, a collapsed cache. Returns a list of (sev, kind, title, detail)."""
    out, errs, limit = [], [], None
    for e in events:
        t = _ts(e)
        if t is None or t < now - window:
            continue
        if e.get("type") == "system" and e.get("subtype") in API_ERR:
            errs.append(str(e.get("error") or e.get("content") or "")[:100])
        if e.get("type") == "assistant" and e.get("isApiErrorMessage"):
            txt = json.dumps((e.get("message") or {}).get("content"))[:200]
            if "limit" in txt.lower():
                limit = txt
            else:
                errs.append(txt[:100])
    if limit:
        out.append(("critical", "usage_limit", "A session hit a usage limit", limit))
    if len(errs) >= 3:
        out.append(("warn", "api_errors", "%d API errors or retries in %d min" % (len(errs), window // 60), errs[-1]))
    return out


def cache_collapse(packets):
    """True when the last 4 requests barely read from cache while the 20 before them nearly always did: the prompt prefix changed and every request is paying full price."""
    hits = [p["hit"] for p in packets if p.get("hit") is not None and p["prompt"] > 20000]
    if len(hits) < 24:
        return False
    return statistics.median(hits[-4:]) < 0.2 and statistics.median(hits[-24:-4]) > 0.8


def net_incidents(summary, status):
    out = []
    api, base, loc = summary.get("Anthropic API", {}), summary.get("Internet baseline", {}), summary.get("Local daemon", {})
    if (api.get("loss") or 0) >= 30 and (base.get("loss") or 0) < 30:
        out.append(("critical", "net_api_unreachable", "Anthropic API unreachable from here", "%.0f%% of the last 20 probes failed while the internet baseline is fine" % api["loss"]))
    elif (base.get("loss") or 0) >= 30:
        out.append(("critical", "net_down", "Internet connection is failing", "%.0f%% of baseline probes failed" % base["loss"]))
    a95, b50 = api.get("ttfb_p95"), (base.get("tcp_p50") or 0)
    if a95 and a95 > 3000:
        out.append(("warn", "net_slow_api", "Anthropic API is slow to answer", "p95 time to first byte %.0f ms in the last hour" % a95))
    last = api.get("last") or {}
    if last.get("ok") and b50 and (last.get("tcp") or 0) > max(300, 8 * b50):
        out.append(("warn", "net_latency_spike", "Connection latency spike", "TCP connect %.0f ms vs baseline %.0f ms" % (last["tcp"], b50)))
    if status and status.get("indicator") not in ("none", "None", None):
        out.append(("warn", "status_page", "Claude status page reports a problem", status.get("description", "")))
    ll = loc.get("last") or {}
    if loc.get("last") is not None and not ll.get("ok"):
        out.append(("warn", "local_daemon_down", "claude-in-gcp daemon is not answering", "cloud sessions and chat to them will fail"))
    return out


# ---------------------------------------------------------------- insights for one session (full picture to take control)
def session_insights(events):
    """Tool mix with latency and failures, turn durations, error rows: all read from the transcript tail."""
    calls, tools, turns, errors, done = {}, {}, [], [], []
    for e in events:
        t = _ts(e)
        m = e.get("message") or {}
        c = m.get("content")
        if e.get("type") == "assistant" and isinstance(c, list):
            for b in c:
                if isinstance(b, dict) and b.get("type") == "tool_use":
                    calls[b.get("id")] = (b.get("name"), t)
                    tools.setdefault(b.get("name"), {"n": 0, "lat": [], "err": 0})["n"] += 1
        elif e.get("type") == "user" and isinstance(c, list):
            for b in c:
                if isinstance(b, dict) and b.get("type") == "tool_result" and b.get("tool_use_id") in calls:
                    name, t0 = calls[b["tool_use_id"]]
                    if t and t0 and t >= t0:
                        tools[name]["lat"].append(t - t0)
                    done.append({"t": t0, "name": name, "dur": round(t - t0, 2) if t and t0 and t >= t0 else None, "err": bool(b.get("is_error"))})
                    calls.pop(b["tool_use_id"], None)
                    if b.get("is_error"):
                        tools[name]["err"] += 1
                        errors.append({"t": t, "kind": "tool_error", "text": (name or "") + ": " + str(b.get("content"))[:140]})
        elif e.get("type") == "system" and e.get("subtype") == "turn_duration" and isinstance(e.get("durationMs"), (int, float)):
            turns.append({"t": t, "s": round(e["durationMs"] / 1000.0, 1)})
        elif e.get("type") == "system" and e.get("subtype") in API_ERR:
            errors.append({"t": t, "kind": e.get("subtype"), "text": str(e.get("error") or e.get("content") or "")[:140]})
    rows = [{"name": n, "n": v["n"], "p50": round(statistics.median(v["lat"]), 2) if v["lat"] else None, "p95": round(pct(v["lat"], 0.95), 2) if v["lat"] else None, "err": v["err"]}
            for n, v in tools.items()]
    rows.sort(key=lambda r: -r["n"])
    running = [{"t": t0, "name": n, "dur": None, "err": False, "running": True} for n, t0 in calls.values() if t0]    # called, no result yet: this is what a stuck session looks like
    timeline = sorted(done + running, key=lambda c: c["t"] or 0)[-80:]
    return {"tools": rows[:14], "turns": turns[-40:], "errors": errors[-20:], "calls": timeline}
