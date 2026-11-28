"""Slim hard tests for relay.py: one per behaviour, refusals included. Run: python3 -m pytest -q relay/test_relay.py"""
import json, os, sys, pty, tty, time, subprocess
import pytest

sys.path.insert(0, os.path.dirname(__file__))
import relay


def fake_proc(tmp_path, pid, start, tty_name="/dev/pts/9"):
    d = tmp_path / "proc" / str(pid)
    (d / "fd").mkdir(parents=True)
    # comm may contain spaces and ')' - the parser must split after the LAST ')'
    (d / "stat").write_text("%d (cl)aude x) S 1 1 1 0 -1 4194560 1 0 0 0 1 1 0 0 20 0 1 0 %s 1 1" % (pid, start))
    os.symlink(tty_name, d / "fd" / "0")
    return str(tmp_path / "proc")


def registry(tmp_path, pid, start, session="s1"):
    d = tmp_path / "cfg" / "sessions"
    d.mkdir(parents=True, exist_ok=True)
    (d / ("%d.json" % pid)).write_text(json.dumps({"pid": pid, "sessionId": session, "procStart": str(start), "name": "n", "cwd": str(tmp_path), "status": "idle"}))
    return str(tmp_path / "cfg")


def test_live_session_found_with_tty_even_if_comm_has_paren(tmp_path):
    proc = fake_proc(tmp_path, 4242, 777)
    cfg = registry(tmp_path, 4242, 777)
    s = relay.live_sessions(cfg, proc)
    assert [x["pid"] for x in s] == [4242] and s[0]["tty"] == "/dev/pts/9"


def test_reused_pid_and_dead_pid_are_not_sessions(tmp_path):
    proc = fake_proc(tmp_path, 4242, 999)           # process started later than the record says
    cfg = registry(tmp_path, 4242, 777)
    registry(tmp_path, 5555, 1)                     # no such process at all
    assert relay.live_sessions(cfg, proc) == []


def test_queue_enqueue_dequeue_remove_fifo():
    ev = [{"type": "queue-operation", "operation": "enqueue", "content": c, "timestamp": t} for c, t in (("a", 1), ("b", 2), ("c", 3))]
    assert [q["text"] for q in relay.pending_queue(ev)] == ["a", "b", "c"]
    ev.append({"type": "queue-operation", "operation": "dequeue"})                       # a consumed
    ev.append({"type": "queue-operation", "operation": "remove", "content": "c"})        # c absorbed mid-turn
    assert [q["text"] for q in relay.pending_queue(ev)] == ["b"]
    ev.append({"type": "queue-operation", "operation": "dequeue"})
    ev.append({"type": "queue-operation", "operation": "dequeue"})                       # extra dequeue on empty must not crash
    assert relay.pending_queue(ev) == []


def test_current_turn_starts_after_last_real_prompt_and_ignores_tool_results():
    u = lambda c: {"type": "user", "message": {"content": c}}
    a = lambda blocks: {"type": "assistant", "timestamp": "t", "message": {"content": blocks}}
    ev = [u("old prompt"), a([{"type": "text", "text": "old answer"}]),
          u("new prompt"), a([{"type": "tool_use", "name": "Bash", "input": {"command": "ls"}}]),
          u([{"type": "tool_result", "content": "x"}]),            # a tool result is NOT a new prompt
          a([{"type": "text", "text": "working"}])]
    turn = relay.current_turn(ev)
    assert [t["kind"] for t in turn] == ["tool", "text"] and turn[0]["text"] == "ls"


def test_user_event_mixing_text_and_tool_result_is_not_a_prompt():
    mixed = {"type": "user", "message": {"content": [{"type": "text", "text": "hint"}, {"type": "tool_result", "content": "x"}]}}
    assert not relay.is_prompt(mixed)
    assert relay.is_prompt({"type": "user", "message": {"content": [{"type": "text", "text": "hi"}]}})
    assert not relay.is_prompt({"type": "user", "isMeta": True, "message": {"content": "hi"}})


def test_payload_is_one_bracketed_paste_and_trailing_newlines_dropped():
    assert relay.build_payload("/mcp\n\n") == b"\x1b[200~/mcp\x1b[201~"
    assert relay.build_payload("a\nb") == b"\x1b[200~a\nb\x1b[201~"
    assert relay.build_payload("\n") == b""


def test_inject_pastes_then_presses_enter_in_that_order(tmp_path):
    proc = fake_proc(tmp_path, 4242, 777)
    cfg = registry(tmp_path, 4242, 777)
    sent = []
    r = relay.inject(4242, "/btw hi", config=cfg, proc=proc, pusher=lambda t, d: sent.append((t, d)), pause=0)
    assert r["ok"] and sent == [("/dev/pts/9", b"\x1b[200~/btw hi\x1b[201~"), ("/dev/pts/9", b"\r")]


def test_inject_refuses_unknown_pid_and_session_without_tty(tmp_path):
    proc = fake_proc(tmp_path, 4242, 777)
    cfg = registry(tmp_path, 4242, 777)
    sent = []
    pusher = lambda t, d: sent.append(d)
    assert not relay.inject(1, "x", config=cfg, proc=proc, pusher=pusher)["ok"]          # not in registry: never touched
    os.remove(tmp_path / "proc" / "4242" / "fd" / "0")
    assert not relay.inject(4242, "x", config=cfg, proc=proc, pusher=pusher)["ok"]
    assert not relay.press(4242, "ctrl-q", config=cfg, proc=proc, pusher=pusher)["ok"]
    assert sent == []                                                                    # a refusal changes nothing


def test_real_tiocsti_roundtrip_through_sudo_on_a_pty():
    if subprocess.run(["sudo", "-n", "true"]).returncode != 0:
        pytest.skip("needs passwordless sudo")
    m, s = pty.openpty()
    tty.setraw(s)
    relay.push(os.ttyname(s), relay.PASTE_OPEN + b"hi\nthere" + relay.PASTE_CLOSE + b"\r")
    time.sleep(0.2)
    assert os.read(s, 100) == b"\x1b[200~hi\nthere\x1b[201~\r"
