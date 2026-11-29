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

Both recordings are painted by the app itself with sample data (`ClaudeRelay.exe --demo-shot=DIR`, no window and no WSL), three states each.

<table>
  <tr>
    <td width="50%"><img src="docs/preview/relay-commits.gif" alt="Commits: two waiting cards, one approved, one rejected"></td>
    <td width="50%"><img src="docs/preview/relay-communication.gif" alt="Claude communication: sessions around you, messages waiting, then cleared"></td>
  </tr>
  <tr>
    <td>Commits: a waiting card is approved, the next one rejected.</td>
    <td>Claude communication: the held messages are accepted one by one.</td>
  </tr>
</table>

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
- The previews above come from the app's own demo mode with sample data; the other tabs are checked by running the app.
- Account swapping and sign-in automation depend on the CLI's current login flow and can break when it changes.
