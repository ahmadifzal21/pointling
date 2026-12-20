<#
Full Windows test gate: every test, serial, with the 100% line + branch coverage gate set in Clicky.Windows.Tests.csproj,
and both rates read back from coverage.cobertura.xml before a pass counts (a git-ignored *.user file can lower the
threshold). A pass is stamped against the committed code it ran on, in the shared .git folder, so worktrees and the main
checkout see it and the next test copy or release of the same code reuses it. A docs-only commit keeps the pass.
Usage, from anywhere:
  pwsh -File windows/test-all.ps1                    # run the gate, unless this code already passed it
  pwsh -File windows/test-all.ps1 -Force             # run it again anyway
  pwsh -File windows/test-all.ps1 -Tag 1.2.3         # on origin/main: the gate (or a pass under 7 days old on this SDK), then the annotated tag v1.2.3; push it yourself
  pwsh -File windows/test-all.ps1 -CheckTag v1.2.3   # release.yml's check: the tag on origin carries a gate pass for exactly the checked-out code
  pwsh -File windows/test-all.ps1 -PrintKey          # the code key
  pwsh -File windows/test-all.ps1 -SelfTest          # check the rate, tag-message, version and key logic; runs no tests
publish.ps1 runs this before every build; publish.ps1 -SkipTests -Reason is the only way round it (daily copy only).
A red gate is appended, with its failed tests, to .git\pointling-test-gate\failures.log. Only -Tag makes release tags.
#>
param([switch]$Force, [string]$Tag, [string]$CheckTag, [switch]$PrintKey, [switch]$SelfTest)
$ErrorActionPreference = 'Stop'
$windowsDir = $PSScriptRoot
$repoDir = Split-Path $windowsDir
# What the build and the tests read, and this script, so an edit that weakens the gate changes the key. Docs and the
# other scripts are left out, so a docs-only commit or a PR's merge commit keeps the key and the pass.
$codePaths = 'windows/Clicky.Windows', 'windows/Clicky.Windows.Tests', 'windows/bench', 'windows/installer',
    'windows/global.json', 'windows/nuget.config', 'windows/Clicky.Windows.sln', 'windows/test-all.ps1'
$gateLinePrefix = 'Full test gate passed: '

function Get-CodeKey([string[]]$treeIds) {
    [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($treeIds -join "`n"))).Substring(0, 16).ToLowerInvariant()
}

# Why the measured rates are not both exactly 1; nothing when they are.
function Get-CoverageProblem([string]$coberturaText) {
    $coverage = ([xml]$coberturaText).coverage
    foreach ($name in 'line-rate', 'branch-rate') {
        $rate = $coverage.GetAttribute($name)
        if (-not $rate) { "coverage.cobertura.xml has no $name" }
        elseif ([decimal]::Parse($rate, [Globalization.CultureInfo]::InvariantCulture) -ne 1) { "$name is $rate, not 1" }
    }
}

# Why a tag message is no proof for the code with this key; nothing when it is.
function Get-TagMessageProblem([string]$message, [string]$key) {
    $keys = [regex]::Matches($message, "(?m)^$([regex]::Escape($gateLinePrefix))([0-9a-f]{16})[ \t\r]*$") | ForEach-Object { $_.Groups[1].Value }
    if (-not $keys) { "its message has no '$gateLinePrefix<key>' line" }
    elseif ($keys -notcontains $key) { "its gate line is for other code (key $($keys -join ', ')), and this code's key is $key" }
}

# Plain versions only, as release.yml accepts. [0-9], not \d (any Unicode digit); \z, not $ (which allows a final newline).
function Test-PlainVersion([string]$version) { $version -cmatch '^[0-9]+\.[0-9]+\.[0-9]+\z' }

# Why -Tag must not reuse this pass: global.json rolls the SDK forward with no file changing.
function Get-StaleReason([hashtable]$stamp, [datetime]$now, [string]$sdk) {
    if ([datetime]$stamp.date -lt $now.AddDays(-7)) { "the pass is from $($stamp.date), over 7 days ago" }
    elseif ($stamp.sdk -ne $sdk) { "the pass ran on SDK $($stamp.sdk), and this is $sdk" }
}

