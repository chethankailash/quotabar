#!/usr/bin/env bash
# Render the QuotaBar extension in a private headless GNOME Shell and save screenshots.
# Usage: scripts/preview-extension.sh OUT_DIR [prefer-dark|prefer-light] [QUOTABAR_STATE_DIR]
# Env: QB_SHOT_TEXT_SCALE=2 renders with 200% text scaling.
# Nothing touches the running desktop: own D-Bus session, in-memory GSettings, own data dir.
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
out="$(mkdir -p "$1" && cd "$1" && pwd)"; scheme="${2:-prefer-dark}"; state="${3:-}"
rm -f "$out"/*.png "$out"/{done,error.txt,stacking.txt,drag.txt,tree.txt}

glib-compile-schemas "$root/gnome-extension/quotabar@quotabar.local/schemas"
share="$(mktemp -d)"
# Private runtime dir: the shell writes a crash-guard file (gnome-shell-disable-extensions) and a
# Wayland socket there. Sharing the real one could put the desktop session in safe mode.
runtime="$(mktemp -d)"; chmod 700 "$runtime"
cleanup() {
  # Session services (document portal, gvfs) may still hold FUSE mounts in the runtime dir.
  for _ in 1 2 3 4 5; do
    for m in "$runtime/doc" "$runtime/gvfs"; do
      mountpoint -q "$m" 2>/dev/null && { fusermount3 -uz "$m" 2>/dev/null || fusermount -uz "$m" 2>/dev/null || true; }
    done
    rm -rf "$share" "$runtime" 2>/dev/null && break
    sleep 1
  done
}
trap cleanup EXIT
mkdir -p "$share/gnome-shell/extensions" "$share/gnome-shell/modes"
cp -r "$root/gnome-extension/quotabar@quotabar.local" "$share/gnome-shell/extensions/"
cp -r "$root/scripts/preview/qb-shot@quotabar.local" "$share/gnome-shell/extensions/"
cp "$root/scripts/preview/modes/qbtest.json" "$share/gnome-shell/modes/"

env_args=(XDG_DATA_DIRS="$share:/usr/local/share:/usr/share" GSETTINGS_BACKEND=memory
          XDG_RUNTIME_DIR="$runtime"
          QB_SHOT_OUT="$out" QB_SHOT_SCHEME="$scheme" QB_SHOT_TEXT_SCALE="${QB_SHOT_TEXT_SCALE:-1}" QB_SHOT_STACKING="${QB_SHOT_STACKING:-0}" QB_SHOT_DEBUG="${QB_SHOT_DEBUG:-0}" QB_SHOT_DRAG="${QB_SHOT_DRAG:-0}"
          PATH="$root/target/release:$HOME/.local/bin:/usr/local/bin:/usr/bin:/bin")
if [[ -z "$state" ]]; then
  # Snapshot of the real readings, marked as just fetched, so the preview never starts
  # `codex app-server` (in the private session it would trigger a keyring unlock prompt).
  state="$runtime/qb-state"; mkdir -m 700 "$state"
  real="${XDG_STATE_HOME:-$HOME/.local/state}/quotabar"
  cp "$real"/claude.json "$real"/codex.json "$state"/ 2>/dev/null || true
  printf '{"at":%s,"outcome":"ok"}' "$(date +%s)" > "$state/codex.attempt.json"
fi
env_args+=(QUOTABAR_STATE_DIR="$state")

# Session bus with no activatable services: nothing auto-starts (no keyring prompt that would
# dim the screenshots, no document portal or gvfs FUSE mounts).
mkdir -p "$runtime/no-services"
cat > "$runtime/bus.conf" <<CONF
<!DOCTYPE busconfig PUBLIC "-//freedesktop//DTD D-Bus Bus Configuration 1.0//EN"
 "http://www.freedesktop.org/standards/dbus/1.0/busconfig.dtd">
<busconfig>
  <type>session</type>
  <listen>unix:dir=$runtime</listen>
  <servicedir>$runtime/no-services</servicedir>
  <policy context="default">
    <allow send_destination="*" eavesdrop="true"/>
    <allow eavesdrop="true"/>
    <allow own="*"/>
  </policy>
</busconfig>
CONF
env "${env_args[@]}" dbus-run-session --config-file="$runtime/bus.conf" -- gnome-shell --headless --wayland --no-x11 \
    --virtual-monitor 1600x900 --mode=qbtest >"$out/shell.log" 2>&1 &
pid=$!
for _ in $(seq 1 90); do
  [[ -e "$out/done" || -e "$out/error.txt" ]] && break
  kill -0 "$pid" 2>/dev/null || break
  sleep 1
done
pkill -TERM -P "$pid" 2>/dev/null || true; kill "$pid" 2>/dev/null || true; wait "$pid" 2>/dev/null || true
if [[ -e "$out/done" ]]; then echo "ok: $out/panel.png $out/menu.png"; else
  echo "preview failed"; cat "$out/error.txt" 2>/dev/null; grep -iE "quotabar|qb-shot|error|JS" "$out/shell.log" | tail -20; exit 1; fi
