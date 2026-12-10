# QuotaBar

See how much of your **Claude Code** and **OpenAI Codex** usage limits you have left, and when
each limit resets, from your menu bar, your desktop or the terminal.

- **Linux (GNOME):** panel indicator, popup and an optional desktop widget
- **macOS:** menu bar app and an optional desktop widget
- **Anywhere:** a small CLI with human, one-line and JSON output for scripts and status bars

<p align="center">
  <img src="docs/screenshots/gnome-menu.png" alt="QuotaBar popup on GNOME showing Claude and Codex usage cards" width="300">
  &nbsp;
  <img src="docs/screenshots/widget-detailed.png" alt="Detailed desktop widget with one ring per limit" width="300">
</p>
<p align="center">
  <img src="docs/screenshots/widget-compact.png" alt="Compact desktop widget" width="420">
</p>

```console
$ quotabar status
Claude  ·  fresh, observed 0s ago via claude-code-statusline
  5-hour   75% left  ████████░░  resets 14:50 (in 1h 53m)
  7-day    86% left  █████████░  resets Fri 11 Dec 14:00 (in 1d 1h)
Codex (plus)  ·  fresh, observed 0s ago via codex-app-server
  5-hour   43% left  ████░░░░░░  resets 14:32 (in 1h 36m)
  7-day    80% left  ████████░░  resets Thu 17 Dec 02:40 (in 6d 13h)
```

## Why it is safe to run

- **Read-only.** QuotaBar never sends prompts or uses your allowance. It only reads the
  rate-limit numbers that Claude Code and Codex already report.
- **No network access of its own**, and no accounts or API keys. Everything stays on your machine.
- **Keeps only numbers.** From Claude Code it keeps the used percentage and reset time of each
  limit, plus the Claude Code version. Paths, session ids, prompts and everything else are
  dropped. From Codex it drops the account id and credit balance.
- **Private state.** Files live in `~/.local/state/quotabar` (folder `0700`, files `0600`), and
  `quotabar purge --yes` deletes them all.

## Requirements

