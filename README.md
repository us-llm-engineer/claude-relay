# Claude Relay

A Windows desktop utility (WinForms, built with the C# compiler that ships with Windows) plus a background process in WSL. It watches a developer's Claude Code sessions and puts the decisions that need a human in one place: usage and account limits, grant requests from agents, commit approvals, MCP server health and message traffic between sessions.

## What it does

| Area | What you see | What it does |
|---|---|---|
| Chat | A live local session | Types into a running session from the desktop |
| Usage and Tokens | Rolling usage, 10-minute roll-ups | Polls usage once a minute, swaps the signed-in account at 97 % of a limit |
| Network | DNS, connect, TLS and first-byte latency every 30 s | Raises an incident when the path to the API degrades |
| Incidents | Warn and critical events | Windows balloon toasts only for new warn or critical incidents |
| Grants | Dials for pending access and code requests | An agent files a request; the human grants or rejects it in the app, and the answer returns to the agent as an alert |
| Commits | One card per commit an agent wants to make, with filters by project, session, state and text | A commit is held until the human approves it; Approve and Reject ask for confirmation first |
| Claude communication | Who talked to whom, as cards and a live ticker | Shows message traffic between sessions of one project |
| Harness | Live feed, MCP server list, restart timings | Shows what the surrounding tooling did and why a call was refused |

Only the visible tab paints and fetches its own data. The app only observes and sends; everything it shows is written by the background process.

## Visualizations

Every picture is painted by the app itself from sample data: the Commits and Communication states with `ClaudeRelay.exe --demo-shot=DIR`, the Harness and Monitoring tabs with `ClaudeRelay.exe --demo-data=DIR --tab=NAME --shot=FILE` (no live session, no WSL; every name and address in the data is invented, see [Demo data](#demo-data)).

<table>
  <tr>
    <td width="50%"><img src="docs/preview/relay-harness.gif" alt="Claude harness: requests, signed install, live feed, MCP servers, with the detail drawers"></td>
    <td width="50%"><img src="docs/preview/relay-commits.gif" alt="Commits: two waiting cards, one approved, one rejected"></td>
  </tr>
  <tr>
    <td>Harness: a grant request waits for the human, then the Requests, Live feed and MCP server drawers open.</td>
    <td>Commits: a waiting card is approved, the next one rejected.</td>
  </tr>
  <tr>
    <td width="50%"><img src="docs/preview/relay-monitor-usage.gif" alt="Monitoring: usage windows and burn rate, then the token traffic of a day"></td>
    <td width="50%"><img src="docs/preview/relay-monitor-network.gif" alt="Monitoring: API latency probes, then the incident list"></td>
  </tr>
  <tr>
    <td>Monitoring, Usage and Tokens: the 5-hour and weekly windows with the burn rate, and a day of token traffic in 10-minute buckets.</td>
    <td>Monitoring, Network and Incidents: first-byte and connect latency per probe, and the warn and critical incidents they raised.</td>
  </tr>
  <tr>
    <td width="50%"><img src="docs/preview/relay-communication.gif" alt="Claude communication: sessions around you, messages waiting, then cleared"></td>
    <td width="50%"></td>
  </tr>
  <tr>
    <td>Claude communication: the held messages are accepted one by one.</td>
    <td></td>
  </tr>
</table>

### Grant requests

An agent that needs something outside its allowance (a web domain, typing into a terminal, a code change) files a request instead of doing it. Only the human decides, and the decision that changes something needs the sudo password, typed in a terminal and never into the app.

<table>
  <tr>
    <td width="50%"><img src="docs/preview/relay-grant-notify.gif" alt="A notification announces the request, a click opens the Harness tab and the request details"></td>
    <td width="50%"><img src="docs/preview/relay-grant-decide.gif" alt="Grant opens a terminal for the sudo password; Reject is one click; both end up under DECIDED"></td>
  </tr>
  <tr>
    <td>Push notification: a request is filed, Windows shows a balloon (title, kind and value, reason, "Click to Grant or Reject"), and a click opens the Harness tab and the Requests drawer.</td>
    <td>Accept or reject: <b>Grant</b> opens a terminal that asks for the sudo password, then <code>g</code> for the request; <b>Reject</b> is quiet (no password). Both end under DECIDED.</td>
  </tr>
  <tr>
    <td width="50%"><img src="docs/preview/relay-autogrant.gif" alt="Auto-grant for one hour: the tile shows the end time and a counter, every approval is a notification and a Live feed entry"></td>
    <td width="50%"></td>
  </tr>
  <tr>
    <td>Auto-grant: <b>Auto-grant 1 hour</b> asks for the sudo password once and opens a window in which every request is approved at once; the tile shows when it ends and how many it approved, each approval is announced and kept in the Live feed. A request that would change the auto-grant itself still waits for the human. <b>Auto-grant off</b> closes the window.</td>
    <td></td>
  </tr>
</table>

The notification balloons are drawn by Windows, which an offscreen render cannot capture; in these animations they are drawn on top of the screenshot with the exact title and text the app sets (`ShowBalloonTip` in `app/Program.cs`). Everything else is the app's own painting from the `waiting`, `granted`, `rejected` and `autogrant` scenarios of the demo data. No grant is made against a real system.

The Harness tab names the tools of the author's own setup (for example the sealed hook files and the research-assistant counter); they are labels in the app, not something the sample data adds.

## Demo data

`scripts/demo/make_demo_data.py OUTDIR [SCENARIO]` writes `state.json` and `harness.json` in the shapes the background process produces, built with this repository's own `accounts`, `usage` and `watch` modules: three example accounts, two hours of usage samples, a day of token traffic, three hours of network probes with one outage and one latency spike, five incidents, a grant request in one of four states (`SCENARIO` = `waiting`, `granted`, `rejected` or `autogrant`), MCP server ages and restart timings. Times are relative to now. Then:

```cmd
ClaudeRelay.exe --demo-data=C:\path\to\OUTDIR --tab=Harness --shot=harness.png
```

`--demo-data` makes every `Wsl.Call` read `<first word>.json` from that folder, skips the installer and the event pipe, and never starts the background process, so the window can be shown or photographed on a machine without WSL or any Claude Code session.

## Architecture

```mermaid
flowchart LR
  subgraph Windows
    APP[ClaudeRelay.exe<br/>WinForms, hand-painted]
  end
  subgraph WSL
    CC[Claude Code sessions] -->|usage, events, requests| RD[relayd.py<br/>user unit claude-relayd]
    RD --> ST[(state files<br/>~/.local/share/claude-relay)]
    RL[relay.py<br/>command-line entry points]
  end
  APP -->|reads| ST
  APP -->|calls| RL
  APP -->|request files| RQ[requests/ folder]
  RQ --> RD
```

The background process owns all data: it polls usage once a minute, measures the network path every 30 seconds, watches the session files and writes the state files. The app only observes and sends: it reads those files, calls `relay.py` for commands, and answers a grant request, a held commit or a held message by dropping a request file that the background process picks up. The app keeps no state of its own.

## Layout

| Path | What |
|---|---|
| `app/Program.cs` | The whole Windows app: custom-painted controls, one file, C# 5 syntax |
| `relay/relayd.py` | The background process (systemd user unit `claude-relayd`) |
| `relay/relay.py` | Data collection and the command-line entry points the app calls |
| `relay/usage.py`, `accounts.py`, `watch.py`, `ctrlb.py`, `browser_login.py` | Usage polling, account vault and failover, file watching, terminal control, sign-in helper |
| `relay/test_*.py` | Python tests (pytest) |
| `scripts/cd/` | Continuous-delivery stages: doctor, static checks, build, test, smoke, ship |
| `Makefile`, `build.sh` | `make ci` runs every stage; `make ship` swaps the running app |

State lives in `~/.local/share/claude-relay/` (`state.json`, `events.jsonl`, `tokens.jsonl`, `buckets.json`, `netlog.jsonl`, `incidents.json`, `vault/` with mode 0600, `requests/` where the app drops request files).

## Requirements

- Windows 10 or 11 with the in-box .NET Framework compiler (`csc.exe`, v4.0.30319).
- WSL with Python 3, `pytest`, systemd user units enabled and `loginctl enable-linger` for the user.
- A signed-in Claude Code CLI in WSL. The account roster is read from `~/.claude/mcp-servers/claude-in-gcp/group_1.accounts.json` (see the sibling `claude-in-gcp` repository) or from a roster file you name; the built-in default lists example addresses only.

## Build, run, test

```bash
./build.sh                      # WSL: writes C:\ClaudeRelay\ClaudeRelay.exe
export RELAY_DESKTOP_DIR="/mnt/c/Users/<you>/Desktop/Claude Relay"   # where `make ship` copies the exe
python3 -m pytest -q relay/     # Python tests
make ci                         # doctor, static, build, test (count floor), smoke
ClaudeRelay.exe --selftest      # live check on Windows
```

Notes on the tests:
- Two tests read a real Claude Code home (`test_manage_allowlist.py::test_the_read_only_projects_listing_is_allowed`, `test_more.py::test_live_biggest_transcript_reads_fast_and_survives_garbage`) and fail in an empty home. On a machine with at least one session they pass.
- The full run (`python3 -m pytest -q relay/`) includes live and stress tests and needs passwordless `sudo` for the injection tests. `test_autogrant.py` also reads a password from the terminal. Run these only on a machine you set up for it.
- The Makefile's `test` stage runs the three fast files (`test_billing.py`, `test_ctrlb.py`, `test_resume.py`) with a minimum count of 20 tests.

For development screenshots the app accepts `--tab=Network|Tokens|...` and `--scroll=N`.

## Deployment

`relay-cd.path` (a systemd user unit, no git hook) fires when `main` moves and runs `scripts/cd/pipeline.sh`. The pipeline runs `make ci`, then `make ship`: swap the executable, keep one instance, roll back if the new one does not start. Events are appended to `~/.claude/state/relay-cd.jsonl`. Re-ship by hand with `scripts/cd/pipeline.sh --force`.

## Limitations

- Windows plus WSL only. The build and the swap use `csc.exe` and `cmd.exe` through WSL interop.
- The app is one large source file with hand-painted controls. That keeps the build dependency-free but makes layout changes slow.
- The previews above come from the app's own demo modes with sample data; the Chat and Codebase tabs have no preview and are checked by running the app.
- Account swapping and sign-in automation depend on the CLI's current login flow and can break when it changes.
