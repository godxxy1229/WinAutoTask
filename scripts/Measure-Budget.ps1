<#
.SYNOPSIS
Checks the combined idle target of the service and the agent in one CSV from Measure.ps1. Reads files and changes nothing else.

.DESCRIPTION
Adds the CPU time and private working set of the service and every signed-in agent, sample by sample. The settings window
is left out. WarmupMinutes excludes resource costs only. Continuity and health are checked from the first sample. Needs no elevation and no installed WinAutoTask.

CPU is the average share of all logical processors of the recorded PC. Measure.ps1 records their number. For an older CSV,
pass -LogicalProcessors with the number of the recorded PC. The number of this PC is never used.
Memory is the highest median over complete rolling hours. PeakMiB also shows short peaks.
SampleCoverage counts complete pairs against the recorded schedule. PairedPercent still counts observed rows.
Older files without a schedule get NotAssessed for SampleCoverage.

Result is one of
  Over         The CPU average or one hour of memory exceeds its target.
  Interrupted  The service or an agent restarted, started, ended or was not running.
  Unhealthy    The health task ended with an error during the recording. Only checked with -HealthPath.
  Incomplete   The recording is too short, has gaps or lacks a required value.
  Pass         None of these. Without -HealthPath, Health is NotProvided and nothing is known about responses.

.EXAMPLE
.\Measure-Budget.ps1 -Path .\trend.csv
.EXAMPLE
.\Measure-Budget.ps1 -Path .\old.csv -LogicalProcessors 4 -HealthPath .\health.csv -Json .\budget.json
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Path,
    # Logical processors of the recorded PC. 0 uses the number in the CSV.
    [ValidateRange(0,4096)][int]$LogicalProcessors=0,
    # A copy of measure\health.csv from the same PC and period.
    [string]$HealthPath,
    [ValidateRange(0.0001,100)][double]$MaxCpuPercent=0.2,
    [ValidateRange(1,100000)][double]$MaxPrivateWorkingSetMiB=100,
    [ValidateRange(0.1,8760)][double]$MinimumHours=72,
    [ValidateRange(0,1440)][int]$WarmupMinutes=60,
    # Longest time without a complete pair. Sleep would otherwise lower the CPU average.
    [ValidateRange(1,60)][double]$MaxGapMinutes=10,
    [string]$Json,
    # Test-Soak shares the exact instants used for the hourly medians with Measure-Report.
    [Collections.Generic.HashSet[long]]$PairedUtcTicks
)
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
. "$PSScriptRoot/Measure-Coverage.ps1"
$invariant=[Globalization.CultureInfo]::InvariantCulture
$minimumCoverage=95
$minimumHourValues=3
if($Json -and (Test-Path -LiteralPath $Json)){throw 'Choose a new JSON file.'}