| | Needed |
|---|---|
| Claude | [Claude Code](https://code.claude.com) on a Pro or Max subscription (limits are not reported when you use an API key) |
| Codex | The [Codex CLI](https://github.com/openai/codex), signed in with ChatGPT (`codex login`) |
| Build | [Rust](https://rustup.rs) 1.85 or newer |
| Linux UI | GNOME Shell 50 |
| macOS UI | macOS 13 or newer and Xcode Command Line Tools (`xcode-select --install`) |

You only need the tools you use. With only Claude Code or only Codex installed, QuotaBar shows
just that one.

## Install

```bash
git clone https://github.com/chethankailash/quotabar.git
cd quotabar
```

### Linux (GNOME)

```bash
scripts/install-extension.sh                        # CLI + GNOME extension
scripts/install-extension.sh --with-desktop-widget  # same, with the desktop widget turned on
```

This builds the CLI, links it to `~/.local/bin/quotabar`, and links and enables the extension.
On Wayland, **log out and back in** once so GNOME Shell loads the new extension.

### macOS

```bash
scripts/install-macos.sh
```

This builds the CLI, links it to `~/.local/bin/quotabar`, installs `~/Applications/QuotaBar.app`
and opens it. Turn on **Open at login** in its menu if you want it to start automatically. The app
is signed only for your own machine (not notarized), which is fine for apps you build yourself.

### CLI only (any Linux or macOS)

```bash
cargo install --path .     # installs quotabar into ~/.cargo/bin
```

Make sure `~/.local/bin` (or `~/.cargo/bin`) is on your `PATH`.

## Connect your tools

**Claude Code** reports limits through its status line. Let QuotaBar receive them:

```bash
quotabar setup claude           # shows the change to ~/.claude/settings.json
quotabar setup claude --apply   # makes it, after backing up the file
```

QuotaBar changes only the `statusLine` setting. If you already have your own status line, it
leaves it alone and prints how to forward the data from your script instead. Send any message in
Claude Code and the numbers appear.

**Codex** needs no setup. QuotaBar asks the installed `codex` for its rate limits when needed.
If it says you are signed out, run `codex login`.

## Use

### Menu bar and panel

The panel (GNOME) or menu bar (macOS) shows each tool's logo and the percentage left in its
tightest limit. It turns amber below 20% and red below 10%. Click it for a card per tool with
bars, reset times, live countdowns, plan, status and a link to the tool's usage page.

### Desktop widget

Turn it on with **Show on desktop** in the menu. It sits above the wallpaper and below your
windows.

- **Compact** layout: a ring per tool with the tightest limit and its countdown.
- **Detailed** layout: a ring per limit with reset times.
- **Drag** it with the left mouse button; the position is remembered.
- **Right-click** to switch layout, refresh, reset its position or hide it.

### Terminal

```bash
quotabar status                     # human-readable view
quotabar status --line              # one line, for Waybar, Polybar, tmux, SwiftBar…
quotabar status --json              # stable JSON for scripts
quotabar status --refresh           # ask Codex again now instead of reusing the last reading
quotabar status --provider claude   # one tool only
```

Exit codes: `0` all data fresh, `2` partial, stale or waiting, `1` nothing could be read.

Example for tmux:

```tmux
set -g status-right '#(quotabar status --line)'
set -g status-interval 60
```

### Status meanings

| Status | Meaning |
|---|---|
| **Live** | Read within the last 5 minutes |
| **Idle** | The last reading is older. Claude updates only while you use Claude Code |
| **Reset pending** | The reset time has passed, but no new reading has confirmed it yet |
| **Waiting** | Installed, but no reading yet |
| **Signed out** | Run `codex login` (or sign in to Claude Code) |

## Uninstall

```bash
quotabar setup claude --undo               # remove the Claude Code status line
quotabar purge --yes                       # delete stored readings
scripts/install-extension.sh --uninstall   # Linux
scripts/install-macos.sh --uninstall       # macOS
```

## Troubleshooting

- **Claude shows "Waiting" or "Idle".** Claude Code sends limits only after a response, and only
  on subscription plans. Run `quotabar setup claude --apply`, then send a message.
- **Codex shows "not installed" in the macOS app but works in a terminal.** The app looks for
  `codex` on your `PATH` plus `~/.local/bin`, `~/.cargo/bin`, `/opt/homebrew/bin` and
  `/usr/local/bin`. Link it into one of those.
- **"QuotaBar CLI not found" in the menu.** Put `quotabar` in `~/.local/bin` (the install scripts
  do this).
- **The GNOME extension does not appear.** Log out and back in, then check
  `gnome-extensions info quotabar@quotabar.local`.

## Known limits

- Claude numbers update only while a Claude Code session is active. Usage on claude.ai shows up
  after your next Claude Code response.
- Codex numbers cover Codex only. ChatGPT chat usage is not exposed by any official interface.
- The Codex protocol was checked against codex-cli 0.175.0. A future Codex update may change it.
- The GNOME extension targets GNOME Shell 50. Other desktops can use `quotabar status --line`.

## How it works

Claude Code pipes its status JSON to `quotabar hook claude` after each response, and QuotaBar
stores the rate-limit part. For Codex, `quotabar status` briefly starts `codex app-server`, asks
for `account/rateLimits/read`, and stops it again. A good reading is reused for 30 seconds. After
a failure it waits 2 minutes (15 minutes after a rejected login) before asking again.

The GNOME extension and the macOS app never contact anything themselves. They run
`quotabar status --json`, watch the state folder for new Claude readings, and re-read Codex every
2 minutes and when you open the menu.

```
src/                 Rust CLI (status, hook, setup, purge)
gnome-extension/     GNOME Shell extension (panel, popup, desktop widget)
macos/QuotaBarMenu/  Swift package: macOS menu bar app and desktop widget
scripts/             install, uninstall and screenshot helpers
```

## Development

```bash
cargo test                                          # CLI
cargo clippy --all-targets -- -D warnings
swift test --package-path macos/QuotaBarMenu        # macOS app logic (on a Mac)
scripts/preview-extension.sh /tmp/qb-shots          # GNOME screenshots in a private headless shell
```

Set `QUOTABAR_STATE_DIR` to point every part at a different state folder, which is handy for
testing.

Issues and pull requests are welcome.

## License

[MIT](LICENSE)

QuotaBar is an independent project, not affiliated with or endorsed by Anthropic or OpenAI.
Claude and Claude Code are trademarks of Anthropic. OpenAI and Codex are trademarks of OpenAI.
The logos are used only to identify each tool.
