<#
The check for each change and every PR, before it opens and before it merges. It builds once, runs the test classes the
change can reach (picked by select_tests.py: 2 steps back through the code, plus the 2 classes that test the app's
wiring) serially with coverage, then checks that every added app line ran, that every branch on a changed line is fully
covered, and that every changed app file is still at 100% line + branch.
It runs every test with the 100% gate instead when the picker says so (build files, module initializers, wide changes),
fails or sees other changed files; when a test file is deleted or a hunk loses [Fact], [Theory], [InlineData] or Assert
lines; and when a changed file is under 100% in the picked run. With no uncommitted code that goes through test-all.ps1,
so the pass is stamped and the next test copy or tag reuses it; with uncommitted code nothing is stamped. When
test-all.ps1 already passed for this committed code and no code is uncommitted, that pass counts and no test runs.
Usage, from anywhere:
  pwsh -File windows/test-affected.ps1                  # every change since the branch left origin/main, committed or not
  pwsh -File windows/test-affected.ps1 -Base HEAD~1     # while editing: just the last commit, plus uncommitted changes
  pwsh -File windows/test-affected.ps1 -SelfTest        # check the diff, coverage, assert and exclusion parsing; runs no tests
A change to select_tests.py, this script or test-all.ps1 also runs that script's self-test. It warns about new
ExcludeFromCodeCoverage attributes and edits inside excluded members (coverlet counts neither: check those in the app), at
10 commits since the last full gate pass, and while a copy published without tests is recorded.
The last line says PASS or FAIL and why; a failure exits with 1. Needs Python 3.10+ and git.
#>
param([string]$Base = 'origin/main', [switch]$SelfTest)
$ErrorActionPreference = 'Stop'
$windowsDir = $PSScriptRoot
$repoDir = Split-Path $windowsDir
$testsDir = Join-Path $windowsDir 'Clicky.Windows.Tests'
$resultsDir = Join-Path $testsDir 'TestResults'
$coverageFile = Join-Path $resultsDir 'affected.cobertura.xml'
$trxFile = Join-Path $resultsDir 'affected.trx'
$appPrefix, $testPrefix = 'windows/Clicky.Windows/', 'windows/Clicky.Windows.Tests/'
# test-all.ps1 refuses uncommitted changes in these (its $codePaths); keep the two lists the same.
$codePaths = 'windows/Clicky.Windows', 'windows/Clicky.Windows.Tests', 'windows/bench', 'windows/installer',
    'windows/global.json', 'windows/nuget.config', 'windows/Clicky.Windows.sln', 'windows/test-all.ps1'
$testTokens = [ordered]@{ '[Fact]' = '\[Fact\b'; '[Theory]' = '\[Theory\b'; '[InlineData]' = '\[InlineData\b'; 'Assert.' = '\bAssert\.' }

# Its output feeds the checks, so a failed git call must stop the run, not leave them with nothing to check.
function Invoke-Git {
    $out = git -C $repoDir -c core.quotePath=false @args
    if ($LASTEXITCODE -ne 0) { throw "git $args failed (see above)." }
    $out
}

# git diff --name-status lines; a rename (R) or copy (C) also names the path it came from.
function ConvertFrom-NameStatus([string[]]$lines) {
    foreach ($line in $lines) {
        $parts = $line.TrimEnd("`r") -split "`t"
        if ($parts.Count -lt 2 -or -not $parts[0]) { continue }
        $status = $parts[0].Substring(0, 1)
        if ($status -in 'R', 'C' -and $parts.Count -eq 3) { [pscustomobject]@{ Status = $status; Path = $parts[2]; Old = $parts[1] } }
        else { [pscustomobject]@{ Status = $status; Path = $parts[1]; Old = $null } }
    }
}

# Sorted by code point, as select_tests.py sorts its list, one per line.
function Join-Sorted([string[]]$items) {
    $sorted = [string[]]@($items | Where-Object { $_ })
    [Array]::Sort($sorted, [StringComparer]::Ordinal)
    $sorted -join "`n"
}

