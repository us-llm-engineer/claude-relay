"""No test may start the Playwright MCP or a Chrome.
Nothing in the app launches them any more (sign-ins were removed, ); this stays as a guard against a regression, so every test that reaches it would open a real browser; this makes that impossible."""
import pytest


@pytest.fixture(autouse=True)
def _no_playwright(monkeypatch):
    import browser_login

    def refuse(*a, **k):
        raise AssertionError("a test reached the real Playwright sign-in: pass login_fn= to Daemon, or an authorizer= to add_login")

    monkeypatch.setattr(browser_login, "Mcp", refuse)
    monkeypatch.setattr(browser_login, "authorize", refuse)


@pytest.fixture(autouse=True)
def _no_resume_thread(monkeypatch):
    """A switch starts the post-switch resume (relayd.Daemon.start_resume), which types into live sessions. No test may start it:
    tests that exercise it call resume_after_switch directly with a stub inject."""
    import relayd
    monkeypatch.setattr(relayd.Daemon, "start_resume", lambda self: None)