function ConvertTo-WatTime([string]$text){[DateTimeOffset]::Parse($text,$invariant,[Globalization.DateTimeStyles]::AssumeUniversal).UtcDateTime}
# Export-Csv may use a decimal comma. Blank means the value could not be read. A running process never has 0 bytes.
function ConvertTo-WatNumber([string]$text){
    $number=0.0
    if($text -and [double]::TryParse($text.Replace(',','.'),[Globalization.NumberStyles]::Float,$invariant,[ref]$number) -and $number -ge 0 -and ![double]::IsInfinity($number)){return $number}
    return $null
}
function Update-WatHour($run){
    $sorted=$run.Sorted
    if($sorted.Count -lt $minimumHourValues){return}
    $middle=$sorted.Count -shr 1
    $median=$sorted[$middle]
    if($sorted.Count % 2 -eq 0){$median=($sorted[$middle-1]+$median)/2}
    if($median -gt $run.Highest){$run.Highest=$median}
}
# All rows of one sample share the same time. Only a sample with the service and at least one agent is a pair.
function Add-WatSample($run,$rows){
    $at=ConvertTo-WatTime $rows[0].Utc
    if($plan -and !$plan.Issue){
        $slot=Get-WatSampleSlot $plan $at
        if(!$run.Samples -and ($at-$plan.Start).TotalMinutes -gt $MaxGapMinutes){
            $plan.Issue="The first sample is more than $MaxGapMinutes minutes after CaptureStartUtc"
        }
    }
    if($null -eq $run.First){$run.First=$at}
    if($null -ne $run.Last -and $at -lt $run.Last){$run.Backwards++}
    $run.Last=$at
    if($null -eq $run.PriorAt){$run.PriorAt=$at}
    # Do not reset the previous sample when warm-up ends. A suspend, reboot or
    # collection failure can span the entire warm-up interval.
    $run.Samples++
    if(($at-$run.First).TotalMinutes -ge $WarmupMinutes){$run.AfterWarmup++}
    $service=@(foreach($row in $rows){if($row.Role -eq 'Service'){$row}})
    $agents=@(foreach($row in $rows){if($row.Role -eq 'Agent'){$row}})
    foreach($row in $service){if($row.ServiceState -and $row.ServiceState -ne 'Running'){$run.NotRunning++;break}}
    $gone=$false
    if($service.Count -and $service[0].ProcessId -eq '0'){$run.ServiceAbsent++;$gone=$true}
    if($agents.Count -and $agents[0].ProcessId -eq '0'){$run.AgentAbsent++;$gone=$true}
    if($gone -or $service.Count -ne 1 -or !$agents.Count -or !$service[0].ServiceState){return}
    $all=$service+$agents
    # The start time is the last column. Without its ending the row was cut off by a power loss.
    $keys=foreach($row in $all){
        if($row.StartedUtc -notlike '*Z'){return}
        "$($row.Role) $($row.ProcessId) $($row.StartedUtc)"
    }
    if($agents.Count -gt 1){[array]::Sort($keys)}
    $key=$keys -join ','
    if($run.Key -and $run.Key -ne $key){$run.Changes++;$run.Start=$null}
    $run.Key=$key
    $cpu=0.0
    $memory=0.0
    foreach($row in $all){
        $ms=ConvertTo-WatNumber $row.CpuMs
        $mib=ConvertTo-WatNumber $row.PrivateWorkingSetMiB
        if($null -eq $ms -or !$mib){return}
        $cpu+=$ms
        $memory+=$mib
        if($hasProcessors){$run.Processors[[string]$row.LogicalProcessors]=$true}
    }
    $elapsed=$at-$run.PriorAt
    $gap=$elapsed.TotalMinutes
    if($gap -gt $run.LongestGap){$run.LongestGap=$gap}
    if($run.PriorKey -eq $key -and $gap -gt 0 -and $gap -le $MaxGapMinutes){
        if($cpu -lt $run.PriorCpu){$run.Backwards++;$run.Start=$null}
        else {
            # Keep exact elapsed time. Summing fractional minutes can put 0.2% just over the limit.
            $run.ObservedTicks+=$elapsed.Ticks
            if(($run.PriorAt-$run.First).TotalMinutes -ge $WarmupMinutes){
                $run.CpuMs+=$cpu-$run.PriorCpu
                $run.CpuTicks+=$elapsed.Ticks
            }
        }
    }else{$run.Start=$null}
    $run.PriorAt=$at;$run.PriorKey=$key;$run.PriorCpu=$cpu
    $run.Pairs++
    if($plan -and !$plan.Issue){
        $complete=$true
        foreach($row in $all){
            if(!(Test-WatSampleValues $row $at)){$complete=$false;break}
        }
        if($complete -and $slots.Add($slot) -and $null -ne $PairedUtcTicks){
            [void]$PairedUtcTicks.Add($at.Ticks)
        }
    }
    if(($at-$run.First).TotalMinutes -lt $WarmupMinutes){return}
    $run.MemoryCount++
    $run.MemorySum+=$memory
    if($memory -gt $run.Peak){$run.Peak=$memory}
    # Keep only the current hour. A restart or excessive gap starts a new continuous span.
    $window=$run.Window
    $sorted=$run.Sorted
    if($null -eq $run.Start){$run.Start=$at;$window.Clear();$sorted.Clear()}
    $cut=$at.AddHours(-1)
    while($window.Count -and $window.Peek().At -le $cut){
        $old=$window.Dequeue()
        # Include the first [start,start+1h) and any changes between irregularly spaced samples.
        if($old.At -eq $run.Start){Update-WatHour $run}
        $sorted.RemoveAt($sorted.BinarySearch($old.MiB))
        if($old.At -lt $cut){Update-WatHour $run}
    }
    $window.Enqueue([pscustomobject]@{At=$at;MiB=$memory})
    $index=$sorted.BinarySearch($memory)
    if($index -lt 0){$index=-bnot $index}
    $sorted.Insert($index,$memory)
    # (at-1h,at] includes the trailing full hour even when the recording ends mid-hour.
    if($cut -ge $run.Start){Update-WatHour $run}
}

