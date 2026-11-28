# The pop-up's `manage` command runs only an allowlist. The refusals are tested through the real CLI; nothing here restarts a daemon.
import json, os, subprocess, sys

HERE = os.path.dirname(os.path.abspath(__file__))

def manage(*a):
    r = subprocess.run([sys.executable, os.path.join(HERE, "relay.py"), "manage", *a], capture_output=True, text=True, timeout=60)
    return json.loads(r.stdout.strip().splitlines()[-1])

def test_unknown_start_workflow_subcommand_is_refused():
    assert manage("start-workflow", "bogus")["ok"] is False

def test_open_with_a_project_is_not_runnable_from_the_pop_up():
    assert manage("start-workflow", "open", "agent-platform")["ok"] is False

def test_a_grant_is_still_refused():
    assert manage("tty", "grant", "8ee2dfff-a860-4691-922a-9004b92c8678")["error"] == "not a read-only claude-manage command"

def test_shell_characters_are_refused():
    assert manage("start-workflow", "all;id")["ok"] is False

def test_the_read_only_projects_listing_is_allowed():
    r = manage("start-workflow", "projects")
    assert r["ok"] is True and "|" in r["text"]
