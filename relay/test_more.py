"""Slim hard tests, part 2: account rules, vault, usage, local/cloud detection, plus stress and live runs. python3 -m pytest -q relay/"""
import datetime as dt, glob, io, json, os, pty, sys, time, tty, subprocess, stat
import pytest

sys.path.insert(0, os.path.dirname(__file__))
import accounts as A, relay, usage as U
from test_relay import fake_proc, registry

NOW = dt.datetime(2026, 11, 11, 12, 0, tzinfo=dt.timezone.utc)
FUT = "2026-11-11T20:00:00+00:00"


def acct(label, created, five, week, five_reset=FUT, week_reset="2026-11-17T00:00:00+00:00"):
    return {"label": label, "created_at": created, "five_hour": {"pct": five, "resets_at": five_reset}, "weekly": {"pct": week, "resets_at": week_reset}}


# ------------------------------------------------------------ rules: boundaries and order
@pytest.mark.parametrize("pct,action", [(96.99, "stay"), (97.0, "switch"), (97.01, "switch")])
def test_trigger_boundary_on_either_window(pct, action):
    for five, week in ((pct, 20), (20, pct)):
        pool = [acct("a", "2026-01-01T00:00:00Z", five, week), acct("b", "2026-02-01T00:00:00Z", 5, 5)]
        assert A.decide(pool, "a", NOW)["action"] == action


def test_pick_order_oldest_then_weekly_room_then_five_room():
    pool = [acct("cur", "2026-03-01T00:00:00Z", 98, 50),
            acct("young", "2026-02-01T00:00:00Z", 1, 1),
            acct("old_tight", "2025-01-01T00:00:00Z", 1, 80),
            acct("old_roomy", "2025-01-01T00:00:00Z", 1, 20)]       # same age as old_tight: more weekly room wins
    assert A.decide(pool, "cur", NOW)["to"] == "old_roomy"
    pool[3]["weekly"]["pct"] = 80
    pool[3]["five_hour"]["pct"] = 30                                   # same age and weekly: more 5-hour room wins
    assert A.decide(pool, "cur", NOW)["to"] == "old_tight"


def test_spent_unknown_and_reset_windows():
    pool = [acct("cur", "2026-03-01T00:00:00Z", 99, 50),
            acct("spent", "2025-01-01T00:00:00Z", 100, 10),                                   # at its limit: skipped
            {"label": "blind", "created_at": "2025-01-01T00:00:00Z"},                         # no usage known: never chosen blind
            acct("was_spent", "2025-06-01T00:00:00Z", 100, 10, five_reset="2026-11-11T11:00:00+00:00")]  # 5h window already reset
    assert A.decide(pool, "cur", NOW)["to"] == "was_spent"
    assert A.decide(pool[:3], "cur", NOW)["action"] == "wait"                                 # nobody usable: wait for the earliest reset


def test_weekly_warning_needs_both_conditions():
    mk = lambda five, week: [acct("a", "2026-01-01T00:00:00Z", five, week), acct("b", "2026-02-01T00:00:00Z", 5, 60)]
    assert A.decide(mk(0, 95.0), "a", NOW)["action"] == "wait_or_switch"
    d = A.decide(mk(0, 95.0), "a", NOW)
    assert d["wait"]["until"] and d["use"] == "b"
    assert A.decide(mk(0, 94.9), "a", NOW)["action"] == "stay"
    assert A.decide(mk(10.1, 96), "a", NOW)["action"] == "stay"      # 5-hour has room to use: no warning


# ------------------------------------------------------------ vault: live credentials are never damaged
def make_home(tmp):
    cfg = tmp / ".claude"
    cfg.mkdir()
    (cfg / ".credentials.json").write_text(json.dumps({"mcpOAuth": {"x": {"accessToken": "mcp"}}, "claudeAiOauth": {"accessToken": "A1", "refreshToken": "R1", "expiresAt": 1}}))
    (tmp / ".claude.json").write_text(json.dumps({"oauthAccount": {"emailAddress": "a@x", "accountCreatedAt": "2026-01-01T00:00:00Z"}, "other": 1}))
    return str(cfg), str(tmp / ".claude.json"), str(tmp / "vault"), str(tmp / "bak")