# Failed, and also Error, Timeout or Aborted (a crashed or hung test host), so failures.log tells those from a coverage drop.
function Get-UnpassedTests([string]$trxText) {
    Select-Xml -Content $trxText -Namespace @{ t = 'http://microsoft.com/schemas/VisualStudio/TeamTest/2010' } -XPath "//t:UnitTestResult[@outcome!='Passed' and @outcome!='NotExecuted']" |
        ForEach-Object { "$($_.Node.outcome): $($_.Node.testName)" }
}

if ($SelfTest) {
    function Assert-Equal($actual, $expected) {
        if (($actual -join '|') -cne ($expected -join '|')) { throw "Expected '$($expected -join '|')', got '$($actual -join '|')'." }
    }
    Assert-Equal (Get-CoverageProblem '<?xml version="1.0"?><coverage line-rate="1" branch-rate="1" version="1.9" />') @()
    Assert-Equal (Get-CoverageProblem '<coverage line-rate="0.99" branch-rate="1" />') 'line-rate is 0.99, not 1'
    Assert-Equal (Get-CoverageProblem '<coverage line-rate="1" branch-rate="0.99" />') 'branch-rate is 0.99, not 1'
    Assert-Equal (Get-CoverageProblem '<coverage version="1.9" />') ('coverage.cobertura.xml has no line-rate', 'coverage.cobertura.xml has no branch-rate')
    $key = Get-CodeKey 'a', 'b'
    Assert-Equal $key '7e18f737311b2dc3' # Pinned: the same tree ids must give the same key on every machine and run.
    Assert-Equal ((Get-CodeKey 'b', 'a') -ne $key) $true
    Assert-Equal (Get-TagMessageProblem "Pointling 1.2.3`n`nFull test gate passed: $key" $key) @()
    Assert-Equal (Get-TagMessageProblem "Pointling 1.2.3`r`n`r`nFull test gate passed: $key`r`n" $key) @()
    $noLine = "its message has no 'Full test gate passed: <key>' line"
    Assert-Equal (Get-TagMessageProblem 'Pointling 1.2.3' $key) $noLine
    Assert-Equal (Get-TagMessageProblem "Pointling 1.2.3 Full test gate passed: $key" $key) $noLine
    Assert-Equal (Get-TagMessageProblem "Full test gate passed: $($key.ToUpperInvariant())" $key) $noLine
    Assert-Equal (Get-TagMessageProblem 'Full test gate passed: 0123456789abcdef' $key) "its gate line is for other code (key 0123456789abcdef), and this code's key is $key"
    Assert-Equal (('1.2.3', '10.20.30', 'v1.2.3', '1.2', '1.2.3-beta', "1.2.3`n", "$([char]0x661).2.3", '') | Where-Object { Test-PlainVersion $_ }) ('1.2.3', '10.20.30')
    $stamp = ConvertFrom-StringData "date=2026-12-01T09:00:00`r`nsdk=10.0.404`r`nsha=abc1234"
    Assert-Equal (Get-StaleReason $stamp ([datetime]'2026-12-08T09:00:00') '10.0.404') @()
    Assert-Equal (Get-StaleReason $stamp ([datetime]'2026-12-08T09:00:01') '10.0.404') 'the pass is from 2026-12-01T09:00:00, over 7 days ago'
    Assert-Equal (Get-StaleReason $stamp ([datetime]'2026-12-02T09:00:00') '10.0.405') 'the pass ran on SDK 10.0.404, and this is 10.0.405'
    Assert-Equal (Get-UnpassedTests ('<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010"><Results>' +
        '<UnitTestResult testName="A.B.Passes" outcome="Passed" /><UnitTestResult testName="A.B.Fails" outcome="Failed" />' +
        '<UnitTestResult testName="A.B.Skipped" outcome="NotExecuted" /><UnitTestResult testName="A.B.Hangs" outcome="Timeout" /></Results></TestRun>')) ('Failed: A.B.Fails', 'Timeout: A.B.Hangs')
    Write-Output 'SELF-TEST PASSED'
    return
}

$head = git -C $repoDir rev-parse HEAD # Read once: the key, the stamp and the tag all mean this commit, even if HEAD moves.
$treeIds = foreach ($path in $codePaths) {
    $treeId = git -C $repoDir rev-parse --verify --quiet "${head}:$path"
    if (-not $treeId) { throw "$path is not in HEAD, and the code key needs it: commit it, or update `$codePaths in test-all.ps1." }
    $treeId
}
$key = Get-CodeKey $treeIds
if ($PrintKey) { return $key }

