#!/usr/bin/env python3
"""browser_login: sign one Claude account in by driving the person's own Chrome (the Playwright MCP, extension mode), with no one at the keyboard
except to solve a CAPTCHA.

The whole chain, in one place:
    `claude auth login --email E` prints a sign-in URL and waits for a code on stdin        (relay.add_login owns that half)
 -> this script opens the URL in Chrome, logs claude.ai out of whoever is signed in there, clicks "Continue with Google", opens the Google
    account chooser (the popup is turned into a normal tab so the browser tool can see it), picks E, presses Continue, presses Authorize
 -> the callback page shows `code#state`; this script returns it
 -> relay.add_login writes it to the waiting `claude auth login`, which stores the login.

Two hCaptcha challenges appear in a row (one after "Continue with Google", one after the account is chosen). They are never solved here: the
script brings the tab to the front, reports phase "captcha" and keeps polling until the person has solved them.
Passwords are never typed or read: a Google password / identifier page, or an account that Chrome does not know, ends the run with a clear error.

Standalone live test:  python3 browser_login.py someone@example.com [--vault DIR] [--timeout SECONDS]
"""
import json, os, re, select, shutil, subprocess, sys, time
from urllib.parse import urlparse, parse_qs

CALLBACK = ("platform.claude.com", "/oauth/code/callback")


class LoginError(Exception):
    """kind: no_browser | google_password | account_not_in_browser | timeout | browser_error"""
    def __init__(self, kind, msg):
        super().__init__(msg)
        self.kind = kind


# ---------------------------------------------------------------- the Playwright MCP as a plain stdio JSON-RPC server
def playwright_config(claude_json=None):
    """The command, args and env of the `playwright` MCP server exactly as the person configured it for Claude Code. Never printed (env holds a token)."""
    p = claude_json or os.path.join(os.path.expanduser("~"), ".claude.json")
    try:
        cfg = json.load(open(p))["mcpServers"]["playwright"]
    except (OSError, ValueError, KeyError, TypeError):
        raise LoginError("no_browser", "no `playwright` MCP server in %s" % p)
    cmd = cfg.get("command") or "node"
    found = None
    if cmd == "node":                                    # the nvm node the MCP is normally started with; a systemd unit would find an older /usr/bin/node
        import glob
        c = sorted(glob.glob(os.path.expanduser("~/.nvm/versions/node/*/bin/node")), key=lambda x: [int(n) for n in re.findall(r"\d+", x)])
        found = c[-1] if c else None
    found = found or shutil.which(cmd)
    if not found:
        raise LoginError("no_browser", "cannot find `%s` to start the Playwright MCP" % cmd)
    return found, list(cfg.get("args") or []), dict(cfg.get("env") or {})