$run=[pscustomobject]@{First=$null;Start=$null;Last=$null;Samples=0;AfterWarmup=0;Pairs=0;ServiceAbsent=0;AgentAbsent=0;NotRunning=0;Changes=0;Backwards=0
    Key='';ObservedTicks=0L;MemoryCount=0;PriorAt=$null;PriorKey='';PriorCpu=0.0;CpuMs=0.0;CpuTicks=0L;LongestGap=0.0;MemorySum=0.0;Peak=0.0;Processors=@{}
    Highest=$null;Window=[Collections.Generic.Queue[object]]::new();Sorted=[Collections.Generic.List[double]]::new()}
$columns=$null
$slots=[Collections.Generic.HashSet[long]]::new()
$lacking=@()
$hasProcessors=$false
$sample=New-Object Collections.Generic.List[object]
Import-Csv -LiteralPath $Path | ForEach-Object {
    if($null -eq $columns){
        $columns=@($_.PSObject.Properties | ForEach-Object {$_.Name})
        foreach($name in 'Utc','Role','ProcessId'){if($columns -notcontains $name){throw "Not a WinAutoTask resource CSV. Missing column $name"}}
        $lacking=@('ServiceState','StartedUtc','CpuMs','PrivateWorkingSetMiB' | Where-Object {$columns -notcontains $_})
        $hasProcessors=$columns -contains 'LogicalProcessors'
        $plan=New-WatSamplePlan $_ $columns
        if($plan){
            foreach($name in 'PrivateMiB','Handles','GDIObjects','UserObjects'){
                if($columns -notcontains $name){$plan.Issue="The CSV has no $name";break}
            }
        }
    }
    if($plan){Confirm-WatSamplePlan $plan $_}
    if($lacking.Count -or !$_.Role -or !$_.ProcessId){return}
    if($sample.Count -and $sample[0].Utc -ne $_.Utc){Add-WatSample $run $sample.ToArray();$sample.Clear()}
    $sample.Add($_)
}
if($null -eq $columns){throw 'The CSV has no rows.'}
if($sample.Count){Add-WatSample $run $sample.ToArray()}

$over=New-Object Collections.Generic.List[string]
$interrupted=New-Object Collections.Generic.List[string]
$unhealthy=New-Object Collections.Generic.List[string]
$missing=New-Object Collections.Generic.List[string]
foreach($name in $lacking){$missing.Add("The CSV has no $name")}
$scheduled=Get-WatSampleCoverage $plan $slots $run.Last $MinimumHours $WarmupMinutes
if($scheduled.Result -eq 'Incomplete'){foreach($reason in $scheduled.Reasons){$missing.Add($reason)}}

