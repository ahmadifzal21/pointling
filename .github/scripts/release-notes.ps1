<#
Writes the release notes for a version tag, for both repos: code-repo.md for this repo's release, download-repo.md for
the download repo's (ahmadifzal21/pointling-releases), which also says what its other files are. "What's new" is
GitHub's generated list of the pull requests merged since the previous version tag.
Called by the notes job in .github/workflows/release.yml (on Linux), and by hand for releases made before it.
  pwsh -File .github/scripts/release-notes.ps1 -Tag v1.2.3 -OutputFolder <folder>   # needs gh, with write access to this repo
  pwsh -File .github/scripts/release-notes.ps1 -SelfTest                            # checks the previous-tag choice and the text
#>
param([string]$Tag, [string]$OutputFolder, [switch]$SelfTest)
$ErrorActionPreference = 'Stop'
$codeRepo = 'ahmadifzal21/pointling'
$downloadRepo = 'ahmadifzal21/pointling-releases'
# Plain versions only, as release.yml accepts: a -beta or any other tag never starts the list of changes.
$versionTagPattern = '^v\d+\.\d+\.\d+$'

# Compared as versions: as text, v1.9.0 would come after v1.10.0.
function Get-PreviousVersionTag([string]$Tag, [string[]]$tagNames) {
    $tagNames | Where-Object { $_ -match $versionTagPattern -and [version]$_.Substring(1) -lt [version]$Tag.Substring(1) } |
        Sort-Object { [version]$_.Substring(1) } | Select-Object -Last 1
}

function New-ReleaseNotes([string]$Tag, [string]$generatedNotes, [switch]$ForDownloadRepo) {
    # GitHub's list starts with its own heading; here the list sits under "What's new".
    $whatsNew = ($generatedNotes -replace "(?m)^## What's Changed\r?\n", '').Trim()
    $setupUrl = "https://github.com/$downloadRepo/releases/download/$Tag/PointlingApp-win-Setup.exe"
    $otherFilesNote = if ($ForDownloadRepo) { " The other files are for Pointling's automatic updates." }
    $lines = @(
        '## Download'
        "[**PointlingApp-win-Setup.exe**]($setupUrl) is the only file you need.$otherFilesNote"
        "New here? [Install in three steps](https://github.com/$codeRepo#install-in-three-steps). No admin rights needed."
        ''
        "## What's new"
        $whatsNew
        ''
        '## Source code'
        "The code for this version: [$codeRepo at $Tag](https://github.com/$codeRepo/tree/$Tag)."
    )
    # GitHub adds "Source code" zips to every release; the download repo's hold only its README.
    if ($ForDownloadRepo) { $lines += 'The "Source code" files below are only this download page, not Pointling''s code.' }
    $lines -join "`n"
}

if ($SelfTest) {
    function Assert-Equal($actual, $expected) {
        if (($actual -join '|') -cne ($expected -join '|')) { throw "Expected '$($expected -join '|')', got '$($actual -join '|')'." }
    }
    function Assert-Contains([string]$text, [string[]]$expectedParts) {
        foreach ($part in $expectedParts) { if (-not $text.Contains($part)) { throw "Expected '$part' in:`n$text" } }
    }
    function Assert-Lacks([string]$text, [string[]]$unexpectedParts) {
        foreach ($part in $unexpectedParts) { if ($text.Contains($part)) { throw "Expected no '$part' in:`n$text" } }
    }
    Assert-Equal (Get-PreviousVersionTag 'v1.3.0' ('v1.1.0','v1.2.0','v1.2.1','v1.3.0','v1.10.0','v1.3.0-beta','nightly')) 'v1.2.1'
    Assert-Equal (Get-PreviousVersionTag 'v1.10.0' ('v1.2.1','v1.9.0','v1.10.0')) 'v1.9.0'
    Assert-Equal (Get-PreviousVersionTag 'v1.1.0' ('v1.1.0','v1.2.0')) $null
    $generated = "## What's Changed`n* Meeting window buttons in https://github.com/ahmadifzal21/pointling/pull/8`n`n**Full Changelog**: https://github.com/ahmadifzal21/pointling/compare/v1.2.1...v1.3.0"
    $code = New-ReleaseNotes 'v1.3.0' $generated; $download = New-ReleaseNotes 'v1.3.0' $generated -ForDownloadRepo
    Assert-Contains $code 'releases/download/v1.3.0/PointlingApp-win-Setup.exe','pointling#install-in-three-steps','No admin rights needed.',"## What's new",'/pull/8','[ahmadifzal21/pointling at v1.3.0](https://github.com/ahmadifzal21/pointling/tree/v1.3.0)'
    Assert-Lacks $code "What's Changed",'automatic updates','download page'
    Assert-Contains $download "The other files are for Pointling's automatic updates.",'only this download page, not Pointling'
    Write-Output 'SELF-TEST PASSED'
    return
}

if ($Tag -notmatch $versionTagPattern) { throw "Tag '$Tag' isn't vMAJOR.MINOR.PATCH (like v1.2.3)." }
# gh writes UTF-8, but PowerShell decodes a program's output with [Console]::OutputEncoding (437 in a new Windows
# console), garbling any accent or dash in a pull request title. Put back after: run as ./release-notes.ps1, it's the caller's.
$callerConsoleEncoding = [Console]::OutputEncoding
[Console]::OutputEncoding = [Text.UTF8Encoding]::new()
try {
    # GitHub's tags, not this clone's: a tag that was never pushed (the owner's v1.0.0, v1.0.1) can't start GitHub's list.
    $tagNames = gh api "repos/$codeRepo/tags" --paginate --jq '.[].name'
    if ($LASTEXITCODE -ne 0) { throw "Listing the tags of $codeRepo failed (gh exited $LASTEXITCODE)." }
    $previousTag = Get-PreviousVersionTag $Tag $tagNames
    $previousTagField = @(if ($previousTag) { '-f', "previous_tag_name=$previousTag" })
    # A POST that only returns the text: it creates nothing on GitHub.
    $generatedNotes = (gh api "repos/$codeRepo/releases/generate-notes" -f "tag_name=$Tag" @previousTagField --jq .body) -join "`n"
    if ($LASTEXITCODE -ne 0) {
        throw "Generating the notes for $Tag failed (gh exited $LASTEXITCODE). Not Found means gh's account can't write to $codeRepo."
    }
} finally { [Console]::OutputEncoding = $callerConsoleEncoding }

New-Item -ItemType Directory -Force $OutputFolder | Out-Null
Set-Content (Join-Path $OutputFolder 'code-repo.md') (New-ReleaseNotes $Tag $generatedNotes) -Encoding utf8 -NoNewline
Set-Content (Join-Path $OutputFolder 'download-repo.md') (New-ReleaseNotes $Tag $generatedNotes -ForDownloadRepo) -Encoding utf8 -NoNewline
Write-Output "Wrote code-repo.md and download-repo.md for $Tag in $OutputFolder (previous version tag: $($previousTag ?? 'none'))."
