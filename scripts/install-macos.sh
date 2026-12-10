#!/usr/bin/env bash
# Install the QuotaBar CLI and menu bar app for the current macOS user (no root).
#   - ~/.local/bin/quotabar -> target/release/quotabar   (symlink, so rebuilds apply)
#   - ~/Applications/QuotaBar.app                         (menu bar app, ad-hoc signed)
# Options: --uninstall, --no-open (do not launch the app afterwards)
# Requires macOS 13+, Xcode Command Line Tools (swift) and Rust (cargo).
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
app="$HOME/Applications/QuotaBar.app"
bin_link="$HOME/.local/bin/quotabar"
bundle_id="local.quotabar.menu"

[[ "$(uname -s)" == "Darwin" ]] || { echo "This script is for macOS; use scripts/install-extension.sh on GNOME." >&2; exit 1; }

if [[ "${1:-}" == "--uninstall" ]]; then
  pkill -x QuotaBarMenu 2>/dev/null || true
  [[ -d "$app" ]] && rm -rf "$app"
  [[ -L "$bin_link" && "$(readlink "$bin_link")" == "$root/target/release/quotabar" ]] && rm "$bin_link"
  echo "Removed QuotaBar.app and the CLI link. Claude Code settings are unchanged;"
  echo "run 'quotabar setup claude --undo' first if you want that removed too."
  exit 0
fi

echo "Building the CLI…"
cargo build --release --manifest-path "$root/Cargo.toml"
mkdir -p "$(dirname "$bin_link")"
ln -sfn "$root/target/release/quotabar" "$bin_link"

echo "Building the menu bar app…"
pkg="$root/macos/QuotaBarMenu"
swift build -c release --package-path "$pkg"
exe="$(swift build -c release --package-path "$pkg" --show-bin-path)/QuotaBarMenu"
version="$(sed -n 's/^version = "\(.*\)"/\1/p' "$root/Cargo.toml" | head -1)"

pkill -x QuotaBarMenu 2>/dev/null || true
rm -rf "$app"
mkdir -p "$app/Contents/MacOS" "$app/Contents/Resources"
cp "$exe" "$app/Contents/MacOS/QuotaBarMenu"
cp "$pkg"/Resources/*.png "$app/Contents/Resources/"
cat > "$app/Contents/Info.plist" <<EOF
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleIdentifier</key><string>$bundle_id</string>
  <key>CFBundleName</key><string>QuotaBar</string>
  <key>CFBundleDisplayName</key><string>QuotaBar</string>
  <key>CFBundleExecutable</key><string>QuotaBarMenu</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>CFBundleShortVersionString</key><string>$version</string>
  <key>CFBundleVersion</key><string>$version</string>
  <key>LSMinimumSystemVersion</key><string>13.0</string>
  <key>LSUIElement</key><true/>
  <key>NSHighResolutionCapable</key><true/>
</dict>
</plist>
EOF
# Ad-hoc signature: enough to run locally and to register as a login item.
codesign --force --sign - "$app"

echo
echo "Installed:"
echo "  CLI  $bin_link"
echo "  App  $app"
case ":$PATH:" in *":$HOME/.local/bin:"*) ;; *) echo "  (add ~/.local/bin to your PATH to use 'quotabar' in a terminal)";; esac
echo
echo "Connect Claude Code (preview first, then apply):"
echo "  quotabar setup claude && quotabar setup claude --apply"

if [[ "${1:-}" != "--no-open" ]]; then
  open "$app"
fi