class Mcp:
    def __init__(self, cmd, args, env=None, timeout=60):
        self.timeout, self.call_timeout, self.n, self.buf = timeout, 25, 0, b""
        self.p = subprocess.Popen([cmd] + args, env=dict(os.environ, **(env or {})), stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                                  stderr=subprocess.DEVNULL, start_new_session=True)
        self._rpc("initialize", {"protocolVersion": "2024-11-05", "capabilities": {}, "clientInfo": {"name": "claude-relay", "version": "1"}}, 30)
        self._send({"jsonrpc": "2.0", "method": "notifications/initialized"})

    def _send(self, obj):
        try:
            self.p.stdin.write((json.dumps(obj) + "\n").encode())
            self.p.stdin.flush()
        except (OSError, ValueError):
            raise LoginError("browser_error", "the Playwright MCP process is gone")

    def _line(self, deadline):
        while b"\n" not in self.buf:
            left = deadline - time.time()
            if left <= 0:
                raise LoginError("browser_error", "the Playwright MCP did not answer in time")
            if select.select([self.p.stdout], [], [], min(left, 1.0))[0]:
                chunk = os.read(self.p.stdout.fileno(), 65536)
                if not chunk:
                    raise LoginError("browser_error", "the Playwright MCP closed its output")
                self.buf += chunk
        line, self.buf = self.buf.split(b"\n", 1)
        return line

    def _rpc(self, method, params, timeout=None):
        self.n += 1
        mid = self.n
        self._send({"jsonrpc": "2.0", "id": mid, "method": method, "params": params})
        deadline = time.time() + (timeout or self.timeout)
        while True:
            try:
                msg = json.loads(self._line(deadline))
            except ValueError:
                continue
            if msg.get("id") == mid:
                if "error" in msg:
                    raise LoginError("browser_error", "%s: %s" % (method, str(msg["error"].get("message"))[:200]))
                return msg.get("result") or {}

    def _trace(self, tool, args, t0, outcome):
        path = os.environ.get("RELAY_LOGIN_TRACE")
        if path:
            try:
                a = json.dumps(args)[:90] if tool != "browser_evaluate" else (args.get("function", "")[:40].replace("\n", " ") + "...")
                open(path, "a").write("%s %-16s %5.1fs %-8s %s\n" % (time.strftime("%H:%M:%S"), tool, time.time() - t0, outcome, a))
            except OSError:
                pass

    def call(self, tool, args=None, timeout=None):
        """Text of a tool result (the '### Result' part); raises LoginError("browser_error") when the tool reports an error or does not answer."""
        t0 = time.time()
        try:
            res = self._rpc("tools/call", {"name": tool, "arguments": args or {}}, timeout or self.call_timeout)
        except LoginError as e:
            self._trace(tool, args or {}, t0, "FAILED")
            raise
        text = "\n".join(c.get("text", "") for c in res.get("content", []) if c.get("type") == "text")
        self._trace(tool, args or {}, t0, "error" if res.get("isError") else "ok")
        if res.get("isError"):
            raise LoginError("browser_error", "%s: %s" % (tool, text.strip()[:200]))
        m = re.search(r"### Result\n(.*?)(?:\n### |\Z)", text, re.S)
        return (m.group(1) if m else text).strip()

    def navigate(self, url):
        self.call("browser_navigate", {"url": url})

    def evaluate(self, js):
        """Runs an arrow function in the current tab and returns its JSON result (None when the page navigated under it)."""
        try:
            out = self.call("browser_evaluate", {"function": js})
        except LoginError as e:
            if "context was destroyed" in str(e) or "navigation" in str(e).lower():
                return None
            raise
        try:
            return json.loads(out)
        except ValueError:
            return out

    def tabs(self):
        out, rows = self.call("browser_tabs", {"action": "list"}), []
        for line in out.splitlines():
            m = re.match(r"\s*-\s*(\d+):\s*(\(current\)\s*)?\[(.*)\]\((\S*)\)\s*$", line)
            if m:
                rows.append({"index": int(m.group(1)), "current": bool(m.group(2)), "title": m.group(3), "url": m.group(4)})
        return rows

    def select(self, index):
        self.call("browser_tabs", {"action": "select", "index": index})

    def close(self):
        try:
            self.p.stdin.close()
        except OSError:
            pass
        try:
            os.killpg(self.p.pid, 9)
        except OSError:
            pass
        try:
            self.p.wait(timeout=5)
        except subprocess.TimeoutExpired:
            pass


