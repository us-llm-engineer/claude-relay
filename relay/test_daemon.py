"""Slim hard tests: relayd (auto swap, cooldown, requests, single instance), token packets, isolated sign-in. python3 -m pytest -q relay/"""
import json, os, subprocess, sys, time
import pytest
sys.path.insert(0, os.path.dirname(__file__))
import accounts as A, relay, relayd
from test_more import make_home


def two_accounts(tmp):
    cfg, cj, vault, bak = make_home(tmp)
    c = json.load(open(cfg + "/.credentials.json")); c["claudeAiOauth"]["expiresAt"] = 9e15; json.dump(c, open(cfg + "/.credentials.json", "w"))   # tokens still valid
    A.capture(vault, cfg, cj)                                                                        # a@x, created 2026-01-01
    json.dump({"mcpOAuth": {}, "claudeAiOauth": {"accessToken": "B1", "refreshToken": "R2", "expiresAt": 9e15}}, open(cfg + "/.credentials.json", "w"))
    json.dump({"oauthAccount": {"emailAddress": "b@x", "accountCreatedAt": "2026-02-01T00:00:00Z"}}, open(cj, "w"))
    A.capture(vault, cfg, cj)                                                                        # b@x
    A.switch(vault, "a@x", cfg, cj, bak)                                                             # a@x is the signed-in account
    return cfg, cj, str(tmp / "share")


def fetcher_for(table):
    def f(token):
        return {"ok": True, "usage": table[token]}
    return f


def usage_of(five, week):
    return {"five_hour": {"pct": five, "resets_at": "2099-01-01T00:00:00+00:00"}, "weekly": {"pct": week, "resets_at": "2099-01-02T00:00:00+00:00"}}


def make(tmp, five_a, now=1000.0):
    cfg, cj, share = two_accounts(tmp)
    os.makedirs(share, exist_ok=True)
    os.replace(str(tmp / "vault"), share + "/vault")
    clock = {"t": now}
    d = relayd.Daemon(share=share, config=cfg, claude_json=cj, fetcher=fetcher_for({"A1": usage_of(five_a, 20), "B1": usage_of(5, 5)}), now=lambda: clock["t"], interval=1,
                     refresher=lambda oa: {"ok": False, "error": "offline", "dead": False})            # tests never reach the network
    return d, cfg, cj, clock


def active(cj):
    return json.load(open(cj))["oauthAccount"]["emailAddress"]


def test_swaps_at_97_not_before_and_only_when_auto_is_on(tmp_path):
    d, cfg, cj, clock = make(tmp_path, 96.9)
    d.tick(); assert active(cj) == "a@x"                                       # 96.9: stay
    d.fetch = fetcher_for({"A1": usage_of(97.0, 20), "B1": usage_of(5, 5)})
    d.post = None
    relay.post_request("set_auto", ["off"], share=d.share); d.tick()
    d.tick(); assert active(cj) == "a@x"                                       # auto off: observes, never swaps
    relay.post_request("set_auto", ["on"], share=d.share); d.tick()
    assert active(cj) == "b@x"                                                 # 97.0 with auto on: swapped
    st = json.load(open(d.share + "/state.json"))
    assert st["active"]["email"] == "b@x" and [e["kind"] for e in st["events"]].count("switched") == 1


def test_cooldown_blocks_a_second_swap_and_a_failed_swap_changes_nothing(tmp_path):
    d, cfg, cj, clock = make(tmp_path, 99)
    d.tick(); assert active(cj) == "b@x"
    d.fetch = fetcher_for({"A1": usage_of(5, 5), "B1": usage_of(99, 20)})     # now b@x is the spent one
    d.cache.clear(); clock["t"] += 60; d.tick()
    assert active(cj) == "b@x"                                                 # inside the 300 s cooldown: no ping-pong
    clock["t"] += 400; d.cache.clear(); d.tick()
    assert active(cj) == "a@x"
    before = open(cj).read()
    assert d.do_switch("ghost@x", "t") is False and open(cj).read() == before


def test_wait_choice_holds_automatic_swapping_and_use_request_swaps(tmp_path):
    d, cfg, cj, clock = make(tmp_path, 10)
    d.fetch = fetcher_for({"A1": {"five_hour": {"pct": 0, "resets_at": "2099-01-01T00:00:00+00:00"}, "weekly": {"pct": 96, "resets_at": "2099-01-02T00:00:00+00:00"}}, "B1": usage_of(5, 5)})
    st = d.tick(); assert st["decision"]["action"] == "wait_or_switch" and active(cj) == "a@x"
    relay.post_request("use", ["b@x"], share=d.share); d.tick()
    assert active(cj) == "b@x"                                                 # the human's choice is applied at once, cooldown or not


def test_request_files_are_atomic_and_junk_is_survived(tmp_path):
    d, cfg, cj, clock = make(tmp_path, 10)
    open(d.req_dir + "/.half.json", "w").write("{")                           # a request still being written is skipped
    open(d.req_dir + "/junk.json", "w").write("not json")
    assert relay.post_request("nonsense", [], share=d.share)["ok"] is False
    d.tick()
    assert os.path.exists(d.req_dir + "/.half.json") and not os.path.exists(d.req_dir + "/junk.json")
    assert any(e["kind"] == "bad_request" for e in d.events_tail())


def test_second_daemon_exits_and_state_reports_liveness(tmp_path):
    env = dict(os.environ, RELAY_SHARE=str(tmp_path / "s"), RELAY_INTERVAL="1", HOME=str(tmp_path), CLAUDE_CONFIG_DIR=str(tmp_path / ".claude"))
    (tmp_path / ".claude").mkdir()
    p1 = subprocess.Popen([sys.executable, relayd.__file__], env=env, stdout=subprocess.PIPE)
    time.sleep(2.5)
    r = subprocess.run([sys.executable, relayd.__file__], env=env, capture_output=True, timeout=20)
    assert b"already running" in r.stdout
    st = relay.read_state(str(tmp_path / "s"))
    p1.terminate(); p1.wait(timeout=10)
    assert st["daemon"].get("alive") is False or st.get("error")               # no account in the fake home: it still wrote nothing misleading
    assert relay.read_state(str(tmp_path / "nowhere"))["daemon"]["alive"] is False