def test_capture_then_switch_keeps_mcp_logins_and_backs_up(tmp_path):
    cfg, cj, vault, bak = make_home(tmp_path)
    A.capture(vault, cfg, cj)
    # a second account signs in the normal way
    (tmp_path / ".claude" / ".credentials.json").write_text(json.dumps({"mcpOAuth": {"x": {"accessToken": "mcp2"}}, "claudeAiOauth": {"accessToken": "B1", "refreshToken": "R2", "expiresAt": 1}}))
    (tmp_path / ".claude.json").write_text(json.dumps({"oauthAccount": {"emailAddress": "b@x", "accountCreatedAt": "2026-02-01T00:00:00Z"}, "other": 2}))
    A.capture(vault, cfg, cj)
    A.switch(vault, "a@x", cfg, cj, bak)
    c = json.load(open(cfg + "/.credentials.json"))
    j = json.load(open(cj))
    assert c["claudeAiOauth"]["accessToken"] == "A1" and c["mcpOAuth"]["x"]["accessToken"] == "mcp2"   # only the account part moved
    assert j["oauthAccount"]["emailAddress"] == "a@x" and j["other"] == 2
    assert len(os.listdir(bak)) == 2 and stat.S_IMODE(os.stat(cfg + "/.credentials.json").st_mode) == 0o600
    assert stat.S_IMODE(os.stat(vault + "/a@x/account.json").st_mode) == 0o600


def test_switch_refuses_unknown_account_and_changes_nothing(tmp_path):
    cfg, cj, vault, bak = make_home(tmp_path)
    before = open(cfg + "/.credentials.json").read(), open(cj).read()
    with pytest.raises(ValueError):
        A.switch(vault, "nobody@x", cfg, cj, bak)
    assert (open(cfg + "/.credentials.json").read(), open(cj).read()) == before and not os.path.exists(bak)


# ------------------------------------------------------------ usage: hostile inputs
@pytest.mark.parametrize("raw", [None, [], "x", {}, {"five_hour": None}, {"five_hour": {"utilization": "9"}}, {"five_hour": {"utilization": True}}])
def test_normalize_drops_garbage(raw):
    assert U.normalize(raw) == {}


def test_normalize_clamps_and_keeps_reset():
    n = U.normalize({"five_hour": {"utilization": 130, "resets_at": "t"}, "seven_day": {"utilization": -4, "resets_at": 5}})
    assert n == {"five_hour": {"pct": 100.0, "resets_at": "t"}, "weekly": {"pct": 0.0, "resets_at": None}}


def test_fetch_failures_are_values_not_exceptions():
    def boom(req, timeout): raise TimeoutError()
    assert not U.fetch("t", opener=boom)["ok"]
    class R(io.BytesIO):
        def __enter__(self): return self
        def __exit__(self, *a): pass
    assert not U.fetch("t", opener=lambda req, timeout: R(b"<html>"))["ok"]
    assert not U.fetch("t", opener=lambda req, timeout: R(b"{}"))["ok"]


def test_burn_ignores_reset_drops_and_half_written_log_line(tmp_path):
    p = tmp_path / "u.jsonl"
    rows = [{"t": 1000 + 300 * i, "k": "k", "five": v} for i, v in enumerate([10, 12, 14, 3, 5])]   # drop 14->3 is a reset
    p.write_text("\n".join(json.dumps(r) for r in rows) + '\n{"t": 99')                              # last line cut mid-write
    s = U.read_samples(str(p), 0)
    assert len(s) == 5
    assert U.burn_rate(s, "five", 2200, span=3000) == pytest.approx((2 + 2 + 0 + 2) / (1200 / 600))
    assert sum(U.burn_buckets(s, "five", 2200, buckets=4, width=300)) == 6
    assert U.burn_rate(s[:1], "five", 2200) is None and U.minutes_to_full(50, 0) is None
    assert U.minutes_to_full(50, 5) == 100


def test_log_sample_throttles_per_account(tmp_path):
    p = str(tmp_path / "u.jsonl")
    u = {"five_hour": {"pct": 1}, "weekly": {"pct": 2}}
    assert U.log_sample(p, "a@x", u, now=1000) and not U.log_sample(p, "a@x", u, now=1030)
    assert U.log_sample(p, "b@x", u, now=1030) and U.log_sample(p, "a@x", u, now=1100)