# ---------------------------------------------------------------- what the pages look like (selectors found live, 2026-11-11)
LOOK = r"""() => {
  const vis = e => !!(e && (e.offsetWidth || e.offsetHeight || e.getClientRects().length));
  const body = document.body ? document.body.innerText : '';
  const gb = document.querySelector('[data-testid="login-with-google"]');
  const ab = [...document.querySelectorAll('button')].find(x => /^authorize$/i.test((x.innerText || '').trim()));
  return {
    host: location.hostname, path: location.pathname,
    text: body.replace(/\s+/g, ' ').slice(0, 240),
    captcha: [...document.querySelectorAll('iframe[title*="hCaptcha"],iframe[src*="hcaptcha.com"]')].some(f => f.offsetWidth > 250 && f.offsetHeight > 250 && getComputedStyle(f).visibility === 'visible'),
    google: gb ? {busy: gb.getAttribute('aria-busy') === 'true', disabled: gb.disabled || gb.getAttribute('aria-disabled') === 'true'} : null,
    logged: (body.match(/Logged in as\s+(\S+)/) || [])[1] || null,
    authorize: ab ? {disabled: ab.disabled || ab.getAttribute('aria-disabled') === 'true'} : null,
    switchLink: !![...document.querySelectorAll('a')].find(a => /switch account/i.test(a.innerText || '')),
    ids: [...new Set([...document.querySelectorAll('[data-identifier]')].map(e => (e.getAttribute('data-identifier') || '').toLowerCase()))],
    password: [...document.querySelectorAll('input[type="password"]')].some(vis),
    identifier: vis(document.querySelector('input[type="email"],#identifierId')),
    buttons: [...document.querySelectorAll('button')].filter(vis).map(b => (b.innerText || '').trim().slice(0, 30)),
    verifyFail: /couldn.t verify your browser/i.test(body),
    challenge: /verify it.s you|not a robot|unusual traffic|2-step|confirm it.s you/i.test(body)
  };
}"""

# opens the Google popup as an ordinary tab (the browser tool cannot see popup windows), then presses the button
CLICK_GOOGLE = r"""() => {
  if (!window.__relayHook) { const o = window.open; window.open = function (u, n) { return o.call(window, u, '_blank'); }; window.__relayHook = 1; }
  const b = document.querySelector('[data-testid="login-with-google"]');
  if (!b || b.disabled || b.getAttribute('aria-disabled') === 'true' || b.getAttribute('aria-busy') === 'true') return 'notready';
  b.click(); return 'clicked';
}"""


def click_account_js(email):
    return r"""() => { const e = [...document.querySelectorAll('[data-identifier]')].find(x => (x.getAttribute('data-identifier') || '').toLowerCase() === %s);
  if (!e) return 'missing'; (e.closest('[role="link"],li') || e).click(); return 'clicked'; }""" % json.dumps(email.lower())


CLICK_CONTINUE = r"""() => {
  const vis = e => !!(e && (e.offsetWidth || e.offsetHeight || e.getClientRects().length));
  const bs = [...document.querySelectorAll('button')].filter(vis);
  const b = bs.find(x => /^(continue|tiếp tục|allow)$/i.test((x.innerText || '').trim())) || (bs.length === 2 ? bs[1] : null);
  if (!b) return 'none'; b.click(); return 'clicked';
}"""

CLICK_AUTHORIZE = r"""() => { const b = [...document.querySelectorAll('button')].find(x => /^authorize$/i.test((x.innerText || '').trim()));
  if (!b || b.disabled || b.getAttribute('aria-disabled') === 'true') return 'notready'; b.click(); return 'clicked'; }"""

CLICK_RETRY = r"""() => { const b = [...document.querySelectorAll('button,a')].find(x => /^try again$/i.test((x.innerText || '').trim())); if (!b) return 'none'; b.click(); return 'clicked'; }"""

CLICK_SWITCH = r"""() => { const a = [...document.querySelectorAll('a')].find(x => /switch account/i.test(x.innerText || '')); if (!a) return 'none'; a.click(); return 'clicked'; }"""

LOG_OUT_MENU = r"""async () => {
  const btn = document.querySelector('[data-testid="user-menu-button"]'); if (!btn) return 'nomenu'; btn.click();
  for (let i = 0; i < 20; i++) { await new Promise(r => setTimeout(r, 150));
    const m = [...document.querySelectorAll('[role="menuitem"]')].find(e => /log out/i.test(e.innerText || '')); if (m) { m.click(); return 'loggedout'; } }
  return 'noitem'; }"""


