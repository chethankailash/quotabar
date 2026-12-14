# Install the QuotaBar CLI and tray app for the current Windows user (no administrator rights).
#   - %USERPROFILE%\.local\bin\quotabar.exe          (CLI, copied from target\release)
#   - %LOCALAPPDATA%\Programs\QuotaBar\              (tray app and desktop widget)
#   - Start menu shortcut "QuotaBar"
# Options: -Uninstall, -NoLaunch, -WithDesktopWidget, -NoPath (do not add the CLI folder to PATH)
# Requires Windows 10 or 11, Rust (cargo) and the .NET 10 SDK (dotnet).
[CmdletBinding()]
param(
    [switch]$Uninstall,
    [switch]$NoLaunch,
    [switch]$WithDesktopWidget,
    [switch]$NoPath
)
$ErrorActionPreference = 'Stop'

if ($env:OS -ne 'Windows_NT') {
    Write-Error 'This script is for Windows; use scripts/install-extension.sh on GNOME or scripts/install-macos.sh on macOS.'
}

$root = Split-Path -Parent $PSScriptRoot
$binDir = Join-Path $env:USERPROFILE '.local\bin'
$cli = Join-Path $binDir 'quotabar.exe'
$appDir = Join-Path $env:LOCALAPPDATA 'Programs\QuotaBar'
$appExe = Join-Path $appDir 'QuotaBarTray.exe'
$shortcut = Join-Path ([Environment]::GetFolderPath('Programs')) 'QuotaBar.lnk'
$settingsKey = 'HKCU:\Software\QuotaBar'
$runKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'

function Stop-TrayApp {
    Get-Process -Name 'QuotaBarTray' -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep -Milliseconds 300
}

if ($Uninstall) {
    Stop-TrayApp
    if (Test-Path $appDir) { Remove-Item -Recurse -Force $appDir }
    if (Test-Path $shortcut) { Remove-Item -Force $shortcut }
    if (Test-Path $cli) { Remove-Item -Force $cli }
    Remove-ItemProperty -Path $runKey -Name 'QuotaBar' -ErrorAction SilentlyContinue
    if (Test-Path $settingsKey) { Remove-Item -Recurse -Force $settingsKey }
    Write-Host 'Removed the QuotaBar app, its settings, the Start menu shortcut and the CLI.'
    Write-Host "Usage data in $env:LOCALAPPDATA\quotabar was kept; 'quotabar purge --yes' deletes it"
    Write-Host '(run that before uninstalling). Claude Code settings are unchanged; run'
    Write-Host "'quotabar setup claude --undo' first if you want that removed too."
    exit 0
}

foreach ($tool in 'cargo', 'dotnet') {
    if (-not (Get-Command $tool -ErrorAction SilentlyContinue)) {
        Write-Error "$tool was not found. Install Rust from https://rustup.rs and the .NET 10 SDK from https://dot.net."
    }
}

Write-Host '==> Building the CLI'
cargo build --release --locked --manifest-path (Join-Path $root 'Cargo.toml')
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host '==> Building the tray app'
Stop-TrayApp
dotnet publish (Join-Path $root 'windows\QuotaBar\QuotaBar.csproj') -c Release -o $appDir --nologo
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

New-Item -ItemType Directory -Force -Path $binDir | Out-Null
Copy-Item -Force (Join-Path $root 'target\release\quotabar.exe') $cli

if (-not $NoPath) {
    $userPath = [Environment]::GetEnvironmentVariable('Path', 'User')
    $parts = @()
    if ($userPath) { $parts = $userPath.Split(';') | Where-Object { $_ } }
    if ($parts -notcontains $binDir) {
        [Environment]::SetEnvironmentVariable('Path', (($parts + $binDir) -join ';'), 'User')
        Write-Host "Added $binDir to your user PATH (new terminals pick it up)."
    }
}

$shell = New-Object -ComObject WScript.Shell
$lnk = $shell.CreateShortcut($shortcut)
$lnk.TargetPath = $appExe
$lnk.WorkingDirectory = $appDir
$lnk.Description = 'Claude Code and Codex usage limits'
$lnk.Save()

if ($WithDesktopWidget) {
    New-Item -Path $settingsKey -Force | Out-Null
    Set-ItemProperty -Path $settingsKey -Name 'DesktopWidget' -Value '1'
}

Write-Host ''
Write-Host 'Installed:'
Write-Host "  CLI  $cli"
Write-Host "  App  $appExe (Start menu: QuotaBar)"
Write-Host ''
Write-Host 'Connect Claude Code (preview first, then apply):'
Write-Host '  quotabar setup claude; quotabar setup claude --apply'
Write-Host ''
Write-Host 'Windows may hide new tray icons: drag QuotaBar from the ^ overflow onto the taskbar, or'
Write-Host 'turn it on in Settings > Personalization > Taskbar > Other system tray icons.'

if (-not $NoLaunch) {
    Start-Process -FilePath $appExe
}
