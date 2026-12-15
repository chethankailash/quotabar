# QuotaBar

See how much of your **Claude Code** and **OpenAI Codex** usage limits you have left, and when
each limit resets, from your menu bar, your desktop or the terminal.

- **Linux (GNOME):** panel indicator, popup and an optional desktop widget
- **macOS:** menu bar app and an optional desktop widget
- **Windows:** tray icon, popup and an optional desktop widget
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
- **Private state.** Files live in `~/.local/state/quotabar` (folder `0700`, files `0600`), or
  `%LOCALAPPDATA%\quotabar` on Windows (private to your account), and `quotabar purge --yes`
  deletes them all.

## Requirements

| | Needed |
|---|---|
| Claude | [Claude Code](https://code.claude.com) on a Pro or Max subscription (limits are not reported when you use an API key). The CLI or the Claude desktop app's Claude Code both work |
| Codex | The [Codex CLI](https://github.com/openai/codex), signed in with ChatGPT (`codex login`) |
| Build | [Rust](https://rustup.rs) 1.87 or newer (on Windows also the Microsoft C++ Build Tools) |
| Linux UI | GNOME Shell 50 |
| macOS UI | macOS 13 or newer and Xcode Command Line Tools (`xcode-select --install`) |
| Windows UI | Windows 10 or 11 and the [.NET 10 SDK](https://dot.net) |

You only need the tools you use. With only Claude Code or only Codex installed, QuotaBar shows
just that one.

## Install

On Linux and macOS, clone the repository, then follow your platform's section. On Windows,
follow the [Windows](#windows) steps, which start with the prerequisites.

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

### Windows

Works on Windows 10 and 11, with no administrator rights needed for QuotaBar itself.

**1. Install the prerequisites** (once). In PowerShell:

```powershell
winget install Git.Git                    # to clone the repository (skip if you have git)
# C++ build tools: Rust uses Microsoft's linker (skip if Visual Studio has "Desktop development with C++")
winget install Microsoft.VisualStudio.2022.BuildTools --override "--quiet --wait --add Microsoft.VisualStudio.Workload.VCTools --includeRecommended"
winget install Rustlang.Rustup            # Rust (cargo)
winget install Microsoft.DotNet.SDK.10    # .NET 10 SDK, for the tray app
```

Without `winget` (it comes with **App Installer** from the Microsoft Store), use the installers
from [git-scm.com](https://git-scm.com), [rustup.rs](https://rustup.rs) and [dot.net](https://dot.net).

**2. Open a new PowerShell window** so it sees the updated `PATH`, and check that these work:

```powershell
git --version
cargo --version
dotnet --version    # 10.x
```

**3. Clone and install:**

```powershell
git clone https://github.com/chethankailash/quotabar.git
cd quotabar
scripts\install-windows.ps1                      # CLI + tray app
scripts\install-windows.ps1 -WithDesktopWidget   # same, with the desktop widget turned on
```

This builds the CLI and copies it to `%USERPROFILE%\.local\bin\quotabar.exe` (and adds that
folder to your user `PATH`; pass `-NoPath` to skip). It also installs the tray app to
`%LOCALAPPDATA%\Programs\QuotaBar`, adds a Start menu shortcut and starts it. Turn on
**Start with Windows** in its menu if you want it to start automatically. If PowerShell refuses
to run the script, run `Set-ExecutionPolicy -Scope Process Bypass` in that window first.

Windows hides new tray icons at first: drag QuotaBar out of the **^** overflow onto the taskbar,
or turn it on in **Settings > Personalization > Taskbar > Other system tray icons**.

**4. Open another new PowerShell window** (so `quotabar` is on your `PATH`) and
[connect your tools](#connect-your-tools).

### CLI only (any Linux, macOS or Windows)

```bash
cargo install --path .     # installs quotabar into ~/.cargo/bin
```

Make sure `~/.local/bin` (or `~/.cargo/bin`) is on your `PATH`.

On Windows, Codex installed with npm (`codex.cmd`) and Claude Code's native `claude.exe` are both
found on `PATH`.

## Connect your tools

**Claude Code** reports limits through its status line. Let QuotaBar receive them:

```bash
quotabar setup claude           # shows the change to ~/.claude/settings.json
quotabar setup claude --apply   # makes it, after backing up the file
```

The file is `%USERPROFILE%\.claude\settings.json` on Windows, or the folder in `CLAUDE_CONFIG_DIR`
if you set it. QuotaBar changes only the `statusLine` setting. If you already have your own status
line, it leaves it alone and prints how to forward the data from your script instead. Running
`setup claude` again is safe: it says when QuotaBar's status line is already in place.

Then start a **new** Claude Code session and send any message; the numbers appear after its
response. Until then Claude shows as **Waiting**. That includes the Claude Code built into the
Claude desktop app, which QuotaBar recognizes by its settings folder even though no `claude`
command is on your `PATH`.

**Codex** needs no setup. QuotaBar asks the installed `codex` for its rate limits when needed.
If it says you are signed out, run `codex login`.

**Check it works:** `quotabar status` should list each tool you use. Claude shows **Live** once
Claude Code has answered a message, and Codex as soon as it is signed in.

## Update

Pull the latest version and run the install script again. It rebuilds and replaces the CLI and
the app, and keeps your settings and Claude Code connection:

```bash
git pull
scripts/install-extension.sh     # Linux
scripts/install-macos.sh         # macOS
scripts\install-windows.ps1      # Windows (PowerShell)
```

## Use

### Menu bar and panel

The panel (GNOME) or menu bar (macOS) shows each tool's logo and the percentage left in its
tightest limit. It turns amber below 20% and red below 10%. Click it for a card per tool with
bars, reset times, live countdowns, plan, status and a link to the tool's usage page.

On Windows the tray icon is a ring showing the lowest percentage left across your tools, in the
same colors. Hover it for every tool's numbers, left-click for the cards, right-click for a menu.

### Desktop widget

Turn it on with **Show on desktop** in the menu. It sits above the wallpaper and below your
windows. (On Windows, **Show desktop** (Win+D) hides it along with your windows. Click any window or
the taskbar to bring it back.)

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

Run the first two lines before the install script's uninstall, which removes the `quotabar`
command:

```bash
quotabar setup claude --undo               # remove the Claude Code status line
quotabar purge --yes                       # delete stored readings
scripts/install-extension.sh --uninstall   # Linux
scripts/install-macos.sh --uninstall       # macOS
scripts\install-windows.ps1 -Uninstall     # Windows (PowerShell)
```

## Troubleshooting

- **"cargo was not found" or "dotnet was not found" (Windows).** Install the prerequisites listed
  under [Windows](#windows), then open a new PowerShell window. If `cargo` is still missing, add
  `%USERPROFILE%\.cargo\bin` to your `PATH` or sign out and back in.
- **"link.exe not found" while building (Windows).** The Microsoft C++ Build Tools are missing or
  did not finish installing; run the Build Tools `winget` command again.
- **Claude shows "Waiting" or "Idle".** Claude Code sends limits only after a response, and only
  on subscription plans. Run `quotabar setup claude --apply`, start a new Claude Code session, then
  send a message.
- **Claude shows "not installed".** QuotaBar found neither a `claude` command on your `PATH` nor a
  Claude Code settings folder (`~/.claude`, or `CLAUDE_CONFIG_DIR`). Start Claude Code once, then run
  `quotabar setup claude --apply`.
- **Codex shows "not installed" in the macOS app but works in a terminal.** The app looks for
  `codex` on your `PATH` plus `~/.local/bin`, `~/.cargo/bin`, `/opt/homebrew/bin` and
  `/usr/local/bin`. Link it into one of those.
- **"QuotaBar CLI not found" in the menu.** Put `quotabar` in `~/.local/bin` (the install scripts
  do this). On Windows that is `%USERPROFILE%\.local\bin\quotabar.exe`, or set `QUOTABAR_CLI` to
  its full path.
- **Claude stays "Waiting" on Windows.** Check that the `statusLine` command in
  `%USERPROFILE%\.claude\settings.json` runs in a terminal: QuotaBar writes it with forward slashes
  (`C:/Users/you/.local/bin/quotabar.exe hook claude`) so that it works whichever shell Claude Code
  uses.
- **No QuotaBar icon in the Windows taskbar.** Look in the **^** overflow next to the clock, or
  start **QuotaBar** from the Start menu. Only one copy runs at a time.
- **PowerShell says running scripts is disabled.** Run `Set-ExecutionPolicy -Scope Process Bypass`
  in that window, then run the install script again.
- **The GNOME extension does not appear.** Log out and back in, then check
  `gnome-extensions info quotabar@quotabar.local`.

## Known limits

- Claude numbers update only while a Claude Code session is active. Usage on claude.ai shows up
  after your next Claude Code response.
- Codex numbers cover Codex only. ChatGPT chat usage is not exposed by any official interface.
- The Codex protocol was checked against codex-cli 0.175.0. A future Codex update may change it.
- The GNOME extension targets GNOME Shell 50. Other desktops can use `quotabar status --line`.
- The Windows desktop widget is a window on the desktop, not a Windows 11 Widgets board widget
  (that board accepts only signed, Store-packaged apps).

## How it works

Claude Code pipes its status JSON to `quotabar hook claude` after each response, and QuotaBar
stores the rate-limit part. For Codex, `quotabar status` briefly starts `codex app-server`, asks
for `account/rateLimits/read`, and stops it again. A good reading is reused for 30 seconds. After
a failure it waits 2 minutes (15 minutes after a rejected login) before asking again.

The GNOME extension and the macOS and Windows apps never contact anything themselves. They run
`quotabar status --json`, watch the state folder for new Claude readings, and re-read Codex every
2 minutes and when you open the menu.

```
src/                 Rust CLI (status, hook, setup, purge)
gnome-extension/     GNOME Shell extension (panel, popup, desktop widget)
macos/QuotaBarMenu/  Swift package: macOS menu bar app and desktop widget
windows/             .NET: Windows tray app and desktop widget (WPF), with QuotaBar.Core and its tests
scripts/             install, uninstall and screenshot helpers
```

## Development

```bash
cargo test                                          # CLI
cargo clippy --all-targets -- -D warnings
swift test --package-path macos/QuotaBarMenu        # macOS app logic (on a Mac)
dotnet test windows/QuotaBar.Core.Tests             # Windows app logic (any OS)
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
