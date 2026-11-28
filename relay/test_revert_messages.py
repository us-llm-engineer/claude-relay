# Revert and message approval: the pop-up may READ the two lists and nothing else of them. Undoing a grant and ticking a session need the password, so they open a terminal.
import json, os, subprocess, sys

HERE = os.path.dirname(os.path.abspath(__file__))
REFUSED = "not a read-only claude-manage command"


def manage(*a):
    r = subprocess.run([sys.executable, os.path.join(HERE, "relay.py"), "manage", *a], capture_output=True, text=True, timeout=60)
    return json.loads(r.stdout.strip().splitlines()[-1])


def test_revert_is_never_run_from_the_pop_up():
    assert manage("applied", "revert", "g-123456-abcd")["error"] == REFUSED


def test_holding_or_freeing_a_session_is_never_run_from_the_pop_up():
    sid = "8ee2dfff-a860-4691-922a-9004b92c8678"
    assert manage("messages", "hold", sid)["error"] == REFUSED
    assert manage("messages", "auto", sid)["error"] == REFUSED


def test_the_two_lists_are_allowed_to_be_read():
    assert manage("applied", "list").get("error") != REFUSED
    assert manage("messages", "agents").get("error") != REFUSED


def test_the_harness_read_carries_both_lists():
    src = open(os.path.join(HERE, "relay.py")).read()
    assert 'part("applied", lambda: manage("applied", "list"))' in src
    assert 'part("messages", lambda: manage("messages", "agents"))' in src
