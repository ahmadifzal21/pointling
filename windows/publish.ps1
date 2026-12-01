<#
Publishes Clicky as a framework-dependent Release folder plus a hashed rollback zip (#36).
Usage, from anywhere:
  pwsh -File windows/publish.ps1            # windows\publish\<sha>\ and releases\Clicky-Windows-<sha>.zip (+ .sha256)
  pwsh -File windows/publish.ps1 -Smoke     # then launch a copy twice (default speech model, then Whisper) and check it
  pwsh -File windows/publish.ps1 -Giveaway  # self-contained, for a PC without .NET: publish\<sha>-selfcontained\ + zip

The daily app runs from windows\publish\<sha>\Clicky.exe. A folder or zip that already exists for this commit is reused.
-Smoke needs Clicky quit (it is single-instance) and moves the mouse to quit each run from the tray.
#>
param([switch]$Smoke, [switch]$Giveaway)
$ErrorActionPreference = 'Stop'

$windowsDir = $PSScriptRoot
$repoDir = Split-Path $windowsDir
# A build from uncommitted code would be labelled with a commit it doesn't match.
$dirty = git -C $repoDir status --porcelain -- windows/Clicky.Windows CREDITS.md LICENSE LICENSE-APACHE
if ($dirty) { throw "Commit or stash these first; the publish is named after the commit:`n$($dirty -join "`n")" }
$sha = (git -C $repoDir rev-parse --short HEAD).Trim()
$suffix = if ($Giveaway) { '-selfcontained' } else { '' }
$publishDir = Join-Path $windowsDir "publish\$sha$suffix"
$zipPath = Join-Path $repoDir "releases\Clicky-Windows-$sha$suffix.zip"
# Clicky is a personal product: never write it into an employer's OneDrive.
foreach ($path in $publishDir, $zipPath) { if ($path -match 'OneDrive') { throw "Refusing to write under OneDrive: $path" } }

if (-not (Test-Path (Join-Path $publishDir 'Clicky.exe'))) {
    $selfContained = if ($Giveaway) { 'true' } else { 'false' }
    dotnet publish (Join-Path $windowsDir 'Clicky.Windows\Clicky.Windows.csproj') -c Release -o $publishDir --self-contained $selfContained -nologo
    if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed.' }
}
if (-not (Test-Path $zipPath)) {
    New-Item -ItemType Directory -Force (Split-Path $zipPath) | Out-Null
    Compress-Archive -Path (Join-Path $publishDir '*') -DestinationPath $zipPath
    $hash = (Get-FileHash $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
    "$hash  $(Split-Path $zipPath -Leaf)" | Set-Content -Encoding ascii "$zipPath.sha256"
}
Write-Output "Published $publishDir"
Write-Output "Rollback zip $zipPath"
if (-not $Smoke) { return }

$verify = Join-Path $repoDir '.claude\skills\verify-clicky-windows\clicky-verify.ps1'
# The verify skill is local tooling (.claude/ is git-ignored), so a fresh clone can publish but not smoke-test.
if (-not (Test-Path $verify)) { throw "-Smoke needs the local verify-clicky-windows skill at $verify." }
$verifyState = Join-Path $env:TEMP 'clicky-verify\current.json'
$dumpFolders = @(Join-Path $env:LOCALAPPDATA 'CrashDumps')
$werDumpFolder = (Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\Windows Error Reporting\LocalDumps\Clicky.exe' -ErrorAction SilentlyContinue).DumpFolder
if ($werDumpFolder) { $dumpFolders += [Environment]::ExpandEnvironmentVariables($werDumpFolder) }
function Get-DumpCount { @($dumpFolders | Where-Object { Test-Path $_ } | ForEach-Object { Get-ChildItem $_ -File }).Count }
$dumpsBefore = Get-DumpCount

# One launch: copy the folder, start it with $configPath beside the exe, wait for $required log lines, check where the
# native DLLs came from, quit from the tray.
function Test-Launch([string]$name, [string]$configPath, [string[]]$required) {
    $failures = @()
    try {
        & $verify start -AppFrom $publishDir -ConfigFrom $configPath | Out-Host
        $state = Get-Content $verifyState -Raw | ConvertFrom-Json
        $deadline = (Get-Date).AddSeconds(120)
        do {
            Start-Sleep -Seconds 1
            $log = [string](Get-Content $state.logPath -Raw -ErrorAction SilentlyContinue)
            $missing = @($required | Where-Object { $log -notmatch $_ })
        } while ($missing -and (Get-Date) -lt $deadline -and -not $log.Contains('Unhandled exception'))
        $failures += $missing | ForEach-Object { "no log line matching '$_'" }
        $failures += ($log -split "`r?`n") -match "DllNotFoundException|Native Library not found|Unhandled exception|couldn't preload"
        $modules = @((Get-Process -Id $state.pid).Modules | Where-Object { $_.ModuleName -match '^(onnxruntime|foundry_local|whisper|ggml|llama)' })
        if (-not ($modules.ModuleName -match '^onnxruntime\.dll$')) { $failures += 'onnxruntime.dll is not loaded' }
        $failures += $modules | Where-Object { -not $_.FileName.StartsWith($state.appDir, 'OrdinalIgnoreCase') } |
            ForEach-Object { "$($_.ModuleName) loaded from outside the app folder: $($_.FileName)" }
    } catch {
        $failures += "launch check stopped early: $($_.Exception.Message)"
    } finally {
        # A failed start (e.g. the tray icon not found) still leaves Clicky running; stop it so the next launch can start.
        if (Test-Path $verifyState) { & $verify stop | Out-Host }
    }
    # Write-Host: anything written to the output stream would become part of the return value.
    if ($failures) { Write-Host "SMOKE $name FAILED:"; $failures | ForEach-Object { Write-Host "  $_" } }
    else { Write-Host "SMOKE $name passed ($($modules.Count) native modules, all from the app folder)." }
    return [bool](-not $failures)
}

$userConfig = Join-Path $env:APPDATA 'Clicky\clicky.config.json'
$defaultPassed = Test-Launch 'default' $userConfig @(
    'ONNX Runtime preloaded from', 'Kokoro loaded and warmed up', 'Kokoro pre-rendered', 'Foundry Local .* loaded and warmed up',
    'Correction model ready')
# Whisper only loads when it is the chosen engine; its warm-up is a real transcription of silence.
$whisperConfig = Join-Path $env:TEMP "clicky-smoke-whisper-$sha.json"
$config = Get-Content $userConfig -Raw | ConvertFrom-Json
$config.voice.speechToText = 'whisper-local'
$config | ConvertTo-Json -Depth 32 | Set-Content -Encoding utf8 $whisperConfig
try { $whisperPassed = Test-Launch 'whisper' $whisperConfig @('ONNX Runtime preloaded from', 'Whisper .* loaded and warmed up') }
finally { Remove-Item $whisperConfig -ErrorAction SilentlyContinue }

$newDumps = (Get-DumpCount) - $dumpsBefore
if ($newDumps -gt 0) { Write-Output "SMOKE FAILED: $newDumps new crash dump(s) in $($dumpFolders -join ', ')." }
if (-not ($defaultPassed -and $whisperPassed -and $newDumps -eq 0)) { throw "Smoke test failed for $publishDir." }
Write-Output "SMOKE PASSED for $sha$suffix."