if ($CheckTag) {
    $howToTag = 'Make release tags only with: pwsh -File windows/test-all.ps1 -Tag <version> (it runs the full gate first).'
    if (-not ($CheckTag.StartsWith('v') -and (Test-PlainVersion $CheckTag.Substring(1)))) { throw "-CheckTag takes a tag like v1.2.3, not '$CheckTag'." }
    # On a tag push, actions/checkout leaves the tag as a plain ref to the commit; fetch the tag object to read its message.
    # --no-tags: only this tag, so another tag on the same commit cannot clash with a local one and fail the fetch.
    git -C $repoDir fetch --no-tags --force origin "refs/tags/${CheckTag}:refs/tags/$CheckTag"
    if ($LASTEXITCODE -ne 0) { throw "Could not fetch the tag $CheckTag from origin." }
    if ((git -C $repoDir cat-file -t "refs/tags/$CheckTag") -ne 'tag') { throw "$CheckTag is a lightweight tag, so it carries no full test gate pass. $howToTag" }
    if ((git -C $repoDir rev-parse "refs/tags/$CheckTag^{commit}") -ne $head) { throw "$CheckTag does not point at the checked-out commit $head." }
    $problem = Get-TagMessageProblem ((git -C $repoDir tag -l --format='%(contents)' $CheckTag) -join "`n") $key
    if ($problem) { throw "$CheckTag carries no full test gate pass for this code: $problem. $howToTag" }
    Write-Output "$CheckTag carries a full test gate pass for this code (key $key)."
    return
}

