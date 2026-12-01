# install.ps1 - installs (or reinstalls) Deck Tools into the Fifine / StreamDock software.
#
# Run in PowerShell:
#   irm https://raw.githubusercontent.com/IxSOFAxKing/fifine-deck/main/install.ps1 | iex
#
# It downloads the latest release, closes the Fifine software, replaces the old "Sonar Deck" and
# "HA Deck" plugins with the combined one (a backup is kept), and opens the Fifine software again.
# Your buttons keep working: every button type kept its original ID.

$ErrorActionPreference = 'Stop'
$repo = 'IxSOFAxKing/fifine-deck'
$plugins = Join-Path $env:APPDATA 'HotSpot\StreamDock\plugins'
$target = Join-Path $plugins 'com.adam.halight.sdPlugin'
$old = @('com.adam.sonardeck.sdPlugin', 'com.adam.halight.sdPlugin')

Write-Host "Deck Tools installer" -ForegroundColor Cyan
if (-not (Test-Path $plugins)) { throw "Couldn't find $plugins. Is the Fifine software installed?" }

# 1. Download the latest release
$rel = Invoke-RestMethod "https://api.github.com/repos/$repo/releases/latest" -Headers @{ 'User-Agent' = 'AdamDeck-installer' }
$asset = $rel.assets | Where-Object name -eq 'AdamDeck.zip' | Select-Object -First 1
if (-not $asset) { throw "The latest release has no AdamDeck.zip" }
$work = Join-Path $env:TEMP 'AdamDeckInstall'
if (Test-Path $work) { Remove-Item $work -Recurse -Force }
New-Item -ItemType Directory -Path $work | Out-Null
$zip = Join-Path $work 'AdamDeck.zip'
Write-Host "Downloading $($rel.tag_name)..."
Invoke-WebRequest $asset.browser_download_url -OutFile $zip -UseBasicParsing -Headers @{ 'User-Agent' = 'AdamDeck-installer' }
Expand-Archive $zip -DestinationPath (Join-Path $work 'new') -Force
$src = Get-ChildItem (Join-Path $work 'new') -Directory -Filter '*.sdPlugin' | Select-Object -First 1

# 2. Find the Fifine software: it's the program that runs our plugins
$app = $null
$child = Get-CimInstance Win32_Process | Where-Object { $_.Name -in 'SonarDeck.exe', 'HALight.exe', 'AdamDeck.exe' } | Select-Object -First 1
if ($child) { $app = Get-Process -Id $child.ParentProcessId -ErrorAction SilentlyContinue }
if (-not $app) {
    $app = Get-Process | Where-Object { $_.Path -and ($_.Path -match 'StreamDock|FIFINE|HotSpot') -and $_.Path -notmatch '\.sdPlugin\\' } | Select-Object -First 1
}
$appPath = if ($app) { $app.Path } else { $null }

if ($app) {
    Write-Host "Closing the Fifine software..."
    Stop-Process -Id $app.Id -Force
} else {
    Read-Host "Couldn't find the Fifine software running. Close it fully (including the tray icon), then press Enter"
}
Get-Process -Name 'SonarDeck', 'HALight', 'AdamDeck' -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Seconds 1

# 3. Back up the old plugins and put the new one in place
$backup = Join-Path $env:APPDATA ("HotSpot\StreamDock\plugin-backup-" + (Get-Date -Format 'yyyyMMdd-HHmmss'))
New-Item -ItemType Directory -Path $backup | Out-Null
foreach ($name in $old) {
    $p = Join-Path $plugins $name
    if (Test-Path $p) { Move-Item $p (Join-Path $backup $name) }
}
Copy-Item $src.FullName $target -Recurse
Write-Host "Installed to $target" -ForegroundColor Green
Write-Host "Old plugins backed up to $backup"

# 4. Open the Fifine software again
if ($appPath) { Start-Process $appPath; Write-Host "Reopened the Fifine software." }
else { Write-Host "Open the Fifine software again to finish." }
Write-Host "Done. From now on, updates install from the deck itself (add the 'Deck Update' key)." -ForegroundColor Cyan