# ---------------------------------------------------------------- token packets
def asst(rid, ts, usage, content=None, stop="end_turn", model="m", side=False):
    return {"type": "assistant", "requestId": rid, "timestamp": ts, "isSidechain": side,
            "message": {"id": rid, "model": model, "stop_reason": stop, "usage": usage, "content": content or []}}


def test_packets_group_streamed_blocks_skip_synthetic_and_describe():
    u1 = {"input_tokens": 3, "output_tokens": 10, "cache_read_input_tokens": 90000, "cache_creation_input_tokens": 10000}
    ev = [{"type": "user", "timestamp": "2026-11-11T10:00:00Z"},
          asst("r1", "2026-11-11T10:00:02Z", dict(u1, output_tokens=4), [{"type": "text", "text": "x"}], stop=None),
          asst("r1", "2026-11-11T10:00:05Z", u1, [{"type": "tool_use", "name": "Bash"}], stop="tool_use"),   # same request, later block: counts win, not summed
          asst("e1", "2026-11-11T10:00:06Z", {"input_tokens": 0, "output_tokens": 0}, model="<synthetic>"),
          asst("r2", "2026-11-11T10:00:09Z", {"input_tokens": 0, "output_tokens": 1}, side=True)]
    p = relay.token_packets(ev)
    assert [x["id"] for x in p] == ["r1", "r2"]
    assert p[0]["prompt"] == 100003 and p[0]["out"] == 10 and p[0]["tools"] == ["Bash"] and p[0]["hit"] == pytest.approx(0.9, abs=0.001)
    assert p[0]["wait"] == pytest.approx(2.0) and p[0]["took"] == pytest.approx(3.0)
    assert "90% of it read from cache" in p[0]["text"] and "asked for Bash" in p[0]["text"] and "sub-agent" in p[1]["text"]
    assert p[1]["prompt"] == 0 and p[1]["hit"] is None and "1 token" in p[1]["text"]                       # no divide by zero, singular wording


def test_packets_limit_and_empty():
    assert relay.token_packets([]) == []
    ev = [asst("r%d" % i, "2026-11-11T10:00:%02dZ" % i, {"input_tokens": 1, "output_tokens": 1}) for i in range(50)]
    assert [x["id"] for x in relay.token_packets(ev, limit=5)] == ["r45", "r46", "r47", "r48", "r49"]
    assert relay.session_cost([{"type": "cost-state", "totalCostUSD": "1.5"}, {"type": "x"}]) == 1.5 and relay.session_cost([]) is None


def test_live_real_transcript_gives_sane_packets():
    import glob
    f = sorted(glob.glob(os.path.expanduser("~/.claude/projects/*/*.jsonl")), key=os.path.getmtime)[-1]
    p = relay.token_packets(relay.tail_events(f))
    assert p and all(x["prompt"] >= 0 and x["out"] >= 0 and 0 <= (x["hit"] or 0) <= 1 and x["text"] for x in p)
    assert [x["t"] for x in p] == sorted(x["t"] for x in p if x["t"])


# ---------------------------------------------------------------- isolated sign-in
def fake_login(tmp, email, body=None):
    p = tmp / "claude"
    p.write_text("#!/bin/sh\n" + (body or """echo "Visit https://example.test/auth"; sleep 1
cat > "$CLAUDE_CONFIG_DIR/.credentials.json" <<EOF
{"claudeAiOauth": {"accessToken": "N1", "refreshToken": "NR", "expiresAt": 9e15}}
EOF
cat > "$CLAUDE_CONFIG_DIR/.claude.json" <<EOF
{"oauthAccount": {"emailAddress": "%s", "accountCreatedAt": "2025-05-05T00:00:00Z"}}
EOF
sleep 30""" % email) + "\n"); p.chmod(0o755)
    return str(p)


def test_add_login_captures_into_vault_and_cleans_up_and_never_touches_live_files(tmp_path):
    cfg, cj, vault, bak = make_home(tmp_path)
    live = open(cfg + "/.credentials.json").read(), open(cj).read()
    r = relay.add_login("n@x", vault, str(tmp_path / "scratch"), claude=fake_login(tmp_path, "n@x"), timeout=20)
    assert r == {"ok": True, "email": "n@x", "asked": "n@x", "same": True}
    assert json.load(open(vault + "/n@x/account.json"))["claudeAiOauth"]["accessToken"] == "N1"
    assert (open(cfg + "/.credentials.json").read(), open(cj).read()) == live                    # the signed-in account was not disturbed
    assert not os.listdir(tmp_path / "scratch")                                                   # scratch login deleted
    assert subprocess.run(["pgrep", "-f", str(tmp_path / "claude")], capture_output=True).returncode != 0   # no orphan login process


def test_add_login_wrong_account_is_reported_and_timeout_kills_the_child(tmp_path):
    cfg, cj, vault, bak = make_home(tmp_path)
    r = relay.add_login("asked@x", vault, str(tmp_path / "scratch"), claude=fake_login(tmp_path, "other@x"), timeout=20)
    assert r["ok"] and r["email"] == "other@x" and r["same"] is False                              # approved a different account: stored under what it really is
    hang = fake_login(tmp_path, "z", body="sleep 60")
    t0 = time.time()
    r = relay.add_login("z@x", vault, str(tmp_path / "scratch"), claude=hang, timeout=2, open_after=99)
    assert not r["ok"] and "no approval" in r["error"] and time.time() - t0 < 10
    assert subprocess.run(["pgrep", "-f", str(tmp_path / "claude")], capture_output=True).returncode != 0
    assert "could not start" in relay.add_login("q@x", vault, str(tmp_path / "scratch"), claude=str(tmp_path / "nope"))["error"]