$dirty = git -C $repoDir status --porcelain --untracked-files=all -- $codePaths
if ($dirty) { throw "Commit or stash these first; a pass is kept for committed code only:`n$($dirty -join "`n")" }
if ($Tag) {
    # Checked before the gate, not after six minutes of tests.
    if (-not (Test-PlainVersion $Tag)) { throw "-Tag takes a plain version like 1.2.3 (release.yml refuses others), not '$Tag'." }
    if (git -C $repoDir tag -l "v$Tag") { throw "The tag v$Tag already exists." }
    git -C $repoDir fetch origin main
    if ($LASTEXITCODE -ne 0) { throw 'git fetch origin main failed.' }
    if (git -C $repoDir ls-remote --tags origin "refs/tags/v$Tag") { throw "The tag v$Tag already exists on origin." }
    if ($head -ne (git -C $repoDir rev-parse origin/main)) { throw 'Releases are tagged on the pushed main: HEAD is not origin/main.' }
}

# In the shared .git folder, so a pass in a worktree still counts when main is tagged from the main checkout.
$gateDir = Join-Path (git -C $repoDir rev-parse --path-format=absolute --git-common-dir) 'pointling-test-gate'
foreach ($record in Get-ChildItem $gateDir -Filter 'skipped-*.txt' -ErrorAction SilentlyContinue) {
    Write-Warning "A copy was published without tests: $((Get-Content $record.FullName -Raw).Trim()). The next publish.ps1 without -SkipTests clears this."
}
$stampPath = Join-Path $gateDir "$key.txt"
Push-Location $windowsDir # Where global.json picks the SDK, for the run and the stamp.
try {
    $sdk = dotnet --version
    $why = if ($Force) { '-Force' } elseif (-not (Test-Path $stampPath)) { 'no pass for this code yet' }
        elseif ($Tag) { Get-StaleReason (ConvertFrom-StringData (Get-Content $stampPath -Raw)) (Get-Date) $sdk }
    if ($why) {
        # MSBuild imports these from any folder above a project, outside the key and the dirty check, so they could narrow the gate.
        for ($dir = $windowsDir; $dir; $dir = Split-Path $dir) {
            $found = 'Directory.Build.props', 'Directory.Build.targets', 'Directory.Build.rsp' | ForEach-Object { Join-Path $dir $_ } | Where-Object { Test-Path $_ }
            if ($found) { throw "MSBuild would import $($found -join ', ') into the test build, and the code key leaves it out: move it, or key it in test-all.ps1." }
        }
        $ignored = git -C $repoDir ls-files -o -i --exclude-standard -- 'windows/*.user' 'windows/*.rsp' 'windows/*.runsettings' 'windows/*Directory.Build.*'
        if ($ignored) { Write-Warning "Git-ignored files that can change what the gate runs (the rate check below still applies): $($ignored -join ', ')" }
        Write-Output "Running the full test gate ($why); about 6 min."
        $testsDir = Join-Path $windowsDir 'Clicky.Windows.Tests'
        $resultsDir = Join-Path $testsDir 'TestResults'
        $coverageFile = Join-Path $resultsDir 'coverage.cobertura.xml'
        $trxFile = Join-Path $resultsDir 'test-all.trx'
        Remove-Item $coverageFile, $trxFile -ErrorAction SilentlyContinue
        # Serial: the timing tests flake under parallel instrumented load, and coverlet reports nothing when a test fails.
        # A test stuck for 3 min (the longest takes about 8 s) ends the run red instead of hanging publish.ps1.
        dotnet test $testsDir -p:CollectCoverage=true --logger 'trx;LogFileName=test-all.trx' --results-directory $resultsDir `
            --blame-hang --blame-hang-timeout 3m -- xUnit.ParallelizeTestCollections=false
        $failure = if ($LASTEXITCODE -ne 0) { 'a test failed, or coverage is under 100% line + branch (see above)' }
            elseif (-not (Test-Path $coverageFile)) { 'dotnet test wrote no coverage.cobertura.xml' }
            elseif ($rates = (Get-CoverageProblem (Get-Content $coverageFile -Raw)) -join '; ') {
                "$rates, though dotnet test passed: something lowered the threshold or narrowed the tests (a git-ignored file warned about above?)" }
        New-Item -ItemType Directory -Force $gateDir | Out-Null
        if ($failure) {
            $failedTests = if (Test-Path $trxFile) { Get-UnpassedTests (Get-Content $trxFile -Raw) }
            $lastGreen = Get-ChildItem $gateDir -Filter '*.txt' | Where-Object Name -match '^[0-9a-f]{16}\.txt$' | Sort-Object LastWriteTime |
                Select-Object -Last 1 | ForEach-Object { (ConvertFrom-StringData (Get-Content $_.FullName -Raw)).sha }
            $report = @("$(Get-Date -Format s) FAILED at $(git -C $repoDir rev-parse --short $head) (key $key): $failure"
                '  Tests that did not pass:'; if ($failedTests) { $failedTests | ForEach-Object { "    $_" } } elseif (Test-Path $trxFile) { '    none' }
                else { '    unknown: no trx was written (a build error?)' }
                if ($lastGreen) { "  Commits since the last pass ($lastGreen):"; git -C $repoDir log --oneline "$lastGreen..$head" | ForEach-Object { "    $_" } }
                else { '  No earlier pass is recorded.' })
            Add-Content (Join-Path $gateDir 'failures.log') $report
            Remove-Item $stampPath -ErrorAction SilentlyContinue # A red -Force run withdraws this code's earlier pass.
            Write-Output $report
            throw "Full test gate FAILED: $failure. No pass is stamped for this code; this run is in $(Join-Path $gateDir 'failures.log')."
        }
        # The run took minutes: its pass counts only for the commit it started on, with no code edited since.
        if ((git -C $repoDir rev-parse HEAD) -ne $head -or (git -C $repoDir status --porcelain --untracked-files=all -- $codePaths)) {
            throw "HEAD moved or the code changed during the run, so it proves nothing for $head; no pass is stamped. Run it again." }
        $coverage = ([xml](Get-Content $coverageFile -Raw)).coverage
        "date=$(Get-Date -Format s)", "sdk=$sdk", "sha=$(git -C $repoDir rev-parse --short $head)",
            "line-rate=$($coverage.'line-rate')", "branch-rate=$($coverage.'branch-rate')" | Set-Content $stampPath
    }
} finally { Pop-Location }
Write-Output "Full test gate passed for this code (key $key): $((Get-Content $stampPath) -join ', ')"

if ($Tag) {
    git -C $repoDir tag -a "v$Tag" $head -m "Pointling $Tag" -m "$gateLinePrefix$key"
    if ($LASTEXITCODE -ne 0) { throw 'git tag failed.' }
    Write-Output "Tagged v$Tag. Release it with: git push origin v$Tag"
}
