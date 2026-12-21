# Run only after a locked restore. Fail empty, partial or accidentally skipped suites.
[CmdletBinding()]
param([switch]$NoBuild)
$ErrorActionPreference='Stop'
$results = Join-Path $PSScriptRoot '../artifacts/test-results'
function Invoke-SourceTests([string]$Suite, [int]$Minimum) {
    $options = if ($NoBuild) { @('--no-build') } else { @('--no-restore') }
    $log = "$Suite-$([guid]::NewGuid().ToString('N')).trx"
    dotnet test "$PSScriptRoot/../tests/$Suite" -c Release @options --logger "trx;LogFileName=$log" --results-directory $results
    if ($LASTEXITCODE) { throw "Tests failed in $Suite" }
    [xml]$trx=Get-Content -Raw -LiteralPath (Join-Path $results $log)
    $counts=$trx.TestRun.ResultSummary.Counters
    if ([int]$counts.passed -lt $Minimum -or $counts.passed -ne $counts.total) {throw "Incomplete $Suite"}
}
Invoke-SourceTests 'WinAutoTask.Core.Tests' 79
if ($IsWindows) {Invoke-SourceTests 'WinAutoTask.Tests' 132}
