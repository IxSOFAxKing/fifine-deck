# startup-order.ps1 - start the Fifine software AFTER Twinkle Tray, Deskmate and SteelSeries GG when Windows starts.
#
# Run once in PowerShell (with the Fifine software, Twinkle Tray, Deskmate and SteelSeries GG all open):
#     irm https://raw.githubusercontent.com/IxSOFAxKing/fifine-deck/main/startup-order.ps1 | iex
# To undo it:
#     $DeckUndo = 1; irm https://raw.githubusercontent.com/IxSOFAxKing/fifine-deck/main/startup-order.ps1 | iex
#
# What it does:
#   1. Turns off the Fifine software's own "start with Windows" entry, the same way Task Manager's
#      Startup apps page does (so you can see it and switch it back there).
#   2. Adds a hidden startup item that waits until those programs are running, gives Twinkle Tray a few
#      seconds to find the monitors, then opens the Fifine software. It never waits more than 90 seconds.

& {   # everything runs in its own scope, so nothing is left behind in your PowerShell window
$ErrorActionPreference = 'Stop'
$dir      = Join-Path $env:APPDATA 'SonarOSD'
$waiter   = Join-Path $dir 'start-deck.ps1'
$launcher = Join-Path $dir 'start-deck.vbs'
$record   = Join-Path $dir 'startup-order.txt'      # which Fifine startup entries we switched off (for undo)
$startup  = [Environment]::GetFolderPath('Startup')
$shortcut = Join-Path $startup 'Deck Tools - start Fifine.lnk'
$approvedOff = [byte[]](3,0,0,0,0,0,0,0,0,0,0,0)    # what Task Manager writes for "Disabled"
$approvedOn  = [byte[]](2,0,0,0,0,0,0,0,0,0,0,0)    # ... and for "Enabled"
$pattern = 'StreamDock|FIFINE'

function Say($m, $c = 'Gray') { Write-Host $m -ForegroundColor $c }

function Set-Approved($root, $sub, $name, [byte[]]$value) {
    $key = "$root\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\$sub"
    if (-not (Test-Path $key)) { New-Item -Path $key -Force | Out-Null }
    Set-ItemProperty -Path $key -Name $name -Value $value -Type Binary
}

# ---------------------------------------------------------------- undo
if ($DeckUndo) {
    Remove-Variable DeckUndo -ErrorAction SilentlyContinue
    if (Test-Path $shortcut) { Remove-Item $shortcut -Force; Say "Removed the startup item." }
    foreach ($f in $waiter, $launcher) { if (Test-Path $f) { Remove-Item $f -Force } }
    if (Test-Path $record) {
        foreach ($line in Get-Content $record) {
            $p = $line -split "`t"
            if ($p.Count -lt 3) { continue }
            try { Set-Approved $p[0] $p[1] $p[2] $approvedOn; Say "Switched the Fifine software's own startup back on ($($p[2]))." 'Green' }
            catch { Say "Couldn't switch '$($p[2])' back on. Turn it on in Task Manager > Startup apps." 'Yellow' }
        }
        Remove-Item $record -Force
    }
    Say "Done. The Fifine software will start with Windows the way it did before." 'Green'
    return
}

# ---------------------------------------------------------------- 1. find the Fifine software
$app = Get-Process | Where-Object { $_.Path -and ($_.Path -match $pattern) -and ($_.Path -notmatch '\.sdPlugin\\') } |
       Sort-Object { $_.Path.Length } | Select-Object -First 1
$appPath = if ($app) { $app.Path } else { $null }

# Its startup entries: Run keys and Startup folder shortcuts that point at it
$entries = @()
$runKeys = @(
    @{ Root = 'HKCU:'; Path = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run';             Sub = 'Run' },
    @{ Root = 'HKLM:'; Path = 'HKLM:\Software\Microsoft\Windows\CurrentVersion\Run';             Sub = 'Run' },
    @{ Root = 'HKLM:'; Path = 'HKLM:\Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Run'; Sub = 'Run32' }
)
foreach ($k in $runKeys) {
    if (-not (Test-Path $k.Path)) { continue }
    $props = Get-ItemProperty -Path $k.Path
    foreach ($p in $props.PSObject.Properties) {
        if ($p.Name -like 'PS*') { continue }
        if ("$($p.Value)" -match $pattern) {
            $entries += @{ Root = $k.Root; Sub = $k.Sub; Name = $p.Name; What = "$($p.Value)" }
            if (-not $appPath) {
                $m = [regex]::Match("$($p.Value)", '"([^"]+\.exe)"|(\S+\.exe)')
                if ($m.Success) { $appPath = if ($m.Groups[1].Value) { $m.Groups[1].Value } else { $m.Groups[2].Value } }
            }
        }
    }
}
$shell = New-Object -ComObject WScript.Shell
foreach ($folder in @(@{ Path = $startup; Root = 'HKCU:' }, @{ Path = [Environment]::GetFolderPath('CommonStartup'); Root = 'HKLM:' })) {
    if (-not (Test-Path $folder.Path)) { continue }
    foreach ($lnk in Get-ChildItem $folder.Path -Filter '*.lnk') {
        if ($lnk.Name -eq 'Deck Tools - start Fifine.lnk') { continue }
        $target = $shell.CreateShortcut($lnk.FullName).TargetPath
        if ("$target $($lnk.Name)" -match $pattern) {
            $entries += @{ Root = $folder.Root; Sub = 'StartupFolder'; Name = $lnk.Name; What = $target }
            if (-not $appPath -and $target -like '*.exe') { $appPath = $target }
        }
    }
}

if (-not $appPath -or -not (Test-Path $appPath)) {
    Say "Couldn't find the Fifine software. Open it, then run this again." 'Red'
    return
}
Say "Fifine software: $appPath"

# ---------------------------------------------------------------- 2. what to wait for (only what's on this PC)
$names = (Get-Process).ProcessName
$waitFor = [ordered]@{}
if ($names -match '^Twinkle Tray$')  { $waitFor['Twinkle Tray']   = '^Twinkle Tray$' }  else { Say "Twinkle Tray isn't running right now, so it won't be waited for." 'Yellow' }
if ($names -match 'deskmate')        { $waitFor['Deskmate']       = 'deskmate' }        else { Say "Deskmate isn't running right now, so it won't be waited for." 'Yellow' }
if ($names -match '^SteelSeriesGG')  { $waitFor['SteelSeries GG'] = '^SteelSeriesGG' }  else { Say "SteelSeries GG isn't running right now, so it won't be waited for." 'Yellow' }
$waitLines = ($waitFor.GetEnumerator() | ForEach-Object { "    '$($_.Key)' = '$($_.Value)'" }) -join "`r`n"

# ---------------------------------------------------------------- 3. the waiter
New-Item -ItemType Directory -Force -Path $dir | Out-Null
$appLiteral = $appPath -replace "'", "''"
@"
# start-deck.ps1 - made by startup-order.ps1. Opens the Fifine software once these programs are running.
`$App = '$appLiteral'
`$WaitFor = [ordered]@{
$waitLines
}
`$log = Join-Path `$env:TEMP 'AdamDeckStartup.log'
function Log(`$m) { Add-Content -Path `$log -Value ("{0:yyyy-MM-dd HH:mm:ss}  {1}" -f (Get-Date), `$m) }

Log "Windows started: waiting for `$((`$WaitFor.Keys) -join ', ')"
`$deadline = (Get-Date).AddSeconds(90)
`$seen = @{}
while ((Get-Date) -lt `$deadline -and `$seen.Count -lt `$WaitFor.Count) {
    `$names = (Get-Process).ProcessName
    foreach (`$k in @(`$WaitFor.Keys)) {
        if (-not `$seen[`$k] -and (`$names -match `$WaitFor[`$k])) { `$seen[`$k] = `$true; Log "`$k is running" }
    }
    if (`$seen.Count -lt `$WaitFor.Count) { Start-Sleep -Seconds 2 }
}
foreach (`$k in @(`$WaitFor.Keys)) { if (-not `$seen[`$k]) { Log "`$k didn't start within 90 seconds: opening the Fifine software anyway" } }

# Twinkle Tray needs a few seconds after it starts to find the monitors
Start-Sleep -Seconds 8

if (Get-Process | Where-Object { `$_.Path -eq `$App }) { Log "the Fifine software is already running"; exit }
Start-Process -FilePath `$App -WorkingDirectory (Split-Path `$App)
Log "opened the Fifine software"
"@ | Set-Content -Path $waiter -Encoding UTF8