# ------------------------------------------------------------ local vs cloud
def test_where_and_cloud_dedupe(tmp_path, monkeypatch):
    assert relay.where({"entrypoint": "cli", "kind": "interactive", "tty": "/dev/pts/1"}) == "local"
    assert relay.where({"entrypoint": "cli", "kind": "bg", "tty": "/dev/pts/1"}) == "other"
    assert relay.where({"entrypoint": "cli", "kind": "interactive", "tty": None}) == "other"
    assert relay.where({"entrypoint": "sdk-ts"}) == "cloud"
    class R(io.BytesIO):
        def __enter__(self): return self
        def __exit__(self, *a): pass
    assert relay.cloud_sessions(opener=lambda u, timeout: R(b'[{"sessionId":"c1","title":"adjust-coder","model":"opencode-go","state":"idle"},5,{"x":1}]'))[0]["sessionId"] == "c1"
    def down(u, timeout): raise ConnectionRefusedError()
    assert relay.cloud_sessions(opener=down) == []                       # daemon not running: no crash


# ------------------------------------------------------------ stress, on a real pty and through real sudo
needs_sudo = pytest.mark.skipif(subprocess.run(["sudo", "-n", "true"]).returncode != 0, reason="needs passwordless sudo")


def drain(fd, n, limit=8.0):
    buf, end = b"", time.time() + limit
    import select
    while len(buf) < n and time.time() < end:
        if select.select([fd], [], [], 0.2)[0]:
            buf += os.read(fd, 65536)
    return buf


@needs_sudo
def test_stress_rapid_injections_keep_order_and_unicode():
    m, s = pty.openpty(); tty.setraw(s)
    expect = b""
    for i in range(30):
        text = "msg %d é漢🙂" % i
        relay.push(os.ttyname(s), relay.build_payload(text) + b"\r")
        expect += relay.build_payload(text) + b"\r"
    assert drain(s, len(expect)) == expect


@needs_sudo
def test_stress_large_payload_with_a_slow_reader_loses_nothing():
    """The tty queue holds 4095 bytes. A 60 KB prompt into a TUI that reads slowly must arrive whole (found by the first version, which dropped the tail)."""
    import threading
    m, s = pty.openpty(); tty.setraw(s)
    big = relay.build_payload(("x" * 999 + "\n") * 60)
    got = []
    def slow_reader():
        end = time.time() + 40
        buf = b""
        while len(buf) < len(big) and time.time() < end:
            time.sleep(0.05)                                        # a laggy TUI: reads 1 KB every 50 ms
            import select
            if select.select([s], [], [], 0)[0]:
                buf += os.read(s, 1024)
        got.append(buf)
    th = threading.Thread(target=slow_reader); th.start()
    relay.push(os.ttyname(s), big)
    th.join()
    assert got[0] == big


@needs_sudo
def test_stress_a_stuck_tui_gives_an_error_naming_the_bytes_not_silent_loss(monkeypatch):
    monkeypatch.setenv("RELAY_PATIENCE", "1")
    m, s = pty.openpty(); tty.setraw(s)                               # nobody reads this terminal
    with pytest.raises(RuntimeError, match=r"not reading input: \d+ of \d+ bytes"):
        relay.push(os.ttyname(s), b"z" * 9000)


# ------------------------------------------------------------ live: the real machine
def test_live_sessions_listing_is_consistent_and_fast():
    t0 = time.time()
    for _ in range(5):
        rows = relay.describe()
    assert (time.time() - t0) / 5 < 3.0
    for r in rows:
        assert r["where"] in ("local", "cloud", "other")
        assert r["injectable"] == (r["where"] == "local")
        if r["where"] == "local":
            assert r["tty"].startswith("/dev/pts/")
    assert len({(r["where"], r["sessionId"], r["pid"]) for r in rows}) == len(rows)


def test_live_biggest_transcript_reads_fast_and_survives_garbage(tmp_path):
    files = sorted(glob.glob(os.path.expanduser("~/.claude/projects/*/*.jsonl")), key=os.path.getsize, reverse=True)
    assert files
    t0 = time.time()
    ev = relay.tail_events(files[0])
    relay.pending_queue(ev); relay.current_turn(ev)
    assert time.time() - t0 < 3.0 and ev
    p = tmp_path / "bad.jsonl"
    p.write_bytes(b'{"type":"queue-operation","operation":"enqueue","content":"ok"}\n\xff\xfe garbage\n{"type":"queue-op')
    assert [q["text"] for q in relay.pending_queue(relay.tail_events(str(p)))] == ["ok"]