SESSION = r"""() => ({path: location.pathname,
  menu: !!document.querySelector('[data-testid="user-menu-button"]'),
  login: !!document.querySelector('[data-testid="login-with-google"],input[data-testid="email"]'),
  text: (document.body ? document.body.innerText : '').replace(/\s+/g, ' ').slice(0, 120)})"""


def ensure_logged_out(m, say=lambda phase, detail="": None, timeout=45, poll=1.0, sleep=time.sleep, now=time.time):
    """The first step of every sign-in. Opens https://claude.ai/new and ends in one of two cases:
         "already_out": the login page is showing, so the sign-in sequence can start directly;
         "logged_out":  a session was there (the account button at the bottom left exists), so it is logged out through that button first.
       Anything else (page still loading, unknown page) is waited for until `timeout`, then "unknown" is returned and the sequence starts anyway:
       the authorize page has its own 'Switch account' fallback."""
    say("checking_session", "opening claude.ai/new to see whether anyone is signed in")
    m.navigate("https://claude.ai/new")
    deadline, clicked = now() + timeout, False
    while now() < deadline:
        info = m.evaluate(SESSION)
        if isinstance(info, dict):
            if info["path"].startswith(("/login", "/logout")) or (info["login"] and not info["menu"]):
                return "logged_out" if clicked else "already_out"
            if info["menu"] and not clicked:
                say("logging_out", "a session is open: logging it out through the account button")
                clicked = m.evaluate(LOG_OUT_MENU) == "loggedout"
        sleep(poll)
    return "unknown"


def callback_code(url, want_state=None):
    """`code#state` from the callback page URL, or None."""
    u = urlparse(url)
    if (u.hostname, u.path) != CALLBACK:
        return None
    q = parse_qs(u.query)
    code, state = (q.get("code") or [""])[0], (q.get("state") or [""])[0]
    if not code or not state or (want_state and state != want_state):
        return None
    return "%s#%s" % (code, state)


