#!/usr/bin/env bash
# Install the QuotaBar CLI and GNOME Shell extension for the current user (no root).
#   - ~/.local/bin/quotabar -> target/release/quotabar   (symlink, so rebuilds apply)
#   - ~/.local/share/gnome-shell/extensions/quotabar@quotabar.local -> gnome-extension/...
#   - adds the extension to org.gnome.shell enabled-extensions
# On Wayland, GNOME Shell only discovers a new extension at the next login.
# Options: --with-desktop-widget (also turn the desktop widget on), --uninstall
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
uuid="quotabar@quotabar.local"
ext_dir="$HOME/.local/share/gnome-shell/extensions/$uuid"
bin_link="$HOME/.local/bin/quotabar"

if [[ "${1:-}" == "--uninstall" ]]; then
  gnome-extensions disable "$uuid" 2>/dev/null || true
  [[ -L "$ext_dir" ]] && rm "$ext_dir"
  [[ -L "$bin_link" && "$(readlink "$bin_link")" == "$root/target/release/quotabar" ]] && rm "$bin_link"
  echo "Removed the extension link and CLI link. Claude Code settings are unchanged;"
  echo "run 'quotabar setup claude --undo' first if you want that removed too."
  exit 0
fi

cargo build --release --manifest-path "$root/Cargo.toml" >/dev/null
glib-compile-schemas --strict "$root/gnome-extension/$uuid/schemas"

mkdir -p "$HOME/.local/bin" "$(dirname "$ext_dir")"
if [[ -e "$bin_link" && ! -L "$bin_link" ]]; then
  echo "refusing to replace $bin_link (not a symlink)"; exit 1
fi
ln -sfn "$root/target/release/quotabar" "$bin_link"
if [[ -e "$ext_dir" && ! -L "$ext_dir" ]]; then
  echo "refusing to replace $ext_dir (not a symlink)"; exit 1
fi
ln -sfn "$root/gnome-extension/$uuid" "$ext_dir"

# Enable without depending on the running shell having discovered it yet.
current="$(gsettings get org.gnome.shell enabled-extensions)"
if [[ "$current" != *"'$uuid'"* ]]; then
  if [[ "$current" == "@as []" || "$current" == "[]" ]]; then
    gsettings set org.gnome.shell enabled-extensions "['$uuid']"
  else
    gsettings set org.gnome.shell enabled-extensions "${current%]*}, '$uuid']"
  fi
fi

if [[ "${1:-}" == "--with-desktop-widget" ]]; then
  gsettings --schemadir "$root/gnome-extension/$uuid/schemas" \
    set org.gnome.shell.extensions.quotabar desktop-widget true
  echo "Desktop widget turned on."
fi

echo "Installed. CLI: $bin_link"
echo "Extension: $ext_dir"
if gnome-extensions info "$uuid" >/dev/null 2>&1; then
  gnome-extensions enable "$uuid" && echo "Enabled in the running shell."
else
  echo "Log out and back in to load it (Wayland cannot reload GNOME Shell in place)."
fi
