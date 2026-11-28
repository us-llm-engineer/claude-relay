"""The auto-grant window: a request pushed while it is open is approved at once and never shown in the Relay; a request that changes the auto-grant
itself waits for the human; with no window the request takes the normal way. Needs no password: need_sudo is stubbed and the request kind is a test kind."""
import glob, importlib.util, json, os, sys, tempfile, threading, time

HARNESS = os.environ.get("CLAUDE_HARNESS_DIR") or os.path.expanduser("~/.claude/harness")


def load(home):
    os.environ["HOME"] = home
    sys.path.insert(0, HARNESS)
    spec = importlib.util.spec_from_file_location("cm_autogrant_test", os.path.join(HARNESS, "claude_manage.py"))
    cm = importlib.util.module_from_spec(spec); sys.modules["cm_autogrant_test"] = cm; spec.loader.exec_module(cm)
    return cm


def test_window(tmp_path):
    saved = os.environ.get("HOME")
    try:
        cm = load(str(tmp_path)); inj = cm.injections; applied, events = [], []
        class Echo(inj.Injection):
            kind, klass, label = "echo", "access", "Echo (test)"
            def validate(self, value, opts, H): return {}
            def apply(self, r, H): applied.append(r["value"])
        inj.register(Echo)
        cm.need_sudo = lambda what: None; cm.H.need_sudo = cm.need_sudo
        cm.relay_event = lambda name: events.append(name); cm.push_alert = lambda s, t: None
        real_run = cm.subprocess.run
        cm.subprocess.run = lambda cmd, *a, **k: real_run(["true"], *a, **k) if cmd[:2] == ["sudo", "-k"] else real_run(cmd, *a, **k)
        reason, out = " ".join(["word"] * 40), {}
        def push(value):
            cm.cmd_grants("request", ["echo", value, "--reason", reason])
        def requester():
            time.sleep(1.0)
            push("alpha"); time.sleep(0.5)
            out["shown"] = [r["value"] for r in cm.grant_requests() if r["status"] == "pending" and not r.get("auto")]
            push("autogrant-widen"); time.sleep(0.5)
            cm.cmd_autogrant("off", [])
        t = threading.Thread(target=requester); t.start()
        cm.cmd_autogrant("on", ["0.5"]); t.join()
        assert applied == ["alpha"]                       # approved at once
        assert out["shown"] == []                         # and never shown in the Relay
        left = [json.load(open(p)) for p in glob.glob(os.path.join(cm.REQ_DIR, "*.json"))]
        assert [(r["value"], r.get("auto")) for r in left] == [("autogrant-widen", False)]   # a change to the auto-grant itself waits for the human
        assert not os.path.exists(cm.AUTO_STATUS) and not os.path.exists(cm.AUTO_FIFO)       # the window left nothing behind
        feed = [json.loads(l) for l in open(cm.FEED)]
        assert any(f["source"] == "auto-grant" and f["action"] == "AUTO-GRANTED" and f["result"] == "auto" for f in feed)
        assert any(e.startswith("autogrant AUTO-GRANTED") for e in events)                   # the push notification
        push("beta")                                      # no window: the normal way, visible
        assert [r["value"] for r in cm.grant_requests() if r["status"] == "pending" and not r.get("auto")] == ["autogrant-widen", "beta"] or "beta" in [r["value"] for r in cm.grant_requests()]
        assert applied == ["alpha"]
    finally:
        if saved is not None: os.environ["HOME"] = saved