# ---------------------------------------------------------------- the polling state machine
def authorize(url, email, mcp=None, say=lambda phase, detail="": None, timeout=900, poll=1.5, sleep=time.sleep, now=time.time):
    """Returns `code#state` for the account `email`, driving Chrome. `say(phase, detail)` is told each time the phase changes. Raises LoginError.
    Every poll looks at all tabs and does whatever the page in front of it needs; CAPTCHAs are optional (zero, one or two may appear), the
    script just keeps polling while one is on screen."""
    own = mcp is None
    m = mcp
    want = (parse_qs(urlparse(url).query).get("state") or [None])[0]
    email = email.lower()
    last = {"phase": None}
    at = {}                                                   # what was done when, so a slow page is not clicked twice
    clicks = {"google": 0, "retry": 0}

    def phase(name, detail=""):
        if name != last["phase"]:
            last["phase"] = name
            say(name, detail)

    def due(key, gap):
        if now() - at.get(key, -1e9) < gap:
            return False
        at[key] = now()
        return True

    host = lambda t: urlparse(t["url"]).hostname or ""

    def google_tab(t):
        m.select(t["index"])
        info = m.evaluate(LOOK)
        if not isinstance(info, dict):
            return
        if info["password"] or info["identifier"]:
            raise LoginError("google_password", "Google asks for a password for %s in this Chrome: sign that Google account in once by hand" % email)
        if info["challenge"]:
            phase("captcha", "Google wants a check: solve it in Chrome")
        elif info["ids"]:
            if email not in info["ids"]:
                raise LoginError("account_not_in_browser", "Chrome has no signed-in Google account %s (it offers: %s)" % (email, ", ".join(info["ids"])))
            phase("choose_account", "choosing %s" % email)
            if due("account", 6):
                m.evaluate(click_account_js(email))
        elif due("continue", 4) and m.evaluate(CLICK_CONTINUE) == "clicked":
            phase("consent", "confirming the Google sign-in")

    def claude_tab(t, tabs):
        m.select(t["index"])
        info = m.evaluate(LOOK)
        if not isinstance(info, dict):
            return
        if info["captcha"]:
            phase("captcha", "solve the CAPTCHA in Chrome")
        elif info["path"].startswith("/oauth/authorize"):
            if info["logged"] and info["logged"].lower() != email:
                phase("logging_out", "Chrome is signed in as %s; switching" % info["logged"])
                if due("switch", 10) and m.evaluate(CLICK_SWITCH) != "clicked":
                    m.navigate("https://claude.ai/new")
                    m.evaluate(LOG_OUT_MENU)
            elif info.get("verifyFail"):                     # "Couldn't verify your browser": the page asks to try again
                phase("verify_retry", "claude.ai could not verify the browser; pressing Try again")
                if clicks["retry"] < 5 and due("retry", 8):
                    clicks["retry"] += 1
                    m.evaluate(CLICK_RETRY)
                elif clicks["retry"] >= 5 and due("renavigate", 20):
                    clicks["retry"] = 0; m.navigate(url)
            elif info["authorize"]:
                phase("authorize", "authorizing %s" % email)
                if not info["authorize"]["disabled"] and due("authorize", 4):
                    m.evaluate(CLICK_AUTHORIZE)
        elif info["path"].startswith("/login"):
            g = info["google"]
            if g and not g["busy"] and not g["disabled"] and not any(host(x) == "accounts.google.com" for x in tabs):
                if clicks["google"] < 4 and due("google", 40):
                    clicks["google"] += 1
                    phase("google", "pressing Continue with Google")
                    m.evaluate(CLICK_GOOGLE)
            elif g:
                phase("waiting", "the page is busy: a CAPTCHA may show, or the sign-in is being checked")
        elif due("renavigate", 20):                         # /new, /logout or anything else: back to the sign-in link
            m.navigate(url)

    def poll_once():
        tabs = m.tabs()
        for t in tabs:
            code = callback_code(t["url"], want)
            if code:
                phase("code", "got the code")
                return code
        for t in [t for t in tabs if host(t) == "accounts.google.com"]:
            google_tab(t)
        for t in [t for t in tabs if host(t) in ("claude.ai", "claude.com")]:
            claude_tab(t, tabs)
        return None

    try:
        if m is None:
            cmd, args, env = playwright_config()
            m = Mcp(cmd, args, env)
        state = ensure_logged_out(m, phase, sleep=sleep, now=now)
        phase("opening", "claude.ai was %s; opening the sign-in link" % state.replace("_", " "))
        m.navigate(url)
        deadline, errors = now() + timeout, 0
        while now() < deadline:
            try:
                code = poll_once()
            except LoginError as e:
                if e.kind != "browser_error":
                    raise
                errors += 1                                  # one hung or failed browser call is not the end of the sign-in
                say("retry", "browser call failed (%d/6): %s" % (errors, e))
                if errors >= 6:
                    raise
                sleep(poll)
                continue
            errors = 0
            if code:
                return code
            sleep(poll)
        raise LoginError("timeout", "no code within %d s (last phase: %s)" % (timeout, last["phase"]))
    finally:
        if own and m is not None:
            m.close()


# ---------------------------------------------------------------- standalone live test
def main(argv):
    import argparse
    ap = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    ap.add_argument("email")
    ap.add_argument("--vault", default=os.path.expanduser("~/.local/share/claude-relay/vault"))
    ap.add_argument("--timeout", type=int, default=900)
    a = ap.parse_args(argv)
    sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
    import relay

    def say(ph, detail=""):
        print("[%s] %-14s %s" % (time.strftime("%H:%M:%S"), ph, detail), flush=True)

    r = relay.add_login(a.email, a.vault, os.path.expanduser("~/.local/share/claude-relay/logins"),
                        authorizer=lambda url, email: authorize(url, email, say=say, timeout=a.timeout), timeout=a.timeout + 60, status=say)
    print(json.dumps({k: v for k, v in r.items() if k != "url"}))
    return 0 if r.get("ok") else 1


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
