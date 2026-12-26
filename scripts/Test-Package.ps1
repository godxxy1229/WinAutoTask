[CmdletBinding()]
param(
    [string]$Output,
    [ValidateSet('x64','arm64')][string]$Arch='x64',
    [ValidatePattern('\S')][string]$Screens='artifacts/screens'
)
if(!$Output){$Output="artifacts\beta29\$Arch"}
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest

# A successful process exit alone does not prove the packaged checks ran to completion.
function Assert-WatCountdown([string[]]$Lines,[int]$ExitCode){
    $summary=@($Lines -cmatch '^PASS countdown check:')
    if($ExitCode -ne 0 -or $summary.Count -ne 1 -or
        $summary[0] -cnotmatch '^PASS countdown check: (\d+) layouts, (\d+) decisions$' -or
        [int]$Matches[1] -lt 540 -or [int]$Matches[2] -lt 8){
        throw 'Offline countdown check failed or incomplete'
    }
}
function Assert-WatUiChecks([string[]]$Lines,[int]$ExitCode,[string]$Language){
    if($ExitCode -ne 0 -or !($Lines -cmatch "^PASS \($Language\): ")){throw "UI checks failed or incomplete for $Language"}
    foreach($group in 'pause queue','edit journey','holiday and skip expiry'){
        if(!($Lines -cmatch "^PASS $group-$Language(?:$|:)")){throw "UI checks missing $group for $Language"}
    }
}

# Resolve a caller-supplied path before changing directory. The default stays relative to the repository.
if($PSBoundParameters.ContainsKey('Screens')){
    $Screens=$ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Screens)
}
$prev=$env:WAT_TEST_LANGUAGE
Push-Location (Join-Path $PSScriptRoot '..')
try {
    $target=(Resolve-Path -LiteralPath $Output).Path
    $out=Join-Path (Get-Location) ('artifacts\smoke-'+[guid]::NewGuid().ToString('N'))
    $harness=Join-Path $out 'runner'
    dotnet restore tests/WinAutoTask.UiChecks --locked-mode
    if($LASTEXITCODE){throw 'UI harness restore failed'}
    dotnet publish tests/WinAutoTask.UiChecks -c Release -r win-$Arch --self-contained true --no-restore -o $harness
    if($LASTEXITCODE){throw 'UI harness publish failed'}
    foreach($flavor in 'Lite','Offline'){
        $app=Join-Path $target "$flavor\app"
        $expected=@{}
        foreach($entry in (Get-Content -LiteralPath (Join-Path $target "$flavor\SHA256SUMS"))) {
            if ($entry -notmatch '^([a-fA-F0-9]{64})  (.+)$') {throw 'Invalid SHA256SUMS'}
            $expected.Add($Matches[2],$Matches[1])
        }
        $files=Get-ChildItem -File -Recurse -LiteralPath $app
        if ($files.Count -ne $expected.Count) {throw 'File count mismatch'}
        foreach($file in $files) {
            $relative=$file.FullName.Substring($app.Length+1)
            if ((Get-FileHash -LiteralPath $file.FullName).Hash -ne $expected[$relative]) {throw "Checksum mismatch: $relative"}
        }
        Write-Output "PASS $flavor $($files.Count) checksums"
    }
    $app=Join-Path $out 'app'
    Copy-Item -LiteralPath (Join-Path $target 'Offline\app') -Destination $app -Recurse
    $report=Join-Path $out 'countdown.txt'
    $check=Start-Process -FilePath (Join-Path $app 'WinAutoTask.Agent.exe') -ArgumentList '--check-countdown' -WindowStyle Hidden -PassThru -RedirectStandardOutput $report
    try {
        if (!$check.WaitForExit(60000)) {
            $check.Kill()
            throw 'Offline countdown check timed out'
        }
        $check.WaitForExit()
        $lines=Get-Content -LiteralPath $report
        $lines
        Assert-WatCountdown $lines $check.ExitCode
    } finally { $check.Dispose() }
    # Test the published libraries without modifying the installer payload.
    foreach($ext in 'exe','dll','deps.json','runtimeconfig.json'){
        Copy-Item -LiteralPath (Join-Path $harness "WinAutoTask.UiChecks.$ext") -Destination $app
    }
    foreach($lang in 'ko','en'){
        $env:WAT_TEST_LANGUAGE=$lang
        $uiLines=@()
        & (Join-Path $app 'WinAutoTask.UiChecks.exe') $Screens | Tee-Object -Variable uiLines
        Assert-WatUiChecks $uiLines $LASTEXITCODE $lang
    }
} finally {
    $env:WAT_TEST_LANGUAGE=$prev
    Pop-Location
}