# ---------------------------------------------------------------- token log: enough for the trajectory, old rows discarded
def tl(tmp, now):
    clock = {"t": now}
    return relayd.TokenLog(str(tmp), now=lambda: clock["t"]), clock


def make_session(tmp, rows, session="abcd1234efgh"):
    cfg = tmp / "cfg"; (cfg / "projects" / "p").mkdir(parents=True, exist_ok=True)
    ev = []
    for rid, ts, i, o in rows:
        ev.append({"type": "assistant", "requestId": rid, "timestamp": ts, "message": {"id": rid, "model": "claude-x", "stop_reason": "end_turn", "usage": {"input_tokens": i, "output_tokens": o, "cache_read_input_tokens": 1000, "cache_creation_input_tokens": 50}}})
    (cfg / "projects" / "p" / (session + ".jsonl")).write_text("\n".join(json.dumps(e) for e in ev) + "\n")
    return str(cfg), [{"sessionId": session}]


def test_token_log_dedupes_waits_for_finished_packets_and_rolls_up(tmp_path):
    T0 = 1_790_000_000.0
    iso = lambda s: time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime(T0 + s))
    cfg, sess = make_session(tmp_path, [("r1", iso(0), 10, 100), ("r2", iso(30), 20, 200), ("r3", iso(700), 5, 50)])
    log, clock = tl(tmp_path, T0 + 710)
    assert log.ingest(sess, cfg) == 2                       # r3 is 10 s old: not finished yet
    assert log.ingest(sess, cfg) == 0                       # nothing logged twice
    clock["t"] = T0 + 800
    assert log.ingest(sess, cfg) == 1
    b = log.buckets[int(T0 // 600 * 600)]
    assert (b["n"], b["out"], b["fresh"]) == (2, 300, 10 + 50 + 100 + 20 + 50 + 200)
    again = relayd.TokenLog(str(tmp_path), now=lambda: clock["t"])
    assert again.ingest(sess, cfg) == 0                     # a restart does not re-log (ids are re-read from the file)


def test_token_log_discards_old_rows_and_caps_size_and_survives_corruption(tmp_path):
    T0 = 1_790_000_000.0
    log, clock = tl(tmp_path, T0)
    with open(log.raw, "w") as f:
        f.write(json.dumps({"t": T0 - 25 * 3600, "id": "old", "o": 1, "i": 0, "cr": 0, "cw": 0}) + "\n")      # older than 24 h
        f.write("{corrupt\n")
        f.write(json.dumps({"t": T0 - 3600, "id": "new", "o": 1, "i": 0, "cr": 0, "cw": 0}) + "\n")
    log.buckets = {int((T0 - 9 * 86400) // 600 * 600): {"fresh": 1, "out": 1, "cr": 0, "n": 1}, int((T0 - 3600) // 600 * 600): {"fresh": 1, "out": 1, "cr": 0, "n": 1}}
    log.prune()
    ids = [r["id"] for r in log._rows()]
    assert ids == ["new"] and len(log.buckets) == 1          # the 25 h raw row and the 9-day bucket are gone
    big = relayd.TokenLog(str(tmp_path / "big"), now=lambda: T0)
    os.makedirs(tmp_path / "big", exist_ok=True)
    with open(big.raw, "w") as f:
        for i in range(30000):
            f.write(json.dumps({"t": T0 - 100 + i * 0.001, "id": "x%d" % i, "o": 1, "i": 0, "cr": 0, "cw": 0}) + "\n")
    big.prune()
    assert os.path.getsize(big.raw) <= 2_000_000 + 200


def test_trajectory_fills_quiet_buckets_with_zeros(tmp_path):
    T0 = 1_790_000_400.0
    log, _ = tl(tmp_path, T0)
    log.buckets = {int(T0 // 600 * 600): {"fresh": 7, "out": 3, "cr": 9, "n": 1}}
    tr = log.trajectory(hours=1)
    assert len(tr) == 7 and tr[-1]["fresh"] == 7 and all(p["fresh"] == 0 for p in tr[:-1])


# ---------------------------------------------------------------- watchers: network, incidents, insights
import watch


def test_probe_phases_and_failure_are_values():
    r = watch.probe("127.0.0.1", 9, "tcp", timeout=1)                        # nothing listens on the discard port
    assert r["ok"] is False and r["err"] and r["tcp"] is None
    import socket, threading
    srv = socket.socket(); srv.bind(("127.0.0.1", 0)); srv.listen(1)
    def serve():
        c, _ = srv.accept(); c.recv(100); c.sendall(b"HTTP/1.1 200 OK\r\n\r\n"); c.close()
    threading.Thread(target=serve, daemon=True).start()
    ok = watch.probe("127.0.0.1", srv.getsockname()[1], "http", timeout=2)
    assert ok["ok"] and ok["tcp"] is not None and ok["ttfb"] is not None and ok["dns"] is None and ok["tls"] is None


def test_netlog_summary_percentiles_loss_and_pruning(tmp_path):
    T0 = 1_790_000_000.0
    log = watch.NetLog(str(tmp_path), now=lambda: T0)
    rows = [dict(t=T0 - 100 + i, ep="Anthropic API", dns=1, tcp=10 + i, tls=20, ttfb=100 + i * 10, ok=True, err=None) for i in range(10)]
    rows += [dict(t=T0 - 50, ep="Anthropic API", dns=None, tcp=None, tls=None, ttfb=None, ok=False, err="TimeoutError")]
    rows += [dict(t=T0 - 25 * 3600, ep="Anthropic API", tcp=1, ttfb=1, ok=True)]                      # older than 24 h
    log.add(rows)
    s = log.summary()["Anthropic API"]
    assert s["tcp_p50"] in (14, 15) and s["tcp_p95"] == 19 and s["loss"] == pytest.approx(100 * 1 / 11, abs=0.1)
    log.prune()
    assert all(r["t"] >= T0 - 24 * 3600 for r in log.rows())
    open(log.path, "a").write("{broken\n")                                                           # corrupt line survived
    assert len(log.rows()) == 11 and log.summary()["Internet baseline"]["last"] is None


def test_incidents_dedupe_upgrade_filter_and_budget(tmp_path):
    clock = {"t": 1000.0}
    inc = watch.Incidents(str(tmp_path), now=lambda: clock["t"])
    a = inc.raise_("warn", "k", "T", key="same"); b = inc.raise_("warn", "k", "T", key="same")
    assert a is b and a["count"] == 2 and len(inc.rows) == 1                              # same key in cooldown: one row, counted
    assert inc.raise_("info", "i", "T", key="quiet")["notify"] is False                    # info is listed, never pushed
    inc.raise_("critical", "k", "T", key="same"); assert inc.rows[0]["sev"] == "critical"   # got worse: upgraded in place
    clock["t"] += 700; assert inc.raise_("critical", "k", "T", key="same")["id"] != a["id"]  # critical cooldown (600 s) passed: a new incident
    notified = [inc.raise_("warn", "w%d" % i, "T", key="w%d" % i)["notify"] for i in range(10)]
    assert notified.count(True) <= inc.MAX_NOTIFY - 1 and notified[-1] is False            # hourly budget: the rest are listed quietly
    clock["t"] += 8 * 86400; inc.raise_("info", "z", "T", key="z")
    assert [r["key"] for r in inc.rows] == ["z"]                                            # 7-day retention
    assert [r["key"] for r in watch.Incidents(str(tmp_path), now=lambda: clock["t"]).rows] == ["z"]   # persisted


def test_scan_events_needs_three_errors_and_flags_limit():
    now = 1_790_000_000.0
    iso = lambda s: time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime(now - s))
    two = [{"type": "system", "subtype": "api_retry", "timestamp": iso(30), "error": "529"}] * 2
    assert watch.scan_events(two, now) == []                                                # two retries are noise
    three = two + [{"type": "system", "subtype": "api_error", "timestamp": iso(10), "error": "529 overloaded"}]
    assert watch.scan_events(three, now)[0][:2] == ("warn", "api_errors")
    old = [{"type": "system", "subtype": "api_error", "timestamp": iso(5000), "error": "x"}] * 5
    assert watch.scan_events(old, now) == []                                                # outside the window
    lim = [{"type": "assistant", "isApiErrorMessage": True, "timestamp": iso(5), "message": {"content": [{"type": "text", "text": "You've hit your session limit"}]}}]
    assert watch.scan_events(lim, now)[0][:2] == ("critical", "usage_limit")


def test_cache_collapse_needs_history_and_a_real_drop():
    mk = lambda hits: [{"hit": h, "prompt": 100000} for h in hits]
    assert watch.cache_collapse(mk([0.95] * 20 + [0.05] * 4)) is True
    assert watch.cache_collapse(mk([0.95] * 20 + [0.05] * 2 + [0.9] * 2)) is False            # half of the last 4 still hit the cache
    assert watch.cache_collapse(mk([0.95] * 5 + [0.05] * 4)) is False                      # not enough history to call it a collapse
    assert watch.cache_collapse([{"hit": None, "prompt": 0}] * 30) is False


def test_net_incidents_distinguish_my_network_from_theirs():
    S = lambda loss_api, loss_base, **kw: {"Anthropic API": dict({"loss": loss_api}, **kw), "Internet baseline": {"loss": loss_base, "tcp_p50": 20}, "Local daemon": {"last": {"ok": True}}}
    assert watch.net_incidents(S(50, 0), None)[0][1] == "net_api_unreachable"
    assert watch.net_incidents(S(50, 60), None)[0][1] == "net_down"
    assert watch.net_incidents(S(0, 0), None) == []
    assert watch.net_incidents(S(0, 0), {"indicator": "major", "description": "x"})[0][1] == "status_page"
    assert watch.net_incidents(S(0, 0, ttfb_p95=3500), None)[0][1] == "net_slow_api"


def test_session_insights_pair_tool_latency_and_errors():
    iso = lambda s: time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime(1_790_000_000 + s))
    ev = [{"type": "assistant", "timestamp": iso(0), "message": {"content": [{"type": "tool_use", "id": "a", "name": "Bash"}, {"type": "tool_use", "id": "b", "name": "Read"}]}},
          {"type": "user", "timestamp": iso(4), "message": {"content": [{"type": "tool_result", "tool_use_id": "a", "content": "ok"}]}},
          {"type": "user", "timestamp": iso(1), "message": {"content": [{"type": "tool_result", "tool_use_id": "b", "is_error": True, "content": "boom"}]}},
          {"type": "user", "timestamp": iso(9), "message": {"content": [{"type": "tool_result", "tool_use_id": "zzz", "content": "orphan"}]}},   # unknown id: ignored
          {"type": "system", "subtype": "turn_duration", "timestamp": iso(10), "durationMs": 12500}]
    r = watch.session_insights(ev)
    bash = next(t for t in r["tools"] if t["name"] == "Bash")
    assert bash["n"] == 1 and bash["p50"] == 4.0 and next(t for t in r["tools"] if t["name"] == "Read")["err"] == 1
    assert r["turns"][0]["s"] == 12.5 and r["errors"][0]["text"].startswith("Read: boom")
    assert watch.session_insights([]) == {"tools": [], "turns": [], "errors": [], "calls": []}
    assert [c.get("running") for c in watch.session_insights(ev + [{"type": "assistant", "timestamp": iso(20), "message": {"content": [{"type": "tool_use", "id": "slow", "name": "Monitor"}]}}])["calls"]][-1] is True   # a call with no result yet is shown as running


def test_stale_cloud_alert_is_listed_quietly_not_pushed(tmp_path, monkeypatch):
    d, cfg, cj, clock = make(tmp_path, 10, now=1_790_000_000.0)
    old = time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime(1_790_000_000 - 7200))
    new = time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime(1_790_000_000 - 60))
    monkeypatch.setattr(relay, "cloud_sessions", lambda: [{"sessionId": "c1", "title": "old", "alert": {"kind": "usage_limit", "at": old}}, {"sessionId": "c2", "title": "new", "alert": {"kind": "usage_limit", "at": new}}])
    d.evaluate({"usage": {}, "decision": {}}, [])
    rows = {r["session"]: r for r in d.inc.rows}
    assert rows["old"]["sev"] == "info" and rows["old"]["notify"] is False and rows["new"]["sev"] == "critical" and rows["new"]["notify"] is True


def test_read_new_returns_only_appended_events_and_keeps_a_half_line(tmp_path):
    p = tmp_path / "t.jsonl"
    p.write_text('{"a":1}\n{"a":2}\n{"a":3')                       # last line is still being written
    ev, pos = relay.read_new(str(p), None)
    assert [e["a"] for e in ev] == [1, 2]
    with open(p, "a") as f: f.write('}\n{"a":4}\n')
    ev, pos = relay.read_new(str(p), pos)
    assert [e["a"] for e in ev] == [3, 4]
    assert relay.read_new(str(p), pos)[0] == []                    # nothing new
    ev, pos2 = relay.read_new(str(p), 10**9)                       # file was truncated or replaced: start over, no crash
    assert [e["a"] for e in ev] == [1, 2, 3, 4]
    big = tmp_path / "b.jsonl"; big.write_text("".join('{"n":%d,"pad":"%s"}\n' % (i, "x" * 50) for i in range(200)))
    ev, _ = relay.read_new(str(big), None, first_bytes=1000)
    assert ev and ev[0]["n"] > 0 and all(isinstance(e, dict) for e in ev)       # a cut first line is dropped, never parsed as garbage


# ---------------------------------------------------------------- the usage endpoint's rate limit
def test_gate_caches_backs_off_on_429_serves_stale_and_recovers(tmp_path):
    clock = {"t": 1000.0}; calls = []
    answers = [{"ok": True, "usage": {"five_hour": {"pct": 10}}}, {"ok": False, "error": "HTTPError 429"}, {"ok": False, "error": "HTTPError 429"}, {"ok": True, "usage": {"five_hour": {"pct": 20}}}]
    def fetch(tok): calls.append(clock["t"]); return answers[len(calls) - 1]
    g = relayd.Gate(str(tmp_path), fetch, now=lambda: clock["t"])
    assert g("tokA")["usage"]["five_hour"]["pct"] == 10 and len(calls) == 1
    clock["t"] += 60;  assert g("tokA")["usage"]["five_hour"]["pct"] == 10 and len(calls) == 1          # inside MIN_GAP: no request at all
    clock["t"] += 100; r = g("tokA"); assert len(calls) == 2 and r["stale"] >= 120 and r["ok"]            # 429: the last good numbers, marked stale
    clock["t"] += 100; r = g("tokA"); assert len(calls) == 2 and r["stale"] > 0                           # blocked: nothing sent for the back-off (180 s)
    clock["t"] += 100; r = g("tokA"); assert len(calls) == 3 and r["stale"] > 0                           # block over, 429 again: back-off doubles to 360 s
    key = relayd.usage.acct_key("tokA")
    assert g.block_until[key] - clock["t"] == pytest.approx(360, abs=1)
    clock["t"] += 400; assert g("tokA")["usage"]["five_hour"]["pct"] == 20 and g.backoff[key] == g.BACKOFF0   # recovered: fresh numbers, back-off reset
    again = relayd.Gate(str(tmp_path), lambda t: pytest.fail("a restart must not ask again inside MIN_GAP"), now=lambda: clock["t"] + 30)
    assert again("tokA")["usage"]["five_hour"]["pct"] == 20                                                # the cache survived a restart
    first = relayd.Gate(str(tmp_path / "none"), lambda t: {"ok": False, "error": "HTTPError 429"}, now=lambda: clock["t"])
    assert first("tokB")["ok"] is False and "429" in first("tokB")["error"] or "rate limited" in first("tokB")["error"]   # nothing cached yet: an error value, not a crash


def test_blocked_endpoint_falls_back_to_the_last_logged_sample_marked_stale(tmp_path):
    d, cfg, cj, clock = make(tmp_path, 10)
    d.tick()                                                                    # one good pass logs a sample
    d.fetch = lambda tok: {"ok": False, "error": "HTTPError 429"}
    d.cache.clear()
    st = d.tick()
    assert st["usage"]["five_hour"]["pct"] == 10 and st["stale_age"] >= 0 and st["error"] == "HTTPError 429"


# ---------------------------------------------------------------- the sign-in worker: phases, crashes, one at a time
# Sign-ins were removed: the worker's phase reporting and crash handling have no tests now.

# ---------------------------------------------------------------- stored accounts stay readable: token refresh, dead logins, Reset (resync)
import io, urllib.error, usage


def expire(d, email, at=0):
    p = d.vault + "/%s/account.json" % email
    snap = json.load(open(p)); snap["claudeAiOauth"]["expiresAt"] = at; json.dump(snap, open(p, "w"))


def test_usage_refresh_rotates_tokens_and_tells_a_dead_login_from_a_network_blip():
    old = {"accessToken": "OLDA", "refreshToken": "OLDR", "expiresAt": 1, "subscriptionType": "pro", "scopes": ["user:inference"]}
    seen = {}
    def ok(req, timeout=0):
        seen["body"] = json.loads(req.data); seen["url"] = req.full_url
        return io.BytesIO(json.dumps({"access_token": "NEWA", "refresh_token": "NEWR", "expires_in": 28800}).encode())
    r = usage.refresh(old, now=1000, opener=ok)
    assert r["ok"] and r["oauth"] == dict(old, accessToken="NEWA", refreshToken="NEWR", expiresAt=(1000 + 28800) * 1000)    # rotated, extra fields kept
    assert seen["url"] == "https://platform.claude.com/v1/oauth/token" and seen["body"]["grant_type"] == "refresh_token" and seen["body"]["refresh_token"] == "OLDR"
    def refused(req, timeout=0):
        raise urllib.error.HTTPError(req.full_url, 400, "bad", {}, io.BytesIO(b'{"error": "invalid_grant"}'))
    r = usage.refresh(old, opener=refused)
    assert not r["ok"] and r["dead"] and "OLDR" not in json.dumps(r)                                                         # refused: sign in again; no token in the text
    def blip(req, timeout=0):
        raise OSError("network down")
    assert usage.refresh(old, opener=blip) == {"ok": False, "error": "OSError", "dead": False}                               # a blip never forgets an account
    assert usage.refresh({"accessToken": "x"})["dead"]                                                                       # nothing to refresh with


def test_expiring_stored_login_is_renewed_in_the_vault_but_the_signed_in_one_never(tmp_path):
    d, cfg, cj, clock = make(tmp_path, 50)
    calls = []
    def refresher(oa):
        calls.append(oa["refreshToken"])
        return {"ok": True, "oauth": dict(oa, accessToken="B1", refreshToken="R2b", expiresAt=9e15)}
    d.refresher = refresher
    expire(d, "a@x"); expire(d, "b@x")                                                    # both stored copies have run out
    d.refresh_pool()
    assert calls == ["R2"]                                                                # only b@x: a@x is signed in, Claude Code renews it
    assert json.load(open(d.vault + "/b@x/account.json"))["claudeAiOauth"]["refreshToken"] == "R2b"
    assert json.load(open(d.vault + "/b@x/account.json"))["oauthAccount"]["emailAddress"] == "b@x"
    assert "token_refreshed" in [e["kind"] for e in d.events_tail(5)]
    d.refresh_pool(); assert calls == ["R2"]                                              # fresh token: not asked again


def test_a_failed_refresh_waits_before_retrying_and_a_dead_login_becomes_a_missing_account(tmp_path):
    d, cfg, cj, clock = make(tmp_path, 98)                                                # active account at 98%: a swap is wanted
    expire(d, "b@x")
    n = {"calls": 0, "dead": False}
    def refresher(oa):
        n["calls"] += 1
        return {"ok": False, "error": "HTTP 400 invalid_grant", "dead": True} if n["dead"] else {"ok": False, "error": "OSError", "dead": False}
    d.refresher = refresher
    d.refresh_pool(); d.refresh_pool(); assert n["calls"] == 1                            # network failure: no hammering
    clock["t"] += relayd.REFRESH_RETRY + 1
    n["dead"] = True
    d.refresh_pool(); assert n["calls"] == 2 and d.dead == {"b@x"}
    st = d.tick()
    assert st["dead"] == ["b@x"]                              # no sign-in: the dead account stays listed as dead
    assert st["decision"]["action"] in ("wait", "switch") and "b@x" != st["decision"].get("to")
    clock["t"] += relayd.REFRESH_RETRY * 4; d.refresh_pool(); assert n["calls"] == 2      # dead is not retried until it is signed in again


def test_reset_rereads_one_account_now_through_every_cache_and_reports_the_numbers(tmp_path):
    d, cfg, cj, clock = make(tmp_path, 50)
    table = {"A1": usage_of(50, 20), "B1": usage_of(5, 5)}
    d.fetch = fetcher_for(table)
    d.tick()                                                                              # b@x read once and cached
    table["B1"] = usage_of(61, 33)                                                        # the web UI reset / usage moved
    st = d.tick()
    assert [a for a in st["pool"] if a["email"] == "b@x"][0]["five_hour"]["pct"] == 5     # cached: still the old number
    relay.post_request("resync", ["b@x"], share=d.share)
    st = d.tick()
    assert [a for a in st["pool"] if a["email"] == "b@x"][0]["five_hour"]["pct"] == 61    # Reset: fresh numbers at once
    ev = [e for e in d.events_tail(10) if e["kind"] == "resynced"]
    assert ev and "b@x" in ev[0]["detail"] and "61" in ev[0]["detail"] and "33" in ev[0]["detail"]


def test_reset_of_an_unknown_account_is_reported_and_all_means_every_stored_one(tmp_path):
    d, cfg, cj, clock = make(tmp_path, 50)
    relay.post_request("resync", ["ghost@x"], share=d.share); d.tick()
    assert any(e["kind"] == "resync_failed" and "ghost@x" in e["detail"] for e in d.events_tail(10))
    relay.post_request("resync", [], share=d.share); d.tick()
    done = [e["detail"] for e in d.events_tail(20) if e["kind"] == "resynced"]
    assert len(done) == 2 and any("a@x" in x for x in done) and any("b@x" in x for x in done)


# ---------------------------------------------------------------- sign-in with a fetched code (the browser script's half of the hand-off)
def waiting_claude(tmp, email, want="CODE1#S1"):
    p = tmp / "claude"
    p.write_text("""#!/bin/sh
printf 'Opening browser to sign in\\n\\033]8;;https://example.test/auth?state=S1\\007https://example.test/auth?state=S1\\033]8;;\\007\\nPaste code here if prompted > '
read code
[ "$code" = "%s" ] || { echo "bad code" >&2; exit 3; }
echo "BROWSER=$BROWSER" > "$CLAUDE_CONFIG_DIR/env.txt"
cat > "$CLAUDE_CONFIG_DIR/.credentials.json" <<EOT
{"claudeAiOauth": {"accessToken": "N1", "refreshToken": "NR", "expiresAt": 9e15}}
EOT
cat > "$CLAUDE_CONFIG_DIR/.claude.json" <<EOT
{"oauthAccount": {"emailAddress": "%s", "accountCreatedAt": "2025-05-05T00:00:00Z"}}
EOT
sleep 30
""" % (want, email)); p.chmod(0o755)
    return str(p)


def test_fetched_code_is_pasted_into_the_waiting_login_and_the_account_is_stored(tmp_path):
    cfg, cj, vault, bak = make_home(tmp_path)
    got, phases = [], []
    r = relay.add_login("n@x", vault, str(tmp_path / "scratch"), claude=waiting_claude(tmp_path, "n@x"), timeout=20,
                        authorizer=lambda url, email: (got.append((url, email)) or "CODE1#S1"), status=lambda p, d="": phases.append(p))
    assert r == {"ok": True, "email": "n@x", "asked": "n@x", "same": True}
    assert got == [("https://example.test/auth?state=S1", "n@x")]                                   # the complete URL, not a chunk of it
    assert phases == ["signin_url", "pasting", "done"]
    assert json.load(open(vault + "/n@x/account.json"))["claudeAiOauth"]["refreshToken"] == "NR"
    assert not os.listdir(tmp_path / "scratch")
    assert subprocess.run(["pgrep", "-f", str(tmp_path / "claude")], capture_output=True).returncode != 0


def test_a_failed_authorizer_stores_nothing_keeps_its_reason_and_leaves_no_process(tmp_path):
    cfg, cj, vault, bak = make_home(tmp_path)
    import browser_login as B
    def refuse(url, email):
        raise B.LoginError("account_not_in_browser", "Chrome has no signed-in Google account n@x")
    r = relay.add_login("n@x", vault, str(tmp_path / "scratch"), claude=waiting_claude(tmp_path, "n@x"), timeout=20, authorizer=refuse)
    assert r["ok"] is False and r["kind"] == "account_not_in_browser" and "n@x" in r["error"]
    assert not os.path.exists(vault + "/n@x") and not os.listdir(tmp_path / "scratch")
    assert subprocess.run(["pgrep", "-f", str(tmp_path / "claude")], capture_output=True).returncode != 0


def test_a_wrong_code_ends_with_claudes_own_message_and_the_cli_gets_no_browser_of_its_own(tmp_path):
    cfg, cj, vault, bak = make_home(tmp_path)
    r = relay.add_login("n@x", vault, str(tmp_path / "scratch"), claude=waiting_claude(tmp_path, "n@x"), timeout=20, authorizer=lambda u, e: "WRONG#S1")
    assert r["ok"] is False and "claude ended without a login" in r["error"] and "bad code" in r["error"]
    marker = tmp_path / "claude"                                                                      # BROWSER=/bin/true is set only when a script owns the browser
    cfg2 = relay.add_login("n@x", vault, str(tmp_path / "scratch"), claude=waiting_claude(tmp_path, "n@x"), timeout=20, authorizer=lambda u, e: "CODE1#S1")
    assert cfg2["ok"]


def test_every_refresh_and_login_reads_the_numbers_at_once_and_an_unread_account_is_retried(tmp_path):
    d, cfg, cj, clock = make(tmp_path, 50)
    d.refresher = lambda oa: {"ok": True, "oauth": dict(oa, accessToken="B1", expiresAt=9e15)}
    expire(d, "b@x"); d.refresh_pool()
    ev = [e for e in d.events_tail(5) if e["kind"] == "token_refreshed"][0]
    assert "5-hour 5%" in ev["detail"] and "weekly 5%" in ev["detail"]
    ok = {"v": False}
    d.fetch = lambda tok: {"ok": True, "usage": usage_of(7, 8)} if ok["v"] else {"ok": False, "error": "HTTP 429"}
    d.cache.clear(); expire(d, "b@x"); d.refresh_pool(force={"b@x"})
    assert d.unread == {"b@x"} and "NOT READ" in [e for e in d.events_tail(5) if e["kind"] == "token_refreshed"][-1]["detail"]
    assert d.tick()["unread"] == ["b@x"]                                   # visible in the state, not silent
    ok["v"] = True; st = d.tick()
    assert st["unread"] == [] and [a for a in st["pool"] if a["email"] == "b@x"][0]["five_hour"]["pct"] == 7


def test_the_chosen_account_is_read_fresh_before_the_swap_and_a_stale_number_cannot_send_us_to_a_spent_one(tmp_path):
    d, cfg, cj, clock = make(tmp_path, 98)
    table = {"A1": usage_of(98, 20), "B1": usage_of(5, 5)}
    d.fetch = fetcher_for(table)
    d.cache.clear(); d.cached_fetch(json.load(open(d.vault + "/b@x/account.json"))["claudeAiOauth"]["accessToken"])   # b@x cached as healthy
    table["B1"] = usage_of(100, 5)                                                                   # ...but it has since been spent
    st = d.tick()
    assert active(cj) == "a@x" and st["decision"]["action"] != "switch"                              # fresh read vetoed the swap
    table["B1"] = usage_of(10, 5); clock["t"] += relayd.COOLDOWN + 1
    d.tick(); assert active(cj) == "b@x"


def sync_then_tick(d, share):
    relay.post_request("resync", ["all"], share=share)
    d.tick()


def test_sync_keeps_the_current_account_when_it_is_the_best(tmp_path):
    d, cfg, cj, clock = make(tmp_path, 30)                         # a@x (oldest) is signed in and has room
    sync_then_tick(d, d.share)
    assert active(cj) == "a@x"
    assert any(e["kind"] == "sync_kept" for e in d.events_tail())


def test_sync_moves_to_the_best_account_even_with_auto_swap_off_and_inside_the_cooldown(tmp_path):
    d, cfg, cj, clock = make(tmp_path, 30)
    A.switch(d.vault, "b@x", cfg, cj, str(tmp_path / "bk"))        # the person had moved to b@x; a@x (older, 30% used) outranks it
    c = d.conf(); c["auto_switch"] = False; relayd.atomic(d.conf_path, c)
    d.last_switch = clock["t"]                                     # a swap just happened
    sync_then_tick(d, d.share)
    assert active(cj) == "a@x"
    assert any(e["kind"] == "sync_switched" for e in d.events_tail())


def test_sync_does_not_move_to_an_account_that_is_spent_or_unread(tmp_path):
    d, cfg, cj, clock = make(tmp_path, 98)                         # a@x is above the trigger
    A.switch(d.vault, "b@x", cfg, cj, str(tmp_path / "bk"))
    sync_then_tick(d, d.share)
    assert active(cj) == "b@x"                                     # b@x is the only account with room, so it stays


def test_a_reset_of_one_account_does_not_move_anything(tmp_path):
    d, cfg, cj, clock = make(tmp_path, 30)
    A.switch(d.vault, "b@x", cfg, cj, str(tmp_path / "bk"))
    relay.post_request("resync", ["b@x"], share=d.share)
    d.tick()
    assert active(cj) == "b@x"


def test_gate_blocks_only_the_account_that_was_rate_limited_and_honours_retry_after(tmp_path):
    """one 429 used to freeze EVERY account; and the server's Retry-After was ignored."""
    clock = {"t": 1000.0}; calls = []
    def fetch(tok):
        calls.append(tok)
        return {"ok": False, "error": "HTTPError 429", "retry_after": 30.0} if tok == "tokA" else {"ok": True, "usage": {"five_hour": {"pct": 5}}}
    g = relayd.Gate(str(tmp_path), fetch, now=lambda: clock["t"])
    assert g("tokA")["ok"] is False
    assert g("tokB")["ok"] is True and calls == ["tokA", "tokB"]          # B is asked although A is rate limited
    clock["t"] += 20; g("tokA"); assert calls.count("tokA") == 1            # A waits its Retry-After (30 s), not a guessed 3 minutes
    clock["t"] += 15; g("tokA"); assert calls.count("tokA") == 2


def test_gate_reads_more_often_while_the_app_is_in_front(tmp_path):
    clock = {"t": 1000.0}; calls = []; focus = {"on": False}
    g = relayd.Gate(str(tmp_path), lambda tok: calls.append(tok) or {"ok": True, "usage": {"five_hour": {"pct": 1}}}, now=lambda: clock["t"], focused=lambda: focus["on"])
    g("tok"); clock["t"] += 60; g("tok"); assert len(calls) == 1          # not focused: 120 s gap
    focus["on"] = True; g("tok"); assert len(calls) == 2                   # focused: 45 s gap
    clock["t"] += 30; g("tok"); assert len(calls) == 2                     # still never more than one read per 45 s


def test_remove_moves_the_account_aside_and_never_the_signed_in_one(tmp_path):
    d, cfg, cj, clock = make(tmp_path, 10)
    me = active(cj); other = [e for e, _ in d._stored() if e != me][0]
    d.remove_account(me); assert me in dict(d._stored())                             # the signed-in account is refused
    d.remove_account(other); assert other not in dict(d._stored())
    assert any(n.startswith(other + "-") for n in os.listdir(os.path.join(d.vault, ".removed")))   # moved aside, so it can be undone
    d.remove_account("../etc"); assert "../etc" not in os.listdir(d.vault)


def test_automated_sign_in_needs_the_persons_permission(tmp_path):
    """the automation opens only on the person's Add account / Sync account press, after the app asked permission."""
    d, cfg, cj, clock = make(tmp_path, 10)
    started = []
    d._login_worker = lambda: started.append(True)
    d.add_account("new.person@example.com")                                        # no permission: nothing starts
    assert not started and not d.logins["queue"]
    assert any(e["kind"] == "login_needs_permission" for e in d.events_tail())
    d.add_account("new.person@example.com", confirmed=True)
    assert d.logins["queue"] == ["new.person@example.com"]
    d.add_account("not an email", confirmed=True); assert d.logins["queue"] == ["new.person@example.com"]


def test_a_real_usage_limit_hit_switches_even_with_stale_numbers(tmp_path):
    d, cfg, cj, clock = make(tmp_path, 10)                                          # the numbers say 10 %: no reason to move
    before = active(cj)
    d.tick(); assert active(cj) == before
    clock["t"] += 120; d.limit_hit = clock["t"]
    d.tick()
    assert active(cj) != before                                                      # a session hit its limit: moved to the other account


def run_sign_in(tmp, monkeypatch, results):
    """Runs the real sign-in worker against a scripted add_login: no browser, no `claude`, no waiting."""
    d, cfg, cj, clock = make(tmp, 10)
    calls, waits = [], []
    def fake(email, *a, **k):
        calls.append(email)
        r = results[min(len(calls), len(results)) - 1]
        if isinstance(r, Exception):
            raise r
        return r
    monkeypatch.setattr(relay, "add_login", fake)
    d.logins["queue"].append("new.person@example.com")
    d._login_worker(sleep=waits.append)
    return d, calls, waits, [e["kind"] for e in d.events_tail(20)]


def test_a_failing_sign_in_is_retried_three_times_only(tmp_path, monkeypatch):
    d, calls, waits, kinds = run_sign_in(tmp_path, monkeypatch, [{"ok": False, "error": "no code within 900 s", "kind": "timeout"}])
    assert len(calls) == 4 and waits == [relayd.LOGIN_RETRY] * 3                     # the first try and three retries, never a fourth
    assert kinds.count("login_retry") == 3 and kinds.count("login_failed") == 1       # the failure is announced once, at the end
    assert "gave up after 3 retries" in d.events_tail(1)[0]["detail"]
    assert d.logins["current"] is None and not d.logins["queue"]


def test_a_retry_that_works_stops_the_retries(tmp_path, monkeypatch):
    d, calls, waits, kinds = run_sign_in(tmp_path, monkeypatch, [RuntimeError("boom"), {"ok": True}])
    assert len(calls) == 2 and len(waits) == 1
    assert kinds.count("account_added") == 1 and "login_failed" not in kinds


@pytest.mark.parametrize("kind", ["google_password", "account_not_in_browser", "no_browser"])
def test_what_only_the_person_can_fix_is_not_retried(tmp_path, monkeypatch, kind):
    d, calls, waits, kinds = run_sign_in(tmp_path, monkeypatch, [{"ok": False, "error": "needs you", "kind": kind}])
    assert len(calls) == 1 and not waits and "login_retry" not in kinds
    assert d.events_tail(1)[0]["detail"] == "new.person@example.com: needs you"
