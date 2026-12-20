<#
Runs the Windows tests for a release (release.yml) or a pull request (tests.yml), then runs any that failed once more, alone.
A test that fails both times fails the run; one that passes on the retry is named in the log as flaky.
Why: the shared CI runner is slow and busy, and each release run tripped a different timing test (5 Dec 2026),
while the full suite, with coverage, passes on the owner's PC before every merge, test copy and release (the tag carries the proof).
#>
param(
    [string]$Filter = 'Category!=RealDesktop',
    [int]$MaxRetried = 5 # More failures than this is a real break, not timing: no retry.
)
$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot '..\..\windows\Clicky.Windows.Tests'
$results = Join-Path ([IO.Path]::GetTempPath()) "clicky-test-results-$PID"
$runSettings = @('--', 'xUnit.ParallelizeTestCollections=false')

dotnet test $project --filter $Filter --logger 'trx;LogFileName=all.trx' --results-directory $results `
    --blame-hang --blame-hang-timeout 3m @runSettings
if ($LASTEXITCODE -eq 0) { exit 0 }

$trxPath = Join-Path $results 'all.trx'
if (-not (Test-Path $trxPath)) { throw 'The tests failed before writing results (a build error or a hang): no retry.' }
$namespace = @{ t = 'http://microsoft.com/schemas/VisualStudio/TeamTest/2010' }
$failedIds = Select-Xml -Path $trxPath -Namespace $namespace -XPath "//t:UnitTestResult[@outcome='Failed']" |
    ForEach-Object { $_.Node.testId }
$failedMethods = $failedIds | ForEach-Object {
    $method = (Select-Xml -Path $trxPath -Namespace $namespace -XPath "//t:UnitTest[@id='$_']/t:TestMethod").Node
    "$($method.className).$($method.name)"
} | Sort-Object -Unique
if (-not $failedMethods) { throw 'dotnet test failed but no test is marked failed (a crash or the hang detector): no retry.' }
if ($failedMethods.Count -gt $MaxRetried) { throw "$($failedMethods.Count) tests failed; more than $MaxRetried is a real break: no retry." }

Write-Host "Retrying once, alone: $($failedMethods -join ', ')"
$retryFilter = ($failedMethods | ForEach-Object { "FullyQualifiedName~$_" }) -join '|'
dotnet test $project --no-build --filter $retryFilter --blame-hang --blame-hang-timeout 3m @runSettings
if ($LASTEXITCODE -ne 0) { throw "Failed again on the retry: $($failedMethods -join ', ')" }
Write-Host "::warning::Flaky on this runner (passed on the retry): $($failedMethods -join ', ')"