# One pass over `git diff -U0`: the added line numbers of each new path (Added), and per path how many [Fact], [Theory],
# [InlineData] and Assert. its hunks lose (Lost). Each hunk counts alone: an edited assert line is removed and added in
# one hunk, so it is no loss, but a test deleted in one place and another added elsewhere is. Hunk bodies are counted
# off, so a removed line "--x;" is not read as a header.
function Read-Diff([string]$diffText) {
    $added, $lostCounts, $lost, $net = @{}, @{}, @{}, @{}
    $oldPath = $path = $null
    $left = $number = 0
    foreach ($line in $diffText -split '\r?\n') {
        if ($left -gt 0) {
            if ($line.StartsWith('\')) { continue } # "\ No newline at end of file"
            $left--
            if ($line.StartsWith('+')) { $sign = 1; $added[$path] += @($number); $number++ } else { $sign = -1 }
            foreach ($name in $testTokens.Keys) { $net[$name] += $sign * [regex]::Matches($line, $testTokens[$name]).Count }
            if ($left -gt 0) { continue }
            foreach ($name in $testTokens.Keys) {
                if ($net[$name] -lt 0) { if (-not $lostCounts[$path]) { $lostCounts[$path] = @{} }; $lostCounts[$path][$name] += -$net[$name] }
            }
        }
        elseif ($line.StartsWith('--- ')) { $oldPath = $line.Substring(4).TrimEnd("`t") -replace '^a/' }
        elseif ($line.StartsWith('+++ ')) { $path = $line.Substring(4).TrimEnd("`t") -replace '^b/'; if ($path -eq '/dev/null') { $path = $oldPath } }
        elseif ($line -match '^@@ -\d+(?:,(\d+))? \+(\d+)(?:,(\d+))? @@') {
            $number, $net = [int]$Matches[2], @{}
            $left = $(if ($null -ne $Matches[1]) { [int]$Matches[1] } else { 1 }) + $(if ($null -ne $Matches[3]) { [int]$Matches[3] } else { 1 })
        }
    }
    foreach ($file in $lostCounts.Keys) {
        $lost[$file] = @($testTokens.Keys | Where-Object { $lostCounts[$file][$_] } | ForEach-Object { "$($lostCounts[$file][$_]) $_" })
    }
    [pscustomobject]@{ Added = $added; Lost = $lost }
}

# Coverlet's cobertura: every <line> of every <class>, under its file's full path in lower case with forward slashes. A
# line can sit in several classes, and every copy counts, as in coverlet's own totals. A filename is relative to a
# <source> unless rooted. branch="True" matches in any case (diff-cover only matches "true", so it misses coverlet's).
function Read-Coverage([string]$coberturaText) {
    $xml = [xml]$coberturaText
    $sources = @($xml.SelectNodes('/coverage/sources/source') | ForEach-Object InnerText)
    $files = @{}
    foreach ($class in $xml.SelectNodes('//class')) {
        $name = $class.GetAttribute('filename')
        $keys = if ([IO.Path]::IsPathRooted($name) -or -not $sources) { , $name } else { $sources | ForEach-Object { $_.TrimEnd('\', '/') + '/' + $name } }
        $records = foreach ($line in $class.SelectNodes('lines/line')) {
            $covered = $total = 0
            if ($line.GetAttribute('branch') -eq 'true' -and $line.GetAttribute('condition-coverage') -match '\((\d+)/(\d+)\)') {
                $covered, $total = [int]$Matches[1], [int]$Matches[2]
            }
            [pscustomobject]@{ Number = [int]$line.GetAttribute('number'); Hits = [long]$line.GetAttribute('hits'); Covered = $covered; Total = $total }
        }
        if ($records) { foreach ($key in $keys) { $files[($key -replace '\\', '/').ToLowerInvariant()] += @($records) } }
    }
    $files
}

# The coverage records of a repo path: the file whose full path ends with it, however the drive or root is spelled.
function Find-Coverage([hashtable]$coverage, [string]$path) {
    $suffix = '/' + $path.ToLowerInvariant()
    foreach ($key in $coverage.Keys) { if ($key.EndsWith($suffix, [StringComparison]::Ordinal)) { return $coverage[$key] } }
}

# Line numbers among these records that never ran or missed a branch in any copy, with the worst branch count.
function Get-CoverageGaps([object[]]$records) {
    $records | Where-Object { $_.Hits -eq 0 -or $_.Covered -lt $_.Total } | Group-Object Number | Sort-Object { [int]$_.Name } | ForEach-Object {
        $branches = @($_.Group | Where-Object Total | Sort-Object Covered)
        if ($branches) { "$($_.Name) (branches $($branches[0].Covered)/$($branches[0].Total))" } else { $_.Name }
    }
}

function Format-Totals([object[]]$records) {
    "lines $(@($records | Where-Object Hits).Count)/$($records.Count), " +
        "branches $(($records | Measure-Object Covered -Sum).Sum)/$(($records | Measure-Object Total -Sum).Sum)"
}

# Line ranges of members marked [ExcludeFromCodeCoverage]: from the attribute to the brace that closes the member, or to
# its ';' when it has no braces. shortcut: strings and comments are dropped line by line, so a brace inside a multi-line
# verbatim or raw string can end a range early; it only feeds a warning.
function Get-ExcludedRanges([string]$text) {
    $code = @($text -split '\r?\n' | ForEach-Object { $_ -replace '"(?:\\.|[^"\\])*"', '""' -replace '//.*$' })
    for ($first = 0; $first -lt $code.Count; $first++) {
        $at = $code[$first].IndexOf('ExcludeFromCodeCoverage')
        if ($at -lt 0) { continue }
        $depth = 0
        $opened = $done = $false
        $start = $code[$first].IndexOf(']', $at) + 1 # past the attribute; 0 when it continues on the next line
        for ($last = $first; $last -lt $code.Count -and -not $done; $last++) {
            foreach ($char in $code[$last].Substring($(if ($last -eq $first) { $start } else { 0 })).ToCharArray()) {
                if ($char -eq '{') { $depth++; $opened = $true }
                elseif ($char -eq '}') { $depth-- }
                if (($opened -and $depth -eq 0) -or ($char -eq ';' -and -not $opened)) { $done = $true; break }
            }
        }
        [pscustomobject]@{ First = $first + 1; Last = $last }
    }
}

# How many tests of each class the trx holds, by class name without the namespace.
function Get-TestsPerClass([string]$trxText) {
    $counts = @{}
    Select-Xml -Content $trxText -Namespace @{ t = 'http://microsoft.com/schemas/VisualStudio/TeamTest/2010' } -XPath '//t:UnitTest/t:TestMethod' |
        ForEach-Object { $counts[$_.Node.className -replace '^Clicky\.Windows\.Tests\.'] += 1 }
    $counts
}

function Invoke-SelfTest {
    function Assert-Equal($actual, $expected) {
        if (($actual -join '|') -cne ($expected -join '|')) { throw "Expected '$($expected -join '|')', got '$($actual -join '|')'." }
    }
    Assert-Equal (ConvertFrom-NameStatus "M`twindows/a.cs`r", "R087`twindows/old.cs`twindows/new.cs", "D`twindows/gone.cs", '' |
        ForEach-Object { "$($_.Status) $($_.Path) $($_.Old)".Trim() }) ('M windows/a.cs', 'R windows/new.cs windows/old.cs', 'D windows/gone.cs')
    Assert-Equal (Join-Sorted 'windows/Clicky.Windows/A.cs', 'windows/Clicky.Windows.Tests/B.cs', 'docs/x.md', $null) (
        "docs/x.md`nwindows/Clicky.Windows.Tests/B.cs`nwindows/Clicky.Windows/A.cs")
    $diff = Read-Diff ((
        'diff --git a/windows/Clicky.Windows/A.cs b/windows/Clicky.Windows/A.cs', 'index 1111111..2222222 100644',
        '--- a/windows/Clicky.Windows/A.cs', '+++ b/windows/Clicky.Windows/A.cs',
        '@@ -3 +3 @@ class A', '-    Old();', '+    New();',
        '@@ -10,2 +9,0 @@', '---x;', '-y;',                         # a deletion only, and a removed line that starts with "--"
        '@@ -20,0 +19,2 @@', '+++z;', '+w;', '\ No newline at end of file',
        'diff --git a/windows/Clicky.Windows/Old.cs b/windows/Clicky.Windows/New.cs', 'similarity index 90%',
        'rename from windows/Clicky.Windows/Old.cs', 'rename to windows/Clicky.Windows/New.cs',
        '--- a/windows/Clicky.Windows/Old.cs', '+++ b/windows/Clicky.Windows/New.cs', '@@ -5 +5,2 @@', '-a', '+b', '+c',
        '--- a/windows/Clicky.Windows.Tests/T.cs', '+++ b/windows/Clicky.Windows.Tests/T.cs', '@@ -7,3 +7 @@',
        '-        Assert.Equal(1, x);', '-        Assert.True(y);', '-    [Fact]', '+        Assert.Equal(2, x);',
        '--- a/windows/Clicky.Windows.Tests/Edit.cs', '+++ b/windows/Clicky.Windows.Tests/Edit.cs', '@@ -4 +4 @@',
        '-        Assert.Equal("old words", text);', '+        Assert.Equal("new words", text);',
        '--- a/windows/Clicky.Windows.Tests/Swap.cs', '+++ b/windows/Clicky.Windows.Tests/Swap.cs', # a test deleted here, another added there
        '@@ -10,3 +9,0 @@', '-    [Fact]', '-    public void Old() {', '-        Assert.True(a); }',
        '@@ -40,0 +38,4 @@', '+    [Fact]', '+    public void New() {', '+        Assert.True(b);', '+        Assert.True(c); }',
        'diff --git a/windows/Clicky.Windows.Tests/Gone.cs b/windows/Clicky.Windows.Tests/Gone.cs', 'deleted file mode 100644',
        '--- a/windows/Clicky.Windows.Tests/Gone.cs', '+++ /dev/null', '@@ -1,3 +0,0 @@', '-[Theory]', '-[InlineData(1)]', '-[InlineData(2)]'
    ) -join "`r`n") # CRLF, as a diff of CRLF files reads
    Assert-Equal (Join-Sorted $diff.Added.Keys) ('windows/Clicky.Windows.Tests/Edit.cs', 'windows/Clicky.Windows.Tests/Swap.cs', 'windows/Clicky.Windows.Tests/T.cs', 'windows/Clicky.Windows/A.cs', 'windows/Clicky.Windows/New.cs' -join "`n")
    Assert-Equal $diff.Added['windows/Clicky.Windows/A.cs'] (3, 19, 20)
    Assert-Equal $diff.Added['windows/Clicky.Windows/New.cs'] (5, 6)
    Assert-Equal $diff.Added['windows/Clicky.Windows.Tests/T.cs'] 7
    Assert-Equal (Join-Sorted $diff.Lost.Keys) ('windows/Clicky.Windows.Tests/Gone.cs', 'windows/Clicky.Windows.Tests/Swap.cs', 'windows/Clicky.Windows.Tests/T.cs' -join "`n")
    Assert-Equal $diff.Lost['windows/Clicky.Windows.Tests/T.cs'] ('1 [Fact]', '1 Assert.')
    Assert-Equal $diff.Lost['windows/Clicky.Windows.Tests/Swap.cs'] ('1 [Fact]', '1 Assert.')
    Assert-Equal $diff.Added['windows/Clicky.Windows.Tests/Swap.cs'] (38, 39, 40, 41)
    Assert-Equal $diff.Lost['windows/Clicky.Windows.Tests/Gone.cs'] ('1 [Theory]', '2 [InlineData]')
    $coverage = Read-Coverage ('<?xml version="1.0" encoding="utf-8"?><coverage line-rate="0.9" branch-rate="0.75"><sources>' +
        '<source>D:\Repo\windows\Clicky.Windows\</source></sources><packages><package name="Pointling"><classes>' +
        '<class name="X.A" filename="Voice\A.cs"><methods /><lines><line number="3" hits="1" branch="False" />' +
        '<line number="4" hits="0" branch="False" /><line number="5" hits="2" branch="True" condition-coverage="50% (1/2)" /></lines></class>' +
        '<class name="X.A/&lt;&gt;c" filename="Voice\A.cs"><lines><line number="3" hits="0" branch="False" />' + # line 3 again, never run here
        '<line number="7" hits="1" branch="true" condition-coverage="100% (2/2)" /></lines></class>' +
        '<class name="X.B" filename="E:\Elsewhere\B.cs"><lines><line number="1" hits="1" branch="False" /></lines></class>' +
        '</classes></package></packages></coverage>')
    $records = @(Find-Coverage $coverage 'windows/Clicky.Windows/Voice/A.cs')
    Assert-Equal $records.Count 5
    Assert-Equal (Get-CoverageGaps @($records | Where-Object Number -in 3)) '3'
    Assert-Equal (Get-CoverageGaps @($records | Where-Object Number -in 5, 6, 7)) '5 (branches 1/2)'
    Assert-Equal (Get-CoverageGaps $records) ('3', '4', '5 (branches 1/2)')
    Assert-Equal (Format-Totals $records) 'lines 3/5, branches 3/4'
    Assert-Equal @(Find-Coverage $coverage 'Elsewhere/B.cs').Count 1
    Assert-Equal @(Find-Coverage $coverage 'windows/Clicky.Windows/A.cs').Count 0
    Assert-Equal (Get-ExcludedRanges ((
        'class C', '{', '    [ExcludeFromCodeCoverage(Justification = "Calls the real system; { not a brace")]', '    void Real()', '    {',
        '        if (x) { Y(); } // }', '    }', '', '    int Plain() => 1;', '', '    [ExcludeFromCodeCoverage] static extern int Native();',
        '    void After() { }', '}') -join "`r`n") | ForEach-Object { "$($_.First)-$($_.Last)" }) ('3-7', '11-11')
    $counts = Get-TestsPerClass ('<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010"><TestDefinitions>' +
        '<UnitTest name="a"><TestMethod className="Clicky.Windows.Tests.FooTests" name="A" /></UnitTest>' +
        '<UnitTest name="b"><TestMethod className="Clicky.Windows.Tests.FooTests" name="B" /></UnitTest>' +
        '<UnitTest name="c"><TestMethod className="Clicky.Windows.Tests.BarTests" name="C" /></UnitTest></TestDefinitions></TestRun>')
    Assert-Equal ($counts['FooTests'], $counts['BarTests'], $counts['BazTests']) (2, 1, $null)
    Write-Output 'test-affected.ps1 SELF-TEST PASSED'
}

if ($SelfTest) { Invoke-SelfTest; return }

$clock = [Diagnostics.Stopwatch]::StartNew()
$times = [ordered]@{}
$warnings = [Collections.Generic.List[string]]::new()

function Invoke-Build {
    $started = $clock.Elapsed
    dotnet build $testsDir -nologo -v q -clp:ErrorsOnly # the test project's analyzer warnings would bury the verdict
    $times['build'] = ($clock.Elapsed - $started).TotalSeconds
    if ($LASTEXITCODE -ne 0) { throw 'The build failed (see above).' }
}

# One serial coverage run into this script's own coverage file and trx; the arguments narrow it to the picked classes.
function Invoke-TestRun([string[]]$narrow) {
    Remove-Item $coverageFile, $trxFile -ErrorAction SilentlyContinue
    $started = $clock.Elapsed
    dotnet test $testsDir --no-build -p:CollectCoverage=true "-p:CoverletOutput=$coverageFile" --logger 'trx;LogFileName=affected.trx' `
        --results-directory $resultsDir --blame-hang --blame-hang-timeout 3m @narrow -- xUnit.ParallelizeTestCollections=false
    $times['tests'] += ($clock.Elapsed - $started).TotalSeconds
    if ($LASTEXITCODE -ne 0) { throw "A test failed$(if (-not $narrow) { ', or coverage is under 100% line + branch' }) (see above)." }
    if (-not (Test-Path $coverageFile)) { throw 'dotnet test wrote no coverage file.' }
}

# Every test with the csproj's 100% gate: through test-all.ps1 (stamped) when no code is uncommitted, else unstamped.
function Invoke-FullSuite([string]$why) {
    Write-Output "Running every test with the 100% gate, because $why."
    if ($codeClean) {
        & (Join-Path $windowsDir 'test-all.ps1')
        $script:verdict = 'every test passed at 100% line + branch, and test-all.ps1 stamped this code'
        return
    }
    Write-Output 'Some code is uncommitted, so the pass cannot be stamped: running every test without test-all.ps1.'
    Invoke-Build
    Invoke-TestRun
    $coverage = ([xml](Get-Content $coverageFile -Raw)).coverage
    foreach ($name in 'line-rate', 'branch-rate') { # A git-ignored *.user file could lower the csproj's threshold.
        if ([decimal]::Parse($coverage.GetAttribute($name), [Globalization.CultureInfo]::InvariantCulture) -ne 1) { throw "$name is $($coverage.GetAttribute($name)), not 1, though dotnet test passed." }
    }
    $script:verdict = 'every test passed at 100% line + branch (uncommitted code, so not stamped: commit and run again to stamp it)'
}

try { # Read first: a stamped full pass for this exact code makes the run below unnecessary.
    $gateDir = Join-Path (git -C $repoDir rev-parse --path-format=absolute --git-common-dir) 'pointling-test-gate'
    $headKey = & (Join-Path $windowsDir 'test-all.ps1') -PrintKey
} catch { $warnings.Add("Could not read the full test gate records: $($_.Exception.Message)") }

Push-Location $windowsDir # Where global.json picks the SDK, as in test-all.ps1.
try {
    $mergeBase = git -C $repoDir merge-base $Base HEAD
    if ($LASTEXITCODE -ne 0 -or -not $mergeBase) { throw "There is no merge base of $Base and HEAD (git fetch origin, or pass -Base <commit>)." }
    # The same file list as select_tests.py: committed, staged and unstaged changes, and untracked files under windows/.
    $untracked = @(Invoke-Git ls-files --others --exclude-standard -- windows)
    $changes = @(ConvertFrom-NameStatus (Invoke-Git diff --no-color --name-status -M $mergeBase)) +
        @($untracked | ForEach-Object { [pscustomobject]@{ Status = 'A'; Path = $_; Old = $null } })
    $changedPaths = @($changes | ForEach-Object { $_.Path; $_.Old } | Where-Object { $_ } | Select-Object -Unique)
    Write-Output "$($changedPaths.Count) files changed since $($mergeBase.Substring(0, 9)) (the merge base of $Base and HEAD)."
    $codeClean = -not (Invoke-Git status --porcelain --untracked-files=all -- $codePaths)
    $stamped = $codeClean -and $headKey -and (Test-Path (Join-Path $gateDir "$headKey.txt"))

    $selfTested = @(foreach ($gateScript in 'select_tests.py', 'test-affected.ps1', 'test-all.ps1') {
        if ($changedPaths -notcontains "windows/$gateScript") { continue }
        if ($gateScript -eq 'select_tests.py') {
            python (Join-Path $windowsDir $gateScript) --selftest | Out-Host
            if ($LASTEXITCODE -ne 0) { throw 'select_tests.py --selftest failed (see above).' }
        }
        elseif ($gateScript -eq 'test-affected.ps1') { Invoke-SelfTest | Out-Host }
        else { & (Join-Path $windowsDir $gateScript) -SelfTest | Out-Host }
        $gateScript
    })

    $fullBecause = $pick = $null
    try {
        $pickText = python (Join-Path $windowsDir 'select_tests.py') --repo $repoDir --base $mergeBase --json
        if ($LASTEXITCODE -eq 0) { $pick = ($pickText -join "`n") | ConvertFrom-Json }
    } catch { Write-Output "select_tests.py: $($_.Exception.Message)" }
    if (-not $pick) { $fullBecause = 'select_tests.py failed or printed no pick' }
    elseif ((Join-Sorted $pick.changed) -cne (Join-Sorted $changedPaths)) { $fullBecause = 'select_tests.py saw other changed files than this script' }
    elseif ($pick.full) { $fullBecause = "select_tests.py says so: $($pick.reasons -join '; ')" }
    elseif (-not $pick.classes -and ($changedPaths -like 'windows/Clicky.Windows*/*.cs')) { $fullBecause = 'select_tests.py picked no test for a code change' }
    foreach ($note in $pick.notes) { Write-Output "  select_tests.py: $note" }

    $diff = Read-Diff ((Invoke-Git diff --no-color --no-ext-diff -U0 -M --src-prefix=a/ --dst-prefix=b/ $mergeBase -- windows/Clicky.Windows windows/Clicky.Windows.Tests) -join "`n")
    foreach ($path in $untracked -like "$appPrefix*.cs") {
        $count = @(Get-Content -LiteralPath (Join-Path $repoDir $path)).Count
        if ($count) { $diff.Added[$path] = 1..$count }
    }
    $appFiles = @($changes | Where-Object { $_.Status -ne 'D' -and $_.Path -like "$appPrefix*.cs" } | ForEach-Object Path | Select-Object -Unique)
    $deletedTests = @($changes | Where-Object { $_.Status -eq 'D' -and $_.Path -like "$testPrefix*.cs" } | ForEach-Object Path)
    $lostTests = @(@($diff.Lost.Keys) -like "$testPrefix*" | Sort-Object | ForEach-Object { "$_ ($($diff.Lost[$_] -join ', '))" })
    if (-not $fullBecause -and $deletedTests) { $fullBecause = "test files were deleted: $($deletedTests -join ', ')" }
    if (-not $fullBecause -and $lostTests) { $fullBecause = "tests or asserts were removed: $($lostTests -join '; ')" }

    foreach ($path in $appFiles) { # Coverlet counts no line of an excluded member, so neither check above can see these.
        $lines = @(Get-Content -LiteralPath (Join-Path $repoDir $path))
        if (-not ($lines -match 'ExcludeFromCodeCoverage')) { continue }
        $ranges = @(Get-ExcludedRanges ($lines -join "`n"))
        $new = @($diff.Added[$path] | Where-Object { $lines[$_ - 1] -match 'ExcludeFromCodeCoverage' })
        $inside = @($diff.Added[$path] | Where-Object { $number = $_; $new -notcontains $number -and ($ranges | Where-Object { $number -ge $_.First -and $number -le $_.Last }) })
        if ($new) { $warnings.Add("New ExcludeFromCodeCoverage at ${path}:$($new -join ', '); it is allowed only on code that just calls the real system.") }
        if ($inside) { $warnings.Add("Changed lines inside members marked ExcludeFromCodeCoverage, which coverlet does not count; check them in the running app: ${path}:$($inside -join ', ')") }
    }

    if (-not $fullBecause -and -not $pick.classes) {
        $verdict = 'no app or test code changed, so there is nothing to build or test'
        if ($selfTested) { $verdict += " (self-tests passed: $($selfTested -join ', '))" }
    }
    elseif ($stamped) { # That pass ran every test at 100% line + branch, which covers every check below.
        $verdict = "test-all.ps1 already passed every test at 100% line + branch for this committed code (key $headKey)"
    }
    elseif ($fullBecause) { Invoke-FullSuite $fullBecause }
    else {
        Write-Output "Running $($pick.classes.Count) picked test classes: $($pick.classes -join ', ')."
        Invoke-Build
        # Threshold 0: a partial run cannot reach 100% of the app; the checks below are this run's gate.
        Invoke-TestRun '--filter', $pick.filter, '-p:Threshold=0'
        $ran = Get-TestsPerClass (Get-Content $trxFile -Raw)
        $empty = @($pick.classes | Where-Object { -not $ran[$_] })
        if ($empty) { throw "These picked classes ran no tests (a namespace other than Clicky.Windows.Tests?): $($empty -join ', ')." }
        $coverage = Read-Coverage (Get-Content $coverageFile -Raw)
        $lineGaps, $fileGaps, $uncounted = @(), @(), @()
        foreach ($path in $appFiles) {
            $records = @(Find-Coverage $coverage $path)
            if (-not $records) { $uncounted += $path; continue }
            $added = [Collections.Generic.HashSet[int]]::new([int[]]@($diff.Added[$path] | Where-Object { $_ }))
            $lineGaps += @(Get-CoverageGaps @($records | Where-Object { $added.Contains($_.Number) }) | ForEach-Object { "${path}:$_" })
            if (Get-CoverageGaps $records) { $fileGaps += "  ${path}: $(Format-Totals $records)" }
        }
        if ($uncounted) { Write-Output "Coverlet counts no line of these (excluded, or declarations only): $($uncounted -join ', ')" }
        if ($lineGaps) {
            throw ("changed lines that no picked test ran, or ran without taking every branch: $($lineGaps -join ', '). Add tests that " +
                'reach them. If a test the picker skipped already covers them, commit and run test-all.ps1: this check accepts its pass.')
        }
        if ($fileGaps) {
            Write-Output 'Changed files under 100% in the picked run (coverage dropped, or only a test the picker skipped covers them):'
            $fileGaps
            Invoke-FullSuite 'a changed file is under 100% in the picked run'
        }
        else {
            $verdict = "$(($ran.Values | Measure-Object -Sum).Sum) tests in $($pick.classes.Count) classes passed, and every changed line, branch and file is covered"
        }
    }
}
catch { $failure = $_.Exception.Message }
finally { Pop-Location }

if ($gateDir) { # How long since every test last ran; a copy published without tests.
    $lastPass = Get-ChildItem $gateDir -Filter '*.txt' -ErrorAction SilentlyContinue | Where-Object Name -match '^[0-9a-f]{16}\.txt$' |
        Sort-Object LastWriteTime | Select-Object -Last 1
    if ($headKey -and (Test-Path (Join-Path $gateDir "$headKey.txt"))) { Write-Output "HEAD's committed code passed the full test gate (key $headKey)." }
    elseif (-not $lastPass) { $warnings.Add('No full test gate pass is recorded: run test-all.ps1.') }
    else {
        $sha = (ConvertFrom-StringData (Get-Content $lastPass.FullName -Raw)).sha
        $since = git -C $repoDir rev-list --count "$sha..HEAD" 2>$null
        if ($LASTEXITCODE -eq 0) {
            Write-Output "$since commits since the last full test gate pass ($sha)."
            if ([int]$since -ge 10) { $warnings.Add("$since commits since the last full test gate pass: run test-all.ps1, or publish a test copy.") }
        }
        else { $warnings.Add("The last full test gate pass ($sha) is not in this history: run test-all.ps1.") }
    }
    foreach ($record in Get-ChildItem $gateDir -Filter 'skipped-*.txt' -ErrorAction SilentlyContinue) {
        $warnings.Add("A copy was published without tests: $((Get-Content $record.FullName -Raw).Trim()). The next publish.ps1 without -SkipTests clears this.")
    }
}
foreach ($warning in $warnings) { Write-Warning $warning }

$took = @($times.Keys | ForEach-Object { "$_ $([int]$times[$_]) s" }) + "total $([int]$clock.Elapsed.TotalSeconds) s" -join ', '
if ($failure) { Write-Output "FAIL: $failure ($took)"; exit 1 }
Write-Output "PASS: $verdict ($took)"
