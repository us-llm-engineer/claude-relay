"""The Relay types through the root-owned helper first.
Slim hard tests with a fake helper that speaks the same protocol (hex lines in, "ok" out): the bytes arrive whole and in order, a helper that cannot serve falls back with nothing typed,
a failure after typing began is an error and never a second typing, and the old sudo path is used only when the helper cannot serve. Run: python3 -m pytest -q relay/test_push_helper.py"""
import os, pty, stat, sys, tty, time
import pytest

sys.path.insert(0, os.path.dirname(__file__))
import relay
from test_relay import fake_proc, registry

HELPER = """#!/usr/bin/python3
import os, sys
mode, out, sid = os.environ["FAKE_MODE"], os.environ["FAKE_OUT"], sys.argv[1]
open(out + ".sid", "w").write(sid)
n = 0
for line in sys.stdin:
    n += 1
    if mode == "refuse": sys.stderr.write("the session process is not Claude Code\\n"); sys.exit(2)
    if mode == "fail-second" and n == 2: sys.stderr.write("the session is not the foreground process\\n"); sys.exit(2)
    open(out, "ab").write(bytes.fromhex(line.strip()))
    sys.stdout.write("ok\\n"); sys.stdout.flush()
"""


@pytest.fixture
def rig(tmp_path, monkeypatch):
    helper = tmp_path / "helper"; helper.write_text(HELPER); helper.chmod(helper.stat().st_mode | stat.S_IXUSR)
    out = tmp_path / "typed"
    monkeypatch.setenv("FAKE_OUT", str(out)); monkeypatch.setenv("FAKE_MODE", "ok")
    m, s = pty.openpty(); tty.setraw(s)
    monkeypatch.setattr(relay, "session_of_tty", lambda *a, **k: "s1")
    class R: pass
    r = R(); r.helper, r.out, r.tty = str(helper), out, os.ttyname(s)
    r.push = lambda data, **kw: relay.push_via_helper(r.tty, data, helper=r.helper, sudo=(), **kw)
    r.typed = lambda: out.read_bytes() if out.exists() else b""
    yield r
    os.close(m); os.close(s)


def test_bytes_arrive_whole_and_in_order_across_chunks_and_the_session_id_is_passed(rig):
    data = ("héllo wörld ✓ " * 90).encode() + b"\x1b[200~x\n\x1b[201~\r" + bytes(range(256))
    assert len(data) > 3 * relay.HELPER_CHUNK
    assert rig.push(data) is True
    assert rig.typed() == data and (rig.out.parent / "typed.sid").read_text() == "s1"
    assert rig.push(b"") is True                      # nothing to type is not a failure


def test_a_helper_that_cannot_serve_falls_back_with_nothing_typed(rig, monkeypatch, tmp_path):
    monkeypatch.setenv("FAKE_MODE", "refuse")
    assert rig.push(b"abc") is False and rig.typed() == b""
    assert relay.push_via_helper(rig.tty, b"abc", helper=str(tmp_path / "missing"), sudo=()) is False     # no helper installed
    monkeypatch.setattr(relay, "session_of_tty", lambda *a, **k: None)
    assert rig.push(b"abc") is False and rig.typed() == b""                                                # no session owns that terminal
    assert relay.push_via_helper("/dev/pts/999999", b"abc", helper=rig.helper, sudo=()) is False           # the terminal cannot be opened


def test_a_failure_after_typing_began_is_an_error_and_never_a_second_typing(rig, monkeypatch):
    monkeypatch.setenv("FAKE_MODE", "fail-second")
    data = b"x" * (2 * relay.HELPER_CHUNK + 5)
    with pytest.raises(RuntimeError, match=r"typing stopped after %d of %d bytes.*foreground" % (relay.HELPER_CHUNK, len(data))):
        rig.push(data)
    assert rig.typed() == b"x" * relay.HELPER_CHUNK


def test_a_terminal_that_stops_reading_is_a_buffer_error(rig, monkeypatch):
    monkeypatch.setattr(relay, "HIGH_WATER", -1)       # the queue always looks full
    with pytest.raises(BufferError, match="not reading input: 0 of 3"):
        rig.push(b"abc", patience=0.05)
    assert rig.typed() == b""


def test_session_of_tty_names_one_live_session_and_never_guesses(tmp_path):
    proc = fake_proc(tmp_path, 4242, 777, "/dev/pts/9"); cfg = registry(tmp_path, 4242, 777, "sess-aaaa")
    assert relay.session_of_tty("/dev/pts/9", cfg, proc) == "sess-aaaa"
    assert relay.session_of_tty("/dev/pts/8", cfg, proc) is None
    proc = fake_proc(tmp_path, 5555, 888, "/dev/pts/9"); registry(tmp_path, 5555, 888, "sess-bbbb")      # two sessions on one terminal: no guess
    assert relay.session_of_tty("/dev/pts/9", cfg, proc) is None
    reused = fake_proc(tmp_path / "x", 4242, 999, "/dev/pts/9")                                          # the pid was reused: not a session
    assert relay.session_of_tty("/dev/pts/9", cfg, reused) is None


def test_push_uses_the_helper_first_falls_back_to_sudo_only_when_it_cannot_serve_and_keeps_the_error_type(monkeypatch):
    monkeypatch.setattr(os, "geteuid", lambda: 1000)
    calls = []
    class Done: returncode = 0; stderr = b""
    monkeypatch.setattr(relay.subprocess, "run", lambda *a, **k: calls.append("sudo") or Done())
    monkeypatch.setattr(relay, "push_via_helper", lambda *a, **k: True)
    relay.push("/dev/pts/9", b"x"); assert calls == []                                    # served by the helper: the old sudo rule is not used
    monkeypatch.setattr(relay, "push_via_helper", lambda *a, **k: False)
    relay.push("/dev/pts/9", b"x"); assert calls == ["sudo"]                              # cannot serve: the old path
    def stalled(*a, **k): raise BufferError("terminal is not reading input: 0 of 1 bytes delivered")
    monkeypatch.setattr(relay, "push_via_helper", stalled)
    with pytest.raises(RuntimeError, match="injection failed: terminal is not reading input"): relay.push("/dev/pts/9", b"x")
    assert calls == ["sudo"]