$recorded=@($run.Processors.Keys | ForEach-Object {if($_ -match '^[1-9][0-9]{0,3}$' -and [int]$_ -le 4096){[int]$_}else{0}} | Sort-Object -Unique)
$known=@($recorded | Where-Object {$_ -gt 0})
if($LogicalProcessors -and @($known | Where-Object {$_ -ne $LogicalProcessors}).Count){
    throw "The CSV was recorded with $($known -join ' and ') logical processors. Leave out -LogicalProcessors."
}
$processors=$LogicalProcessors
if(!$processors -and $recorded.Count -eq 1 -and $known.Count -eq 1){$processors=$known[0]}
if(!$processors){$missing.Add('The number of logical processors is unknown. Pass -LogicalProcessors with the number of the recorded PC')}

$hours=0.0
$coverage=0.0
$afterCoverage=0.0
$cpuPercent=$null
$cpuMinutes=$run.CpuTicks/[timespan]::TicksPerMinute
$highest=$run.Highest
if($run.Samples){
    $hours=($run.Last-$run.First).TotalHours
    $coverage=100*$run.Pairs/$run.Samples
    if($run.AfterWarmup){$afterCoverage=100*$run.MemoryCount/$run.AfterWarmup}
    $run.LongestGap=[math]::Max($run.LongestGap,($run.Last-$run.PriorAt).TotalMinutes)
    if($processors -and $run.CpuTicks -gt 0){$cpuPercent=100*$run.CpuMs/($run.CpuTicks/[timespan]::TicksPerMillisecond*$processors)}
}
# Less than an hour is too short to call the target missed.
if($null -ne $cpuPercent -and $cpuMinutes -ge 60 -and $cpuPercent -gt $MaxCpuPercent){$over.Add("CPU averaged $([math]::Round($cpuPercent,4))%. The target is $MaxCpuPercent%")}
if($null -ne $highest -and $highest -gt $MaxPrivateWorkingSetMiB){$over.Add("Private working set was $([math]::Round($highest,2)) MiB in one hour. The target is $MaxPrivateWorkingSetMiB MiB")}

if($run.Changes){$interrupted.Add("The service or an agent restarted, started or ended $($run.Changes) time(s)")}
if($run.NotRunning){$interrupted.Add("Windows did not report the service as Running in $($run.NotRunning) sample(s)")}
if($run.ServiceAbsent){$interrupted.Add("The service process was missing from $($run.ServiceAbsent) sample(s)")}
if($run.AgentAbsent){$interrupted.Add("No agent was running in $($run.AgentAbsent) sample(s)")}

if(!$lacking.Count){
    # Measure.ps1 may take its last sample a few seconds before the full time since its first one.
    if($hours -lt $MinimumHours-1/60){$missing.Add("The recording covers $([math]::Round($hours,2)) of $MinimumHours hours")}
    if($afterCoverage -lt $minimumCoverage){$missing.Add("Only $([math]::Round($afterCoverage,1))% of post-warm-up samples are complete")}
    if($coverage -lt $minimumCoverage){$missing.Add("Only $([math]::Round($coverage,1))% of the samples have every value of the service and an agent")}
    if($run.LongestGap -gt $MaxGapMinutes){$missing.Add("No complete pair for $([math]::Round($run.LongestGap,1)) minutes")}
    if($run.Backwards){$missing.Add("The clock or the CPU time went backwards $($run.Backwards) time(s)")}
    if($cpuMinutes -lt 60){
        $missing.Add("Only $([math]::Round($cpuMinutes,2)) minutes of paired CPU readings after warm-up. At least 60 are required")
        if($null -ne $cpuPercent -and $cpuPercent -gt $MaxCpuPercent){
            $missing.Add("Short CPU sample exceeded the target ($([math]::Round($cpuPercent,4))%)")
        }
    }
    if($hours -gt 0 -and $run.ObservedTicks -lt ($run.Last-$run.First).Ticks*$minimumCoverage/100){
        $missing.Add('Less than 95% of elapsed time was observed continuously')
    }
    if($null -eq $highest){$missing.Add("No continuous full hour has $minimumHourValues complete pairs after warm-up")}
}