# a tiny launcher so no PowerShell window flashes at sign-in
$waiterVbs = $waiter -replace '"', '""'
"CreateObject(""WScript.Shell"").Run ""powershell.exe -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File """"$waiterVbs"""""", 0, False" |
    Set-Content -Path $launcher -Encoding ASCII

$lnk = $shell.CreateShortcut($shortcut)
$lnk.TargetPath = Join-Path $env:WINDIR 'System32\wscript.exe'
$lnk.Arguments = "`"$launcher`""
$lnk.WorkingDirectory = $dir
$lnk.Description = 'Opens the Fifine software after Twinkle Tray, Deskmate and SteelSeries GG'
$lnk.Save()
Say "Added the startup item: it waits for $((@($waitFor.Keys)) -join ', ') and then opens the Fifine software." 'Green'

# ---------------------------------------------------------------- 4. switch off the Fifine software's own startup
$done = @()
$manual = @()
foreach ($e in $entries) {
    try {
        Set-Approved $e.Root $e.Sub $e.Name $approvedOff
        $done += "$($e.Root)`t$($e.Sub)`t$($e.Name)"
        Say "Switched off the Fifine software's own startup entry ($($e.Name))." 'Green'
    }
    catch { $manual += $e.Name }
}
if ($done.Count) { Add-Content -Path $record -Value $done }
if ($manual.Count) {
    Say "One more step: open Task Manager > Startup apps and set '$($manual -join "', '")' to Disabled." 'Yellow'
    Say "(Windows only lets an administrator change that one from here.)" 'Yellow'
}
if (-not $entries.Count) {
    Say "The Fifine software's own startup entry wasn't found. If it still opens by itself at sign-in," 'Yellow'
    Say "turn off its start-with-Windows option in its settings, or in Task Manager > Startup apps." 'Yellow'
}
Say "Done. After the next restart you can check what happened in %TEMP%\AdamDeckStartup.log" 'Green'
}