def test_live_usage_endpoint_with_bad_token_is_a_value():
    r = U.fetch("not-a-token", timeout=8)
    assert r["ok"] is False and "error" in r


# ------------------------------------------------------------ /mcp from files and /btw fork
def test_mcp_from_files_scopes_auth_and_no_secrets(tmp_path):
    cfg = tmp_path / ".claude"; cfg.mkdir()
    proj = tmp_path / "proj"; proj.mkdir()
    (tmp_path / ".claude.json").write_text(json.dumps({"mcpServers": {"g": {"command": "/usr/bin/node", "args": ["--key=SECRET"], "env": {"K": "SECRET"}}, "h": {"type": "http", "url": "https://x/y?token=SECRET"}},
                                                      "projects": {str(proj): {"mcpServers": {"loc": {"command": "py"}}}}}))
    (proj / ".mcp.json").write_text(json.dumps({"mcpServers": {"pj": {"url": "https://p"}, "g": {"command": "other"}}}))
    (cfg / "mcp-needs-auth-cache.json").write_text(json.dumps({"h": {"timestamp": 1}}))
    (cfg / ".credentials.json").write_text(json.dumps({"mcpOAuth": {"g|abc": {"accessToken": "SECRET", "expiresAt": 1000, "refreshToken": "SECRET"}}}))
    rows = {r["name"]: r for r in relay.mcp_servers(str(proj), str(cfg), now=5000)}
    assert set(rows) == {"g", "h", "loc", "pj"} and rows["g"]["scope"] == "user" and rows["loc"]["scope"] == "local" and rows["pj"]["scope"] == "project"
    assert rows["h"]["needsAuth"] and not rows["g"]["needsAuth"]
    assert rows["g"]["login"] == {"expired": True, "refreshable": True} and rows["g"]["target"] == "node" and rows["h"]["target"] == "https://x/y"
    assert "SECRET" not in json.dumps(list(rows.values()))
    assert relay.mcp_servers("/nonexistent", str(tmp_path / "nocfg"), claude_json=str(tmp_path / "missing.json")) == []                # missing files are not an error


def fake_claude(tmp_path, body):
    p = tmp_path / "claude"
    p.write_text("#!/bin/sh\n" + body + "\n"); p.chmod(0o755)
    return str(p)


def test_btw_forks_without_persistence_and_returns_the_answer(tmp_path):
    proc = fake_proc(tmp_path, 4242, 777); cfg = registry(tmp_path, 4242, 777, session="sess-1")
    log = tmp_path / "args.txt"
    claude = fake_claude(tmp_path, 'echo "$@" > %s; cat >> %s; echo \'{"result":"the answer","total_cost_usd":0.01}\'' % (log, log))
    r = relay.btw(4242, "what did we decide?", cfg, proc, claude=claude, lock_dir=str(tmp_path / "lk"))
    assert r["ok"] and r["answer"] == "the answer"
    a = log.read_text()
    assert "--resume sess-1" in a and "--fork-session" in a and "--no-session-persistence" in a and "what did we decide?" in a


def test_btw_refuses_a_second_concurrent_ask_and_kills_a_hung_fork(tmp_path):
    import threading
    proc = fake_proc(tmp_path, 4242, 777); cfg = registry(tmp_path, 4242, 777, session="sess-1")
    marker = tmp_path / "alive"
    claude = fake_claude(tmp_path, 'touch %s; sleep 30' % marker)
    res = {}
    t = threading.Thread(target=lambda: res.update(relay.btw(4242, "q", cfg, proc, timeout=3, claude=claude, lock_dir=str(tmp_path / "lk"))))
    t.start()
    for _ in range(50):
        if marker.exists(): break
        time.sleep(0.05)
    second = relay.btw(4242, "q2", cfg, proc, claude=claude, lock_dir=str(tmp_path / "lk"))
    assert not second["ok"] and "already running" in second["error"]
    t.join()
    assert not res["ok"] and "killed" in res["error"]
    assert subprocess.run(["pgrep", "-f", str(tmp_path / "claude")], capture_output=True).returncode != 0     # no orphan left


