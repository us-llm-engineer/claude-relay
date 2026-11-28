import json, os, ctrlb, relay

def use(i, name="Bash", **inp): return {"message": {"content": [{"type": "tool_use", "id": i, "name": name, "input": inp}]}}
def res(i): return {"message": {"content": [{"type": "tool_result", "tool_use_id": i}]}}

def test_pending_foreground_bash_is_found():
    assert ctrlb.pending_bash([use("a", command="sleep 50")]) == "a"

def test_answered_call_is_not_pending():
    assert ctrlb.pending_bash([use("a", command="x"), res("a")]) is None

def test_background_call_and_other_tools_are_ignored():
    assert ctrlb.pending_bash([use("a", command="x", run_in_background=True)]) is None
    assert ctrlb.pending_bash([use("b", name="Read", file_path="/x")]) is None

def test_latest_of_several_pending_wins_and_string_content_is_safe():
    ev = [{"message": {"content": "hello"}}, use("a", command="x"), res("a"), use("b", command="y"), use("c", command="z")]
    assert ctrlb.pending_bash(ev) == "c"

def _world(tmp_path, monkeypatch, tool_events, age, entry="cli", kind=None):
    tr = tmp_path / "t.jsonl"; tr.write_text("\n".join(json.dumps(e) for e in tool_events))
    sess = {"pid": 1234, "sessionId": "s1", "entrypoint": entry, "tty": "/dev/pts/9"}
    if kind: sess["kind"] = kind
    monkeypatch.setattr(relay, "live_sessions", lambda *a, **k: [sess])
    monkeypatch.setattr(relay, "transcript_path", lambda *a, **k: str(tr))
    monkeypatch.setattr(ctrlb, "shell_children", lambda *a, **k: [] if age is None else [(5, age)])

def test_presses_once_at_the_threshold_not_before(tmp_path, monkeypatch):
    sent, done = [], set()
    push = lambda tty, d: sent.append((tty, d))
    _world(tmp_path, monkeypatch, [use("a", command="x")], 11.9)
    assert ctrlb.scan(12, done=done, pusher=push) == [] and sent == []
    _world(tmp_path, monkeypatch, [use("a", command="x")], 12.0)
    assert len(ctrlb.scan(12, done=done, pusher=push)) == 1 and sent == [("/dev/pts/9", b"\x02")]
    assert ctrlb.scan(12, done=done, pusher=push) == [] and len(sent) == 1   # same tool call is never pressed twice

def test_no_press_without_a_running_shell_or_for_cloud_bg_sessions_or_dry_run(tmp_path, monkeypatch):
    sent = []; push = lambda t, d: sent.append(d)
    ev = [use("a", command="x")]
    _world(tmp_path, monkeypatch, ev, None);                 assert ctrlb.scan(12, pusher=push) == []   # permission prompt: no child yet
    _world(tmp_path, monkeypatch, ev, 99, entry="sdk-ts");   assert ctrlb.scan(12, pusher=push) == []
    _world(tmp_path, monkeypatch, ev, 99, kind="bg");        assert ctrlb.scan(12, pusher=push) == []
    _world(tmp_path, monkeypatch, [use("a", command="x", run_in_background=True)], 99); assert ctrlb.scan(12, pusher=push) == []
    _world(tmp_path, monkeypatch, ev, 99);                   assert len(ctrlb.scan(12, dry=True, pusher=push)) == 1
    assert sent == []


def test_config_dirs_finds_the_default_home_folders_and_the_env_of_claude_processes(tmp_path):
    home = tmp_path / "home"; (home / ".claude" / "sessions").mkdir(parents=True); (home / ".claude-alt" / "sessions").mkdir(parents=True); (home / ".claude-nosessions").mkdir()
    other = tmp_path / "acct"; (other / "sessions").mkdir(parents=True)
    proc = tmp_path / "proc"
    for pid, comm, env in [("11", "claude", b"A=1\0CLAUDE_CONFIG_DIR=%s\0" % str(other).encode()), ("12", "node", b"CLAUDE_CONFIG_DIR=/nope\0"), ("13", "claude", b"A=1\0")]:
        (proc / pid).mkdir(parents=True); (proc / pid / "comm").write_text(comm + "\n"); (proc / pid / "environ").write_bytes(env)
    (proc / "14").mkdir(); (proc / "14" / "comm").write_text("claude\n")   # environment unreadable (no file): skipped, never raises
    got = ctrlb.config_dirs(str(proc), str(home), str(home / ".claude"))
    assert got == [str(home / ".claude"), str(home / ".claude-alt"), str(other)]   # no node process, no folder without sessions/, each once

def test_scan_all_presses_in_every_folder_and_once_per_pid(tmp_path, monkeypatch):
    sent = []; push = lambda t, d: sent.append(t)
    monkeypatch.setattr(relay, "live_sessions", lambda config, proc: [{"pid": 1234 if config == "/c1" else 1234 + (1 if config == "/c2" else 2), "sessionId": "s" + config, "entrypoint": "cli", "tty": "/dev/pts/" + config[-1]}])
    monkeypatch.setattr(relay, "transcript_path", lambda sid, config=None: str(tmp_path / (sid[1:].replace("/", "_") + ".jsonl")))
    for c in ("/c1", "/c2"): (tmp_path / (c.replace("/", "_") + ".jsonl")).write_text(json.dumps(use("t" + c, command="x")))
    monkeypatch.setattr(ctrlb, "shell_children", lambda *a, **k: [(5, 30.0)])
    r = ctrlb.scan_all(12, pusher=push, configs=["/c1", "/c2", "/c1"])
    assert sorted(sent) == ["/dev/pts/1", "/dev/pts/2"] and len(r) == 2