$health='NotProvided'
$healthRuns=$null
$healthFailures=$null
$healthPercent=$null
if($HealthPath){
    $healthRuns=0;$healthFailures=0;$healthMs=0.0;$healthGap=0.0
    $priorRun=$run.First
    $checked=$false
    foreach($row in @(Import-Csv -LiteralPath $HealthPath)){
        if(!$checked){
            foreach($name in 'utc','exit','cpu_ms'){if(!$row.PSObject.Properties[$name]){throw "Not a WinAutoTask health CSV. Missing column $name"}}
            $checked=$true
        }
        if($null -eq $run.First -or !$row.exit){continue}
        $at=ConvertTo-WatTime $row.utc
        if($at -lt $run.First -or $at -gt $run.Last){continue}
        $healthRuns++
        if($row.exit -ne '0'){$healthFailures++}
        $ms=ConvertTo-WatNumber $row.cpu_ms
        if($null -ne $ms){$healthMs+=$ms}
        $healthGap=[math]::Max($healthGap,($at-$priorRun).TotalMinutes)
        $priorRun=$at
    }
    $minutes=0.0
    if($null -ne $run.First){
        $minutes=($run.Last-$run.First).TotalMinutes
        $healthGap=[math]::Max($healthGap,($run.Last-$priorRun).TotalMinutes)
    }
    if($processors -and $healthRuns -and $minutes -gt 0){$healthPercent=[math]::Round(100*$healthMs/($minutes*60000*$processors),4)}
    if($healthFailures){$health='Failed';$unhealthy.Add("The health task ended with an error in $healthFailures of $healthRuns run(s)")}
    elseif(!$healthRuns){$health='Incomplete';$missing.Add('The health CSV has no run during the recording')}
    elseif($healthGap -gt $MaxGapMinutes){$health='Incomplete';$missing.Add("The health CSV has no run for $([math]::Round($healthGap,1)) minutes")}
    else{$health='Ok'}
}

$report=[pscustomobject][ordered]@{
    Result=$(if($over.Count){'Over'}elseif($interrupted.Count){'Interrupted'}elseif($unhealthy.Count){'Unhealthy'}elseif($missing.Count){'Incomplete'}else{'Pass'})
    CpuPercent=$(if($null -ne $cpuPercent){[math]::Round($cpuPercent,4)});MaxCpuPercent=$MaxCpuPercent
    LogicalProcessors=$(if($processors){$processors})
    HighestHourMiB=$(if($null -ne $highest){[math]::Round($highest,2)});MaxPrivateWorkingSetMiB=$MaxPrivateWorkingSetMiB
    AverageMiB=$(if($run.MemoryCount){[math]::Round($run.MemorySum/$run.MemoryCount,2)});PeakMiB=$(if($run.MemoryCount){[math]::Round($run.Peak,2)})
    PostWarmupPairedPercent=[math]::Round($afterCoverage,1)
    SampleCoverage=$scheduled
    ObservedHours=[math]::Round($run.ObservedTicks/[timespan]::TicksPerHour,2);CpuMinutes=[math]::Round($cpuMinutes,2)
    Hours=[math]::Round($hours,2);PairedPercent=[math]::Round($coverage,1);LongestGapMinutes=[math]::Round($run.LongestGap,1);ProcessChanges=$run.Changes
    Health=$health;HealthRuns=$healthRuns;HealthFailures=$healthFailures;HealthCpuPercent=$healthPercent
    Reasons=@($over)+@($interrupted)+@($unhealthy)+@($missing)
}
if($Json){ConvertTo-Json -InputObject $report -Depth 4 | Set-Content -LiteralPath $Json -Encoding UTF8}
$report