def test_btw_errors_are_values(tmp_path):
    proc = fake_proc(tmp_path, 4242, 777); cfg = registry(tmp_path, 4242, 777, session="s")
    assert not relay.btw(1, "q", cfg, proc)["ok"] and not relay.btw(4242, "  ", cfg, proc)["ok"]
    bad = fake_claude(tmp_path, 'echo "boom" >&2; exit 1')
    assert "boom" in relay.btw(4242, "q", cfg, proc, claude=bad, lock_dir=str(tmp_path / "lk"))["error"]
    err = fake_claude(tmp_path, 'echo \'{"is_error":true,"result":"Not logged in"}\'')
    assert relay.btw(4242, "q", cfg, proc, claude=err, lock_dir=str(tmp_path / "lk"))["error"] == "Not logged in"


def test_btw_missing_folder_or_missing_claude_binary_is_an_error_value(tmp_path):
    proc = fake_proc(tmp_path, 4242, 777); cfg = registry(tmp_path, 4242, 777, session="s")
    rec = json.load(open(cfg + "/sessions/4242.json")); rec["cwd"] = str(tmp_path / "gone")
    json.dump(rec, open(cfg + "/sessions/4242.json", "w"))
    assert "no longer exists" in relay.btw(4242, "q", cfg, proc, lock_dir=str(tmp_path / "lk"))["error"]
    rec["cwd"] = str(tmp_path); json.dump(rec, open(cfg + "/sessions/4242.json", "w"))
    assert "could not start" in relay.btw(4242, "q", cfg, proc, claude=str(tmp_path / "no-such-claude"), lock_dir=str(tmp_path / "lk"))["error"]


# ---------------------------------------------------------------- expired / unknown windows are "anytime" (human 11-11)
def test_expired_or_missing_windows_count_as_anytime_not_as_spent_or_unknown():
    cur = acct("cur", "2026-03-01T00:00:00Z", 98, 50)
    past = "2026-11-11T11:00:00+00:00"
    pool = [cur,
            acct("five_passed", "2026-01-01T00:00:00Z", 100, 10, five_reset=past),                       # 5-hour limit hit, its time has passed: usable at once
            {"label": "no_five", "created_at": "2026-02-01T00:00:00Z", "weekly": {"pct": 40, "resets_at": FUT}},   # 5-hour window not started yet
            acct("week_restarted", "2026-02-15T00:00:00Z", 5, 100, week_reset=past)]                      # weekly reset passed: starts over
    c = [a["label"] for a in A.candidates(pool, "cur", NOW)]
    assert c == ["five_passed", "no_five", "week_restarted"]
    assert A.decide(pool, "cur", NOW)["to"] == "five_passed"
    pool[1]["five_hour"]["resets_at"] = FUT                                                              # still inside its window at 100%: spent
    assert [a["label"] for a in A.candidates(pool, "cur", NOW)] == ["no_five", "week_restarted"]


def test_an_account_with_no_read_at_all_is_never_chosen_blind():
    pool = [acct("cur", "2026-03-01T00:00:00Z", 98, 50), {"label": "blind", "created_at": "2025-01-01T00:00:00Z"},
            {"label": "empty", "created_at": "2025-01-01T00:00:00Z", "five_hour": {"pct": None, "resets_at": None}, "weekly": {"pct": None, "resets_at": None}}]
    assert A.candidates(pool, "cur", NOW) == [] and A.decide(pool, "cur", NOW)["action"] == "wait"


# ---------------------------------------------------------------- estimated wait: the soonest use-again point after the limit hits
H5 = "2026-11-11T14:00:00+00:00"          # NOW + 2 h: the current 5-hour mark
def est(pool, burn=None, current="cur"):
    return A.estimate_wait(pool, current, NOW, burn)


def test_wait_is_zero_when_any_account_is_anytime():
    pool = [acct("cur", "2026-03-01T00:00:00Z", 90, 50, five_reset=H5),
            {"label": "fresh", "created_at": "2026-01-01T00:00:00Z", "weekly": {"pct": 30, "resets_at": FUT}}]            # 5-hour window not started
    e = est(pool)
    assert e["anytime"] and e["wait_s"] == 0 and e["soonest"] == "fresh" and e["hit_basis"] == "five_mark"


