<#
.SYNOPSIS
Puts this Windows account back to "Pointling was never here", so the next Setup.exe is a true first install.

.DESCRIPTION
1. Quits Pointling.
2. Moves %APPDATA%\Clicky (the config, guide progress, conversation history, memory and config backups) to
   %USERPROFILE%\Pointling reset backups\<date-time>. Nothing in it is deleted: copy clicky.config.json back to see the old
   settings (its API keys still decrypt for this Windows account). -Purge deletes the folder instead.
3. Uninstalls Pointling (Velopack's own quiet uninstall: the app folder, the Start menu shortcut and "Start with Windows").
   -KeepInstalled skips this and wipes only the state.
4. Deletes logs, Foundry's app data, bench turns, the guide event log and debug screenshots.
5. Removes the "Start with Windows" entry and the taskbar's remembered tray-icon placement for every Pointling or Clicky
   exe, so the new icon starts in the hidden-icons flyout like a new user's.

Kept unless asked: downloaded models (%LOCALAPPDATA%\Clicky\models; -Models deletes that default folder, never a custom
modelsFolder), meeting notes and %USERPROFILE%\Clicky Jobs. Never touched: Claude and Codex CLI sign-ins, Woof's Python,
Windows' microphone permission entries.

.EXAMPLE
.\reset-pointling.ps1 -WhatIf      # list every step, change nothing
.\reset-pointling.ps1              # back up, uninstall, wipe
.\reset-pointling.ps1 -Models      # also delete the default models folder, to test first-run downloads
#>
[CmdletBinding(SupportsShouldProcess, ConfirmImpact = 'High')]
param(
    [switch]$KeepInstalled,
    [switch]$Models,
    [switch]$Purge
)
$ErrorActionPreference = 'Stop'

$roaming = Join-Path $env:APPDATA 'Clicky'
$local = Join-Path $env:LOCALAPPDATA 'Clicky'
$uninstallKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\PointlingApp'
$runKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
$trayKey = 'HKCU:\Control Panel\NotifyIconSettings'

function Remove-IfThere([string]$path) {
    if ((Test-Path -LiteralPath $path) -and $PSCmdlet.ShouldProcess($path, 'Delete')) { Remove-Item -LiteralPath $path -Recurse -Force }
}

# 1. Quit: the single-instance mutex and the open log file would block the rest.
$running = Get-Process -Name Pointling, Clicky, Clicky.Windows -ErrorAction SilentlyContinue
if ($running -and $PSCmdlet.ShouldProcess(($running.Name | Sort-Object -Unique) -join ', ', 'Stop process')) {
    $running | Stop-Process -Force
    $running | Wait-Process -Timeout 10 -ErrorAction SilentlyContinue
}

# 2. Back up (or purge) the settings folder.
if (Test-Path -LiteralPath $roaming) {
    if ($Purge) { Remove-IfThere $roaming }
    else {
        $backup = Join-Path $env:USERPROFILE ("Pointling reset backups\" + (Get-Date -Format 'yyyyMMdd-HHmmss'))
        if ($PSCmdlet.ShouldProcess("$roaming -> $backup", 'Move settings to backup')) {
            New-Item -ItemType Directory -Force -Path (Split-Path $backup) | Out-Null
            Move-Item -LiteralPath $roaming -Destination $backup
            Write-Host "Settings backed up to $backup (clicky.config.json is inside)."
        }
    }
}

# 3. Uninstall with Velopack's quiet uninstaller; it runs Pointling's own uninstall hook too.
if (-not $KeepInstalled -and (Test-Path $uninstallKey)) {
    $quiet = (Get-ItemProperty $uninstallKey).QuietUninstallString
    if ($quiet -match '^"([^"]+)"\s*(.*)$' -and $PSCmdlet.ShouldProcess($quiet, 'Uninstall Pointling')) {
        Start-Process -FilePath $Matches[1] -ArgumentList $Matches[2] -Wait
    }
}

# 4. Local state; the models folder only with -Models.
Remove-IfThere (Join-Path $local 'logs')
Get-ChildItem -LiteralPath $local -Directory -Filter 'logs-archive-*' -ErrorAction SilentlyContinue | ForEach-Object { Remove-IfThere $_.FullName }
foreach ($name in 'foundry', 'turns', 'guide') { Remove-IfThere (Join-Path $local $name) }
Remove-IfThere (Join-Path $env:TEMP 'Clicky')
if ($Models) { Remove-IfThere (Join-Path $local 'models') }

# 5. Registry: Start with Windows, and the taskbar's memory of each Pointling/Clicky tray icon.
if ((Get-ItemProperty $runKey -ErrorAction SilentlyContinue).Pointling -and $PSCmdlet.ShouldProcess("$runKey\Pointling", 'Remove value')) {
    Remove-ItemProperty -Path $runKey -Name Pointling
}
Get-ChildItem $trayKey -ErrorAction SilentlyContinue |
    Where-Object { (Get-ItemProperty $_.PSPath).ExecutablePath -match '\\(Pointling|Clicky)\.exe$' } |
    ForEach-Object { if ($PSCmdlet.ShouldProcess($_.Name, 'Forget tray icon placement')) { Remove-Item $_.PSPath -Recurse } }

Write-Host 'Done. Run PointlingApp-win-Setup.exe for a first install.'
