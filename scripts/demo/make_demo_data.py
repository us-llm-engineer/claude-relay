#!/usr/bin/env python3
"""Sample data for the app's offline demo mode (`ClaudeRelay.exe --demo-data=DIR`).

It builds `state.json` and `harness.json` the way the background process and `relay.py harness` would, using the repository's own classes
(accounts, usage, watch), so the shapes are the real ones. Every name is an example address or an invented project; every time is relative to now.

    python3 scripts/demo/make_demo_data.py OUTDIR [SCENARIO]

SCENARIO changes only the grant requests of the Harness tab: waiting (default: one request waits), granted or rejected (the same request after the
human decided), autogrant (the one-hour auto-grant window is open and has approved three requests).
"""
import datetime as dt
import json
import math
import os
import random
import sys
import tempfile

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.join(HERE, "..", "..", "relay"))
import accounts, usage, watch  # noqa: E402

NOW = 1_700_000_000.0  # replaced below by the real clock
ISO = lambda t: dt.datetime.fromtimestamp(t, dt.timezone.utc).isoformat().replace("+00:00", "Z")


def state(now, share):
    rnd = random.Random(7)
    ident = {"email": "alex@example.invalid", "name": "Alex", "org": "Example Studio"}
    # three stored accounts: the active one is partway through its 5-hour window
    pool = [
        {"label": "alex@example.invalid", "email": "alex@example.invalid", "created_at": "2025-03-02T09:00:00Z",
         "five_hour": {"pct": 46.0, "resets_at": ISO(now + 2 * 3600 + 14 * 60)}, "weekly": {"pct": 34.0, "resets_at": ISO(now + 3 * 86400 + 5 * 3600)}},
        {"label": "sam@example.invalid", "email": "sam@example.invalid", "created_at": "2025-04-11T09:00:00Z",
         "five_hour": {"pct": 12.0, "resets_at": ISO(now + 4 * 3600 + 40 * 60)}, "weekly": {"pct": 21.0, "resets_at": ISO(now + 4 * 86400)}},
        {"label": "jo@example.invalid", "email": "jo@example.invalid", "created_at": "2025-05-20T09:00:00Z",
         "five_hour": {"pct": 0.0, "resets_at": None}, "weekly": {"pct": 8.0, "resets_at": ISO(now + 5 * 86400)}},
    ]
    # two hours of usage samples, one a minute, climbing from 18 % to 46 % with a steeper last half hour
    samples = []
    for i in range(120, -1, -1):
        t = now - i * 60
        five = 18 + (46 - 18) * (1 - i / 120) ** 1.4 + rnd.uniform(-0.4, 0.4)
        samples.append({"t": t, "k": usage.acct_key(ident["email"]), "five": round(max(0, five), 1), "week": round(31 + 3 * (1 - i / 120), 1)})
    burn = {f: usage.burn_rate(samples, f, now) for f in ("five", "week")}
    # a day of token traffic in 10-minute buckets: quiet at night, two busy stretches
    traj = []
    end = int(now // 600 * 600)
    for k in range(end - 24 * 3600, end + 1, 600):
        h = ((k - end) / 3600 + 24 + 12) % 24
        busy = math.exp(-((h - 10) ** 2) / 6) + 0.8 * math.exp(-((h - 15.5) ** 2) / 4) + 0.5 * math.exp(-((h - 20) ** 2) / 3)
        n = int(busy * rnd.uniform(5, 14))
        traj.append({"t": k, "fresh": int(busy * rnd.uniform(40_000, 90_000)), "out": int(busy * rnd.uniform(6_000, 20_000)), "cr": int(busy * rnd.uniform(400_000, 1_100_000)), "n": n})
    # network probes: every 30 seconds for three hours
    nl = watch.NetLog(share, now=lambda: now)
    rows = []
    for i in range(360, -1, -1):
        t = now - i * 30
        for name, base in (("Anthropic API", 118), ("claude.ai", 96), ("Internet baseline", 14), ("Local daemon", 1.2)):
            spike = 260 if (name == "Anthropic API" and 140 < i < 150) else 0
            ok = not (name == "Anthropic API" and 141 < i < 144)
            rows.append({"t": t, "ep": name, "ok": ok, "dns": round(rnd.uniform(4, 12), 1) if name != "Local daemon" else None,
                         "tcp": round(base * 0.35 + rnd.uniform(0, 8) + spike * 0.3, 1) if ok else None, "tls": round(base * 0.5 + rnd.uniform(0, 10), 1) if ok and name in ("Anthropic API", "claude.ai") else None,
                         "ttfb": round(base + rnd.uniform(0, 40) + spike, 1) if ok else None, "err": None if ok else "timed out"})
    nl.add(rows); nl.n = 0
    inc = watch.Incidents(share, now=lambda: now)
    clock = [now - 5 * 3600]
    inc.now = lambda: clock[0]
    for off, sev, kind, title, detail in (
        (4.6, "warn", "api_errors", "API errors in the active session", "3 api_error events in 10 minutes (overloaded_error)"),
        (3.2, "warn", "net_loss", "Packet loss to the Anthropic API", "2 of the last 20 probes failed; slowest first byte 412 ms"),
        (2.0, "info", "switch", "Switched account", "alex@example.invalid reached 97% of its 5-hour window; now using sam@example.invalid"),
        (0.9, "critical", "usage_limit", "Usage limit reached", "the weekly window of jo@example.invalid is exhausted until Saturday"),
        (0.2, "warn", "cache_collapse", "Cache hit rate collapsed", "cache reads fell from 91% to 12% in 10 minutes in session 4f1c2a90"),
    ):
        clock[0] = now - off * 3600
        inc.raise_(sev, kind, title, detail)
    inc.now = lambda: now
    events = [{"t": now - s, "kind": k, "detail": d} for s, k, d in ((7200, "started", ""), (3300, "switch", "alex -> sam"), (1500, "sample", "usage read"), (900, "net", "probes ok"), (300, "sample", "usage read"))]
    out = {
        "active": ident, "usage": {"five_hour": pool[0]["five_hour"], "weekly": pool[0]["weekly"]}, "error": None, "pool": pool, "missing": [], "dead": [],
        "samples": samples, "burn10": burn, "buckets": usage.burn_buckets(samples, "five", now), "unread": [],
        "daemon": {"pid": 4242, "updatedAt": now, "interval": 60, "auto_switch": True, "cooldown_left": 0, "holding": False, "alive": True, "age": 3},
        "events": events, "logins": {"queue": [], "current": None, "phase": None, "url": ""}, "trajectory": traj,
        "net": {"summary": nl.summary(), "status": {"indicator": "none", "description": "All Systems Operational"}}, "incidents": inc.recent(60), "updatedAt": now,
    }
    out["decision"] = accounts.decide(pool, ident["email"], unlogged=())
    out["wait_estimate"] = accounts.estimate_wait(pool, ident["email"], burn=burn)
    return out


def harness(now, scenario="waiting"):
    ago = lambda s: dt.datetime.fromtimestamp(now - s, dt.timezone.utc).isoformat().replace("+00:00", "Z")
    waiting = {"id": "req-0412", "kind": "host", "value": "docs.example.org", "reason": "to read the vendor's retry guidance for the webhook worker", "class": "access", "session": "4f1c2a90-aaaa-4bbb-8ccc-000000000001", "ts": now - 120}
    earlier = {"id": "req-0411", "kind": "tty", "value": "session 7be0d311", "reason": "to type a reply into a running session", "class": "access", "status": "granted", "ts": now - 900, "session": "7be0d311-aaaa-4bbb-8ccc-000000000002"}
    requests = {"pending": [waiting], "recent": [earlier]}
    autogrant, extra = None, []
    if scenario in ("granted", "rejected"):
        requests = {"pending": [], "recent": [dict(waiting, status=scenario), earlier]}
        if scenario == "granted":
            extra = [{"ts": ago(5), "source": "grants", "result": "ok", "action": "host grant applied:", "message": "docs.example.org"}]
        else:
            extra = [{"ts": ago(5), "source": "grants", "result": "refused", "action": "request rejected:", "message": "docs.example.org"}]
    elif scenario == "autogrant":
        requests = {"pending": [], "recent": [dict(earlier, id="req-0415", kind="host", value="docs.example.org", status="granted", ts=now - 70), dict(earlier, id="req-0414", kind="host", value="status.example.org", status="granted", ts=now - 190), earlier]}
        autogrant = {"until": now + 55 * 60, "count": 3}
        extra = [{"ts": ago(s), "source": "auto-grant", "result": "auto", "action": "AUTO-GRANTED", "message": m} for s, m in ((70, "host docs.example.org"), (190, "host status.example.org"), (260, "terminal typing for session 7be0d311"))]
    feed = [
        {"ts": ago(40), "source": "hook", "result": "ok", "tool": "upsert_node", "message": "mode check passed (execution)"},
        {"ts": ago(95), "source": "grants", "result": "ok", "action": "host grant applied:", "message": "docs.example.org"},
        {"ts": ago(210), "source": "hook", "result": "refused", "tool": "Read", "message": "refused: a registered folder is read through its tool only"},
        {"ts": ago(380), "source": "mcp", "result": "ok", "action": "restart:", "message": "manage_workflow_graph"},
        {"ts": ago(640), "source": "hook", "result": "warn", "tool": "upsert_checklist_item", "message": "read gate: 2 references unread"},
        {"ts": ago(900), "source": "grants", "result": "auto", "action": "auto-granted:", "message": "terminal typing for session 7be0d311"},
        {"ts": ago(1300), "source": "hook", "result": "ok", "tool": "log_attempt", "message": "mode check passed (execution)"},
        {"ts": ago(2100), "source": "mcp", "result": "ok", "action": "restart:", "message": "system-of-references"},
    ]
    feed = sorted(extra + feed, key=lambda f: f["ts"], reverse=True)
    return {
        "tty": [{"session": "4f1c2a90-aaaa-4bbb-8ccc-000000000001", "until": now + 1500, "by": "grant"}, {"session": "7be0d311-aaaa-4bbb-8ccc-000000000002", "until": now - 600, "by": "grant"}],
        "feed": feed[::-1],
        "gemini": {"conversations": [{"conversation": "demo-1", "title": "Ledger rounding rules", "answered": 3, "complete_at": ""}, {"conversation": "demo-2", "title": "Webhook retry policy", "answered": 5, "complete_at": ago(3000)}], "lock": None},
        "mcp": [
            {"server": "manage_workflow", "processes": 1, "changed_after_start": False, "age_s": 5400},
            {"server": "manage_workflow_graph", "processes": 1, "changed_after_start": True, "age_s": 9000},
            {"server": "system-of-references", "processes": 1, "changed_after_start": False, "age_s": 5400},
            {"server": "claude-in-gcp", "processes": 1, "changed_after_start": False, "age_s": 12000},
        ],
        "restarts": [
            {"event": "server", "server": "manage_workflow", "ts": ago(5400), "menu_open": 2, "pick_server": 1, "pick_reconnect": 2, "new_process": 3, "list_back": 1, "prompt": 1},
            {"event": "server", "server": "manage_workflow_graph", "ts": ago(9000), "menu_open": 2, "pick_server": 2, "pick_reconnect": 2, "new_process": 4, "list_back": 1, "prompt": 1},
            {"event": "server", "server": "system-of-references", "ts": ago(5400), "menu_open": 2, "pick_server": 1, "pick_reconnect": 2, "new_process": 2, "list_back": 1, "prompt": 1},
            {"event": "server", "server": "claude-in-gcp", "ts": ago(12000), "menu_open": 3, "pick_server": 2, "pick_reconnect": 3, "new_process": 6, "list_back": 1, "prompt": 2},
        ],
        "requests": requests,
        "autogrant": autogrant,
        "install": {"signed": True, "drift": []},
        "applied": [], "errors": [], "tree": {},
    }


def main():
    out = sys.argv[1] if len(sys.argv) > 1 else "demo-data"
    scenario = sys.argv[2] if len(sys.argv) > 2 else "waiting"
    os.makedirs(out, exist_ok=True)
    now = __import__("time").time()
    with tempfile.TemporaryDirectory() as share:
        json.dump(state(now, share), open(os.path.join(out, "state.json"), "w"))
    json.dump(harness(now, scenario), open(os.path.join(out, "harness.json"), "w"))
    print("wrote", os.listdir(out))


if __name__ == "__main__":
    main()
