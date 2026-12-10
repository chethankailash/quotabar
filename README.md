# QuotaBar — CLI proof of concept

Read-only CLI that shows how much Claude Code and Codex allowance is left and when each
window resets. It is the "engineering discovery milestone" from `QuotaBar_SRS.pdf` (page 11).

## Build

    cargo build --release        # binary: target/release/quotabar
    cargo test
    swift test --package-path macos/QuotaBarMenu   # macOS app logic (macOS only)

## Use

    quotabar setup claude          # preview the Claude Code settings change
    quotabar setup claude --apply  # write it (backup made, only "statusLine" touched)
    quotabar status                # human view
    quotabar status --line         # one line, for Waybar/Polybar/tmux
    quotabar status --json         # stable JSON
    quotabar status --refresh      # ask Codex again now, even after a recent failure
    quotabar setup claude --undo   # remove QuotaBar's statusLine
    quotabar purge --yes           # delete all local state

Exit codes: `0` fresh, `2` partial/stale/waiting, `1` failure.

## How it works

Claude Code pipes its status JSON to `quotabar hook claude` after each response. QuotaBar keeps
only `rate_limits.five_hour` / `seven_day` (used %, reset epoch) and the Claude Code version.
Paths, session ids and everything else are discarded.

For Codex, `quotabar status` starts the installed `codex app-server`, sends `initialize` and
`account/rateLimits/read` (nothing else), and stops it again. Each quota pool and window is kept
separately. The account id, credit balance and stderr are discarded. A good read is reused for
30 s; after a failure QuotaBar waits 2 min, and 15 min after a rejected login, before asking again
(`--refresh` overrides, but never more often than every 30 s).

State lives in `$XDG_STATE_HOME/quotabar` (default `~/.local/state/quotabar`), directory 0700,
files 0600. Override with `QUOTABAR_STATE_DIR`.

- `claude.json`, `codex.json` — latest sample per provider
- `codex.attempt.json` — time and outcome of the last Codex read, for backoff
- `history.jsonl` — one line per sample (numbers only), rotated at 5 MiB. This is the PoC's
  evidence log: use it to see how often data is fresh during a normal day.

Samples older than 5 minutes are shown as **stale**. After a forecast reset time passes without
a new observation, the window shows **reset pending**.

## Known limits

- Data only updates while a Claude Code session is active. Usage on claude.ai is not seen until
  the next Claude Code response.
- Rate limits are only reported for Pro/Max/Ultra subscribers.
- Codex numbers are for Codex. ChatGPT web usage limits are not exposed by any official interface.
- The Codex protocol was verified against codex-cli 0.175.0 (`codex app-server generate-json-schema`).
  Re-check it when Codex updates.

## Evaluating freshness

    # gaps between Claude observations, in minutes (Codex is read on demand, so skip it)
    jq -r 'select(.provider == "claude") | .observed_at' ~/.local/state/quotabar/history.jsonl \
      | awk 'NR>1{printf "%.0f\n", ($1-p)/60} {p=$1}' | sort -n | uniq -c

## GNOME Shell extension

`gnome-extension/quotabar@quotabar.local` (GNOME Shell 50). The panel shows each provider's logo
and the percentage left in its tightest window; the popup has a card per provider with gradient
bars, reset times, live countdowns, plan and status, and a link to the provider's usage page.
Light and dark stylesheets; sizes are in `em`, so text scaling works.

The extension only runs `quotabar status --json`. It never contacts a provider itself.
Claude updates arrive through a file monitor on the state directory; Codex is polled every 120 s
and when the menu opens.

    scripts/install-extension.sh                        # link CLI + extension, enable (log in again on Wayland)
    scripts/install-extension.sh --with-desktop-widget  # same, and turn the desktop widget on
    scripts/install-extension.sh --uninstall

### Desktop widget

Turn it on with "Show on desktop" in the panel menu. Two layouts: **compact** (a ring per provider
with its logo, the tightest window's percentage and countdown) and **detailed** (a ring per window
with reset times). Drag it with the left mouse button (the position is saved and kept on screen);
right-click for layout, refresh, reset position and hide.

Wayland does not let normal windows pin themselves to the desktop, so the widget is drawn by the
shell: above the wallpaper and the Desktop Icons window, below every application window.

Preview without touching the desktop (private headless shell, D-Bus session, runtime dir and
in-memory settings):

    scripts/preview-extension.sh /tmp/qb-shots prefer-dark
    scripts/preview-extension.sh /tmp/qb-shots prefer-light /path/to/fixture-state
    QB_SHOT_TEXT_SCALE=2 scripts/preview-extension.sh /tmp/qb-shots
    QB_SHOT_DRAG=1 QB_SHOT_STACKING=1 scripts/preview-extension.sh /tmp/qb-shots   # input + stacking checks

Without a state directory the preview uses a snapshot of your readings and never starts Codex.

Logos are copied from the vendors' installed packages (Anthropic's Claude Code VS Code extension
and OpenAI's ChatGPT/Codex VS Code extension) for local use. Check both brand guidelines before
any public distribution (SRS page 11).

## macOS menu bar app

`macos/QuotaBarMenu` is a SwiftUI menu bar app for macOS 13 or later. The menu bar shows each
provider's logo and the percentage left in its tightest window. Clicking it opens a popover with
the same cards as the GNOME menu: bars, reset times, live countdowns, plan, status, a usage link,
and an "Open at login" switch. Like the extension, it only runs `quotabar status --json`.
Claude updates arrive through a watcher on the state directory; Codex is read every 120 s and
when the popover opens.

Requires Xcode Command Line Tools (`xcode-select --install`) and Rust.

    scripts/install-macos.sh               # build CLI + app, link ~/.local/bin/quotabar, install ~/Applications/QuotaBar.app, open it
    scripts/install-macos.sh --uninstall
    quotabar setup claude --apply          # connect Claude Code, as on Linux

The state directory is the same as on Linux (`~/.local/state/quotabar`). Apps started from
Finder get a minimal `PATH`, so the app adds `~/.local/bin`, `~/.cargo/bin`, `/opt/homebrew/bin`
and `/usr/local/bin` when it runs the CLI, which lets the CLI find `codex` and `node`.

### Desktop widget (macOS)

Turn it on with "Show on desktop" in the popover. It has the same two layouts as on GNOME:
**compact** (a ring per provider with its logo, the tightest window's percentage and countdown)
and **detailed** (a ring per window with reset times). Drag it with the left mouse button (the
position is saved and kept on screen); right-click for layout, refresh, reset position and hide.

It is a window drawn by the menu bar app on every Space, above the desktop icons and below all
application windows. It is not a WidgetKit widget, so it does not appear in "Edit Widgets".

The app is ad-hoc signed for local use, not notarized. Develop with
`swift test --package-path macos/QuotaBarMenu`; to run the bare binary with logos, set
`QUOTABAR_ICON_DIR=macos/QuotaBarMenu/Resources`.
