<#
Publishes Pointling as a framework-dependent Release folder plus a hashed rollback zip (#36).
Usage, from anywhere:
  pwsh -File windows/publish.ps1            # windows\publish\<sha>\ and releases\Pointling-Windows-<sha>.zip (+ .sha256)
  pwsh -File windows/publish.ps1 -Smoke     # then launch a copy twice (default speech model, then Whisper) and check it
  pwsh -File windows/publish.ps1 -Giveaway  # self-contained + Microsoft's C++ runtime, imports checked: publish\<sha>-selfcontained\ + zip
  pwsh -File windows/publish.ps1 -Installer # the same folder, packed as release.yml does: releases\velopack\ (PointlingApp-win-Setup.exe + feed)
  pwsh -File windows/publish.ps1 -Installer -Version 1.2.3-test   # the same at that version (default 0.0.1-local)
  pwsh -File windows/publish.ps1 -SkipTests -Reason "<owner's words>"   # daily copy only, on the owner's word: no tests, recorded in .git\pointling-test-gate

Every mode first runs test-all.ps1, the full test gate (reused for code that already passed); a red gate builds nothing.
The daily app runs from windows\publish\<sha>\Pointling.exe. A folder, zip or release that already exists is reused.
-Installer packs with the vpk tool pinned in windows\.config\dotnet-tools.json, like .github/workflows/release.yml (which
builds the real releases from a v1.2.3 tag). It is for local testing: running that Setup installs Pointling for this Windows
user, and that copy then updates itself from the public releases repo.
-Smoke needs Pointling quit (it is single-instance) and moves the mouse to quit each run from the tray.
#>
param([switch]$Smoke, [switch]$Giveaway, [switch]$Installer, [string]$Version = '0.0.1-local', [switch]$SkipTests, [string]$Reason)
$ErrorActionPreference = 'Stop'
# A giveaway or an installer goes to other people, so it is always tested.
if ($SkipTests -and ($Giveaway -or $Installer)) { throw '-SkipTests is for the daily copy only: -Giveaway and -Installer always run the full test gate.' }
if ($SkipTests -and -not $Reason.Trim()) { throw "-SkipTests needs -Reason `"<the owner's words>`": skipping the tests is the owner's call only." }

$windowsDir = $PSScriptRoot
$repoDir = Split-Path $windowsDir
# A build from uncommitted code would be labelled with a commit it doesn't match.
$dirty = git -C $repoDir status --porcelain -- windows/Clicky.Windows CREDITS.md LICENSE LICENSE-APACHE NOTICE windows/installer
if ($dirty) { throw "Commit or stash these first; the publish is named after the commit:`n$($dirty -join "`n")" }
$sha = (git -C $repoDir rev-parse --short HEAD).Trim()
# Kept in the shared .git folder, never in the publish folder or zip: both are reused, and a zip goes to other people.
$gateDir = Join-Path (git -C $repoDir rev-parse --path-format=absolute --git-common-dir) 'pointling-test-gate'
if ($SkipTests) {
    Write-Warning "Publishing $sha without tests: $Reason"
} else {
    & (Join-Path $windowsDir 'test-all.ps1')
    Remove-Item (Join-Path $gateDir 'skipped-*.txt') -ErrorAction SilentlyContinue
}
# Setup installs this folder, so it must run with nothing else installed: no .NET step, no admin prompt.
$selfContained = $Giveaway -or $Installer
$suffix = if ($selfContained) { '-selfcontained' } else { '' }
$publishDir = Join-Path $windowsDir "publish\$sha$suffix"
$zipPath = Join-Path $repoDir "releases\Pointling-Windows-$sha$suffix.zip"
$velopackDir = Join-Path $repoDir 'releases\velopack'
# Pointling is a personal product: never write it into an employer's OneDrive.
foreach ($path in $publishDir, $zipPath, $velopackDir) { if ($path -match 'OneDrive') { throw "Refusing to write under OneDrive: $path" } }

if (-not (Test-Path (Join-Path $publishDir 'Pointling.exe'))) {
    dotnet publish (Join-Path $windowsDir 'Clicky.Windows\Clicky.Windows.csproj') -c Release -o $publishDir --self-contained $selfContained -nologo
    if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed.' }
}
if ($selfContained) { & (Join-Path $windowsDir 'add-cpp-runtime.ps1') -PublishFolder $publishDir }
if (-not (Test-Path $zipPath)) {
    New-Item -ItemType Directory -Force (Split-Path $zipPath) | Out-Null
    Compress-Archive -Path (Join-Path $publishDir '*') -DestinationPath $zipPath
    $hash = (Get-FileHash $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
    "$hash  $(Split-Path $zipPath -Leaf)" | Set-Content -Encoding ascii "$zipPath.sha256"
}
if ($SkipTests) { # Recorded only once the untested copy exists; test-all.ps1 warns about it until a gated publish.
    New-Item -ItemType Directory -Force $gateDir | Out-Null
    "$(Get-Date -Format s) $sha $Reason" | Set-Content (Join-Path $gateDir "skipped-$sha.txt")
}
Write-Output "Published $publishDir"
Write-Output "Rollback zip $zipPath"
if ($Installer) {
    # vpk refuses a version already packed into this folder; packing a higher version next to it also makes a delta.
    if (-not (Test-Path (Join-Path $velopackDir "PointlingApp-$Version-full.nupkg"))) {
        Push-Location $windowsDir # Where dotnet finds the pinned vpk.
        try {
            dotnet tool restore
            if ($LASTEXITCODE -ne 0) { throw 'dotnet tool restore failed.' }
            # Keep these options in step with release.yml. packId PointlingApp: Velopack installs to %LOCALAPPDATA%\<packId> and
            # deletes that folder on uninstall; the data stays in %LOCALAPPDATA%\Clicky (models, logs), a folder name kept from before the rename.
            dotnet vpk pack --packId PointlingApp --packTitle Pointling --packAuthors ahmadifzal21 --packVersion $Version --packDir $publishDir `
                --mainExe Pointling.exe --icon installer\Pointling.ico --runtime win10.0.19041-x64 `
                --shortcuts StartMenuRoot --noPortable --outputDir $velopackDir
            if ($LASTEXITCODE -ne 0) { throw 'vpk pack failed.' }
        } finally { Pop-Location }
    }
    Write-Output "Installer $(Join-Path $velopackDir 'PointlingApp-win-Setup.exe') (Pointling $Version)"
}
if (-not $Smoke) { return }

$verify = Join-Path $repoDir '.claude\skills\verify-clicky-windows\clicky-verify.ps1'
# The verify skill is local tooling (.claude/ is git-ignored), so a fresh clone can publish but not smoke-test.
if (-not (Test-Path $verify)) { throw "-Smoke needs the local verify-clicky-windows skill at $verify." }
$verifyState = Join-Path $env:TEMP 'clicky-verify\current.json'
$dumpFolders = @(Join-Path $env:LOCALAPPDATA 'CrashDumps')
$werDumpFolder = (Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\Windows Error Reporting\LocalDumps\Pointling.exe' -ErrorAction SilentlyContinue).DumpFolder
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
        # A failed start (e.g. the tray icon not found) still leaves Pointling running; stop it so the next launch can start.
        if (Test-Path $verifyState) { & $verify stop | Out-Host }
    }
    # Write-Host: anything written to the output stream would become part of the return value.
    if ($failures) { Write-Host "SMOKE $name FAILED:"; $failures | ForEach-Object { Write-Host "  $_" } }
    else { Write-Host "SMOKE $name passed ($($modules.Count) native modules, all from the app folder)." }
    return [bool](-not $failures)
}

$userConfig = Join-Path $env:APPDATA 'Clicky\clicky.config.json'
# No 'Correction model ready': the clean-up model loads only when the dictation notepad first asks for it.
$defaultPassed = Test-Launch 'default' $userConfig @(
    'ONNX Runtime preloaded from', 'Kokoro loaded and warmed up', 'Kokoro pre-rendered', 'Foundry Local .* loaded and warmed up')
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
