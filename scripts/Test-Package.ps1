[CmdletBinding()]
param([string]$Output,[ValidateSet('x64','arm64')][string]$Arch='x64')
if(!$Output){$Output="artifacts\beta23\$Arch"}
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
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
        if ($check.ExitCode -ne 0 -or !($lines -match '^PASS countdown check')) {throw 'Offline countdown check failed'}
    } finally { $check.Dispose() }
    # Test the published libraries without modifying the installer payload.
    foreach($ext in 'exe','dll','deps.json','runtimeconfig.json'){
        Copy-Item -LiteralPath (Join-Path $harness "WinAutoTask.UiChecks.$ext") -Destination $app
    }
    foreach($lang in 'ko','en'){
        $env:WAT_TEST_LANGUAGE=$lang
        & (Join-Path $app 'WinAutoTask.UiChecks.exe') artifacts\screens
        if($LASTEXITCODE){throw "UI checks failed for $lang"}
    }
} finally {
    $env:WAT_TEST_LANGUAGE=$prev
    Pop-Location
}