def test_the_current_account_back_at_its_own_five_hour_mark_means_no_wait_when_the_limit_runs_to_the_mark():
    pool = [acct("cur", "2026-03-01T00:00:00Z", 90, 50, five_reset=H5), acct("spent", "2026-01-01T00:00:00Z", 100, 100, five_reset="2026-11-11T18:00:00+00:00", week_reset="2026-11-14T00:00:00+00:00")]
    e = est(pool)
    assert e["wait_s"] == 0 and e["soonest"] == "cur" and e["soonest_at"] == H5            # limit hits at the mark, the mark is also its reset


def test_limit_drained_before_the_mark_waits_from_the_hit_to_the_soonest_return():
    pool = [acct("cur", "2026-03-01T00:00:00Z", 80, 50, five_reset=H5),
            acct("b", "2026-01-01T00:00:00Z", 100, 20, five_reset="2026-11-11T16:30:00+00:00"),         # back 16:30
            acct("c", "2026-01-02T00:00:00Z", 100, 100, five_reset="2026-11-11T13:00:00+00:00", week_reset="2026-11-15T00:00:00+00:00")]  # weekly-spent: back 11-15
    e = est(pool, burn={"five": 10.0, "week": None})                                       # 20 points left at 10/10min -> full in 20 min
    assert e["hit_basis"] == "burn_five" and e["hit_at"].startswith("2026-11-11T12:20")
    # the current account is back at 14:00 (its mark), b at 16:30: soonest is cur at 14:00 -> 1 h 40 min after the hit
    assert e["soonest"] == "cur" and e["wait_s"] == 100 * 60 and not e["anytime"]


def test_weekly_hit_blocks_the_current_account_until_its_weekly_reset():
    pool = [acct("cur", "2026-03-01T00:00:00Z", 10, 96, five_reset=H5, week_reset="2026-11-14T00:00:00+00:00"),
            acct("b", "2026-01-01T00:00:00Z", 100, 20, five_reset="2026-11-11T17:00:00+00:00")]
    e = est(pool, burn={"five": None, "week": 2.0})                                          # weekly: 4 points left at 2/10min -> 20 min
    assert e["hit_basis"] == "burn_weekly" and e["soonest"] == "b" and e["soonest_at"] == "2026-11-11T17:00:00+00:00"
    assert e["wait_s"] == int((dt.datetime(2026, 11, 11, 17, tzinfo=dt.timezone.utc) - dt.datetime(2026, 11, 11, 12, 20, tzinfo=dt.timezone.utc)).total_seconds())


def test_a_blocked_account_needs_both_windows_clear_and_unknown_resets_are_not_guessed():
    pool = [acct("cur", "2026-03-01T00:00:00Z", 50, 50, five_reset=H5),
            acct("both", "2026-01-01T00:00:00Z", 100, 100, five_reset="2026-11-11T15:00:00+00:00", week_reset="2026-11-13T00:00:00+00:00")]
    e = est(pool, burn={"five": 5.0})
    assert [r for r in e["accounts"] if r["label"] == "both"][0]["at"] == "2026-11-13T00:00:00+00:00"        # the LATER of the two resets
    lone = [acct("cur", "2026-03-01T00:00:00Z", 99, 50, five_reset=None), {"label": "x", "created_at": "2026-01-01T00:00:00Z"}]
    e = est(lone)
    assert e["wait_s"] is None and e["soonest"] is None and e["hit_basis"] == "now"          # nothing known: no invented number


def test_group_emails_only_lists_the_roster(tmp_path):
    import json, relay
    g = tmp_path / "group.json"
    g.write_text(json.dumps({"accounts": [{"email": e} for e in ("alice@example.com", "grace@example.com", "Heidi@example.com", "Frank@example.com")]}))
    got = relay.group_emails(str(g), str(tmp_path / "none.json"))
    assert got == ["alice@example.com", "Frank@example.com"]          # grace and heidi are never signed in
    r = tmp_path / "roster.json"; r.write_text(json.dumps({"accounts": ["grace@example.com"]}))
    assert relay.group_emails(str(g), str(r)) == ["grace@example.com"]  # the file overrides the default
    r.write_text("not json")
    assert relay.group_emails(str(g), str(r)) == ["alice@example.com", "Frank@example.com"]   # a broken file falls back to the default
