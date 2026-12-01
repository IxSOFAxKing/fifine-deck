# update.ps1 - run by the plugin itself to install a downloaded update.
# Closes the Fifine software, swaps in the new plugin files, and opens the Fifine software again.
# Your buttons and their settings live in the Fifine software's profiles, not in here, so they aren't touched.
param(
    [Parameter(Mandatory = $true)][string]$Zip,
    [Parameter(Mandatory = $true)][string]$PluginDir,
    [Parameter(Mandatory = $true)][int]$PluginPid,
    [switch]$Detached
)

# The plugin may run inside a job that dies with the Fifine software. Relaunch this script through WMI
# so it keeps running after we close the Fifine software, and copy it out of the plugin folder first.
if (-not $Detached) {
    $work0 = Join-Path $env:TEMP 'AdamDeckUpdate'
    New-Item -ItemType Directory -Force -Path $work0 | Out-Null
    $copy = Join-Path $work0 'update.ps1'
    Copy-Item $PSCommandPath $copy -Force
    $cmd = "powershell.exe -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File `"$copy`" -Zip `"$Zip`" -PluginDir `"$PluginDir`" -PluginPid $PluginPid -Detached"
    Invoke-CimMethod -ClassName Win32_Process -MethodName Create -Arguments @{ CommandLine = $cmd } | Out-Null
    exit
}

$ErrorActionPreference = 'Stop'
$work = Join-Path $env:TEMP 'AdamDeckUpdate'
$log = Join-Path $work 'update.log'
New-Item -ItemType Directory -Force -Path $work | Out-Null
function Log($m) { Add-Content -Path $log -Value ("{0:HH:mm:ss}  {1}" -f (Get-Date), $m) }

try {
    Log "Updating from $Zip into $PluginDir"

    # The Fifine software is the program that started the plugin
    $app = $null
    $parentId = (Get-CimInstance Win32_Process -Filter "ProcessId=$PluginPid").ParentProcessId
    if ($parentId) { $app = Get-Process -Id $parentId -ErrorAction SilentlyContinue }
    if (-not $app -or -not $app.Path) {
        $app = Get-Process | Where-Object { $_.Path -and ($_.Path -match 'StreamDock|FIFINE|HotSpot') -and $_.Path -notmatch '\.sdPlugin\\' } | Select-Object -First 1
    }
    $appPath = if ($app) { $app.Path } else { $null }
    Log "Fifine software: $appPath"

    # Unpack the new version
    $unpack = Join-Path $work 'new'
    if (Test-Path $unpack) { Remove-Item $unpack -Recurse -Force }
    Expand-Archive -Path $Zip -DestinationPath $unpack -Force
    $src = Get-ChildItem $unpack -Directory -Filter '*.sdPlugin' | Select-Object -First 1
    if (-not $src) { throw "No .sdPlugin folder in the download" }

    # Close the Fifine software (this also stops the plugin), then make sure the plugin is gone
    if ($app) { Stop-Process -Id $app.Id -Force -ErrorAction SilentlyContinue }
    Wait-Process -Id $PluginPid -Timeout 10 -ErrorAction SilentlyContinue
    Stop-Process -Id $PluginPid -Force -ErrorAction SilentlyContinue
    Start-Sleep -Milliseconds 800

    # Keep a copy of the current version, just in case
    $backup = Join-Path $work 'previous'
    if (Test-Path $backup) { Remove-Item $backup -Recurse -Force }
    Copy-Item $PluginDir $backup -Recurse -Force

    Copy-Item (Join-Path $src.FullName '*') $PluginDir -Recurse -Force
    Log "Files replaced"
}
catch {
    Log "FAILED: $_"
}
finally {
    if ($appPath) { Start-Process -FilePath $appPath; Log "Restarted the Fifine software" }
}
