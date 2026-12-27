#Requires -Version 7.4
<#
.SYNOPSIS
Record or assess an isolated Windows installation at the 72-hour and 30-day checkpoints.
No service control, setup, commands to devices or automation state changes.
Only a recording with CaptureStartUtc and IntervalSeconds can pass. Older CSVs still show their other checks.
.EXAMPLE
./scripts/Test-Soak.ps1 -Capture -Path D:\WatLab\resident.csv -Hours 720
.EXAMPLE
./scripts/Test-Soak.ps1 -Path D:\WatLab\resident.csv -Hours 72 -Json D:\WatLab\day3.json
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Path,
    [ValidateSet(72,720)][int]$Hours=72,
    [switch]$Capture,
    [string]$HealthPath,
    [string]$Json,
    [switch]$RequirePass
)
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
if($Json -and (Test-Path -LiteralPath $Json)){throw 'Choose a new result file.'}
if($Capture){
    if(!$IsWindows){throw 'Recording requires a Windows test installation.'}
    if(Test-Path -LiteralPath $Path){throw 'Choose a new sample file.'}
    # Extra sample to cover the time between starting the timer and the first complete pair.
    $null=& "$PSScriptRoot/Measure.ps1" -Minutes ($Hours*60+1) -IntervalSeconds 60 -Output $Path -Profile 'soak'
}
if(!(Test-Path -LiteralPath $Path -PathType Leaf)){throw 'Missing measurement file.'}
$parameters=@{Path=$Path;MinimumHours=$Hours;WarmupMinutes=60;MaxGapMinutes=10
    PairedUtcTicks=[Collections.Generic.HashSet[long]]::new()}
$optional=@{}
if($HealthPath){$optional.HealthPath=$HealthPath}
$combined=& "$PSScriptRoot/Measure-Budget.ps1" @parameters @optional
# Measurements are portable. Use the processor count recorded on the target machine.
$limit=120 * [Math]::Max(1,[int]$combined.LogicalProcessors)
$details=@(& "$PSScriptRoot/Measure-Report.ps1" @parameters -ExcludeWarmupCpu -MaxCpuMsPerMinute $limit |
    Where-Object Role -in 'Service','Agent')
$present=@($details | Where-Object Result -ne 'NoData' | ForEach-Object Role)
$missing=@('Service','Agent' | Where-Object {$_ -notin $present})
$problem=@($details | Where-Object Assessment -eq 'Attention')
$incomplete=@($details | Where-Object Assessment -ne 'Pass')
$result=if($combined.Result -in 'Interrupted','Over','Unhealthy' -or $problem.Count){'Attention'}
    elseif($combined.Result -ne 'Pass' -or $combined.SampleCoverage.Result -ne 'Pass' -or
        $missing.Count -or $incomplete.Count){'Incomplete'}
    else{'Pass'}
$report=[pscustomobject]@{
    ResourceContinuity=$result
    MinimumHours=$Hours
    MissingRoles=$missing
    Combined=$combined
    Processes=$details
}
if($Json){
    # Never overwrite a sample file, even after hours of recording.
    $stream=[IO.File]::Open($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Json),
        [IO.FileMode]::CreateNew,[IO.FileAccess]::Write)
    try{
        $bytes=[Text.Encoding]::UTF8.GetBytes(($report | ConvertTo-Json -Depth 10))
        $stream.Write($bytes,0,$bytes.Length)
    } finally {$stream.Dispose()}
}
$report
if($RequirePass -and $result -ne 'Pass'){throw "Resource continuity is $result at the $Hours hour checkpoint."}
