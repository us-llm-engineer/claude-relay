"""After an account switch: a session above 37% context gets /compact, waits for the compaction, then the resume prompt; below 37%, only the prompt.
Context share is an estimate from the newest request's usage."""
import relay, relayd

def asst(inp, model="claude-opus-5-5", cache=0, cw=0):
    return {"type": "assistant", "message": {"model": model, "usage": {"input_tokens": inp, "cache_read_input_tokens": cache, "cache_creation_input_tokens": cw}}}
COMPACT = {"type": "system", "subtype": "compact_boundary"}

def test_context_fraction_uses_the_newest_request_and_the_window():
    assert relay.context_fraction([]) is None
    assert relay.context_fraction([{"type": "user"}]) is None
    assert relay.context_fraction([asst(50_000)]) == 0.25                       # 200k window
    assert abs(relay.context_fraction([asst(50_000), asst(10_000, cache=30_000, cw=10_000)]) - 0.25) < 1e-9   # newest wins (50k ignored), cache counts: 50k/200k
    assert relay.context_fraction([asst(400_000, model="claude-opus-5-5[1m]")]) == 0.4   # 1M window

def test_synthetic_and_usage_free_rows_are_skipped():
    syn = {"type": "assistant", "message": {"model": "<synthetic>", "usage": {"input_tokens": 999_999}}}
    assert relay.context_fraction([asst(20_000), syn]) == 0.1

def test_compact_count_counts_only_boundaries():
    assert relay.compact_count([COMPACT, asst(1), COMPACT, {"type": "system", "subtype": "other"}]) == 2

class Fake:
    """Sessions and transcripts stubbed. A /compact sent through inject lands a compact_boundary after `polls` reads of the transcript."""
    def __init__(self, sessions, events_by_path, polls=0):
        self.sessions, self.events, self.polls = sessions, events_by_path, polls
        self.sent, self.sleeps, self.compacting, self.reads = [], [], False, 0

    def tail(self, path, **k):
        sid = path.split("/")[-1][:-6]
        ev = list(self.events[sid])
        if self.compacting:
            self.reads += 1
            if self.reads > self.polls:
                ev.append(COMPACT)
        return ev

    def inject(self, pid, text):
        self.sent.append((pid, text))
        if text == "/compact":
            self.compacting = True
        return {"ok": True}

    def sleep(self, s):
        self.sleeps.append(s)

def _daemon(fake, monkeypatch):
    d = object.__new__(relayd.Daemon)
    d.config = "cfg"; d.logged = []
    d.event = lambda k, m: d.logged.append((k, m))
    monkeypatch.setattr(relay, "live_sessions", lambda config=None, proc=None: fake.sessions)
    monkeypatch.setattr(relay, "transcript_path", lambda sid, config=None: f"/t/{sid}.jsonl" if sid in fake.events else None)
    monkeypatch.setattr(relay, "tail_events", fake.tail)
    return d

def run(fake, d):
    d.resume_after_switch(inject=fake.inject, sleep=fake.sleep, wait_s=30, poll_s=3)
    return fake.sent

def test_above_37_percent_compacts_then_resumes_after_the_compaction(monkeypatch):
    f = Fake([{"sessionId": "s1", "pid": 11}], {"s1": [asst(80_000)]}, polls=2)
    d = _daemon(f, monkeypatch)
    sent = run(f, d)
    assert sent == [(11, "/compact"), (11, relay.RESUME_TEXT)]
    assert f.sleeps == [3, 3]                                          # waited for the boundary: two polls
    assert any(k == "compacted" for k, _ in d.logged)

def test_below_37_percent_sends_only_the_resume_prompt(monkeypatch):
    f = Fake([{"sessionId": "s1", "pid": 11}], {"s1": [asst(70_000)]})
    assert run(f, _daemon(f, monkeypatch)) == [(11, relay.RESUME_TEXT)]
    assert f.sleeps == []

def test_exactly_37_percent_is_compacted_and_the_wait_is_bounded(monkeypatch):
    f = Fake([{"sessionId": "s1", "pid": 11}], {"s1": [asst(74_000)]}, polls=10**6)   # the compaction never lands
    sent = run(f, _daemon(f, monkeypatch))
    assert sent == [(11, "/compact"), (11, relay.RESUME_TEXT)]
    assert sum(f.sleeps) == 30                                         # stops at wait_s, then resumes anyway

def test_sessions_without_a_transcript_are_skipped(monkeypatch):
    f = Fake([{"sessionId": "gone", "pid": 5}, {"sessionId": "s1", "pid": 11}], {"s1": [asst(10_000)]})
    assert run(f, _daemon(f, monkeypatch)) == [(11, relay.RESUME_TEXT)]

def test_a_failing_inject_is_reported_and_does_not_stop_the_loop(monkeypatch):
    f = Fake([{"sessionId": "s1", "pid": 11}, {"sessionId": "s2", "pid": 12}], {"s1": [asst(10_000)], "s2": [asst(10_000)]})
    d = _daemon(f, monkeypatch)
    calls = []
    def flaky(pid, text):
        calls.append(pid)
        if pid == 11: raise OSError("no tty")
        return {"ok": True}
    d.resume_after_switch(inject=flaky, sleep=lambda s: None)
    assert calls == [11, 12]                                           # the second session is still resumed
    assert any(k == "resume_error" and "no tty" in m for k, m in d.logged)
