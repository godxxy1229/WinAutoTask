<#
.SYNOPSIS
Summarizes one long WinAutoTask resource CSV. Reads the file and changes nothing else.

.DESCRIPTION
Accepts the CSV from Measure.ps1 or samples.csv from Measure-Idle.ps1. Needs no elevation and no installed WinAutoTask.
Memory and handles are compared only within one process instance, identified by PID and start time. A restart
returns memory to its starting level, so a flat line across several PIDs does not show that there is no leak.

Every value a role depends on must be valid from the end of the warm-up to the last sample. The service needs
private memory and handles. The agent and desktop also need GDI and USER objects. A blank or failed reading
counts as missing. Reasons lists what kept a role from Stable and Unmeasured names the values without any data.

Result is one of
  Growing      A process instance grew past a limit.
  Interrupted  The process restarted, ended before the recording did, or the service was missing from a sample. Not a leak pass.
  Incomplete   No instance was sampled long enough, or a required value is missing for too long or too often.
  Stable       One uninterrupted, fully measured instance covers MinimumHours without growing past a limit.
  NoData       The process never appeared.

.EXAMPLE
.\Measure-Report.ps1 -Path .\WinAutoTask-20261221-090000.csv
.EXAMPLE
.\Measure-Report.ps1 -Path .\month.csv -MinimumHours 720 -Json .\month.json
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Path,
    [ValidateRange(0.1,8760)][double]$MinimumHours=72,
    # Startup allocations are left out of the comparison.
    [ValidateRange(0,1440)][int]$WarmupMinutes=60,
    [ValidateRange(0,100000)][double]$MaxPrivateGrowthMiB=10,
    [ValidateRange(0,100000)][double]$MaxHandleGrowth=100,
    [ValidateRange(0,100000)][double]$MaxGuiObjectGrowth=50,
    # Longest time without a valid value. Sampling slower than every 40 minutes raises it to 1.5 intervals, at most 90 minutes.
    [ValidateRange(1,1440)][double]$MaxGapMinutes=60,
    [string]$Json
)
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
$invariant=[Globalization.CultureInfo]::InvariantCulture
$metrics='PrivateMiB','PrivateWorkingSetMiB','WorkingSetMiB','Handles','Threads','GDIObjects','UserObjects'
$limits=@{PrivateMiB=$MaxPrivateGrowthMiB;Handles=$MaxHandleGrowth;GDIObjects=$MaxGuiObjectGrowth;UserObjects=$MaxGuiObjectGrowth}
$guiMetrics='GDIObjects','UserObjects'
# The service has no windows, so its GUI counters are never required.
$required=@{
    Service=@('PrivateMiB','Handles')
    Agent=@('PrivateMiB','Handles')+$guiMetrics
    Desktop=@('PrivateMiB','Handles')+$guiMetrics
}
$minimumValues=12
$minimumCoverage=90
$maximumReasons=20
if($Json -and (Test-Path -LiteralPath $Json)){throw 'Choose a new JSON file.'}

function Get-WatMedian($values){
    $sorted=@($values | Sort-Object)
    if(!$sorted.Count){return $null}
    $middle=[int][math]::Floor($sorted.Count/2)
    if($sorted.Count % 2){return [double]$sorted[$middle]}
    return ($sorted[$middle-1]+$sorted[$middle])/2
}
# Median of the first and last quarter. Single peaks and garbage collections barely move it.
function Get-WatGrowth($values,[double]$hours){
    if($values.Count -lt $minimumValues){return $null}
    $quarter=[int][math]::Floor($values.Count/4)
    $first=Get-WatMedian $values.GetRange(0,$quarter)
    $last=Get-WatMedian $values.GetRange($values.Count-$quarter,$quarter)
    return [pscustomobject]@{First=[math]::Round($first,2);Last=[math]::Round($last,2);Growth=[math]::Round($last-$first,2)
        # The two medians are about three quarters of the period apart. Less than a day is not projected to a daily rate.
        PerDay=$(if($hours -ge 24){[math]::Round(($last-$first)/($hours*0.75/24),3)}else{$null})}
}
# Several agents may run at once in different sessions. Only instances beyond the highest overlap are restarts.
function Get-WatPeakOverlap($instances){
    $events=@(foreach($i in $instances){
        [pscustomobject]@{At=$i.First;Order=0;Step=1}
        [pscustomobject]@{At=$i.Last;Order=1;Step=-1}
    })
    $active=0;$peak=0
    foreach($e in ($events | Sort-Object At,Order)){$active+=$e.Step;if($active -gt $peak){$peak=$active}}
    return $peak
}
# Checks one process instance. Problems describe missing data. Its length is judged separately.
function Get-WatInstanceReport($instance,[string[]]$needed,[datetime]$end){
    $minutes=($instance.Last-$instance.First).TotalMinutes
    $window=$minutes-$WarmupMinutes
    $interval=0;$gap=$null;$coverage=$null
    if($instance.Gaps.Count){
        $interval=Get-WatMedian $instance.Gaps
        $gap=($instance.Gaps | Measure-Object -Maximum).Maximum
        if($minutes -gt 0){$coverage=[math]::Min(100,100*$instance.Gaps.Count*$interval/$minutes)}
    }
    $limit=[math]::Max($MaxGapMinutes,[math]::Min(90,1.5*$interval))
    $label="PID $($instance.ProcessId)"
    $problems=New-Object Collections.Generic.List[string]
    $unmeasured=New-Object Collections.Generic.List[string]
    $growing=New-Object Collections.Generic.List[string]
    $growth=New-Object Collections.Generic.List[string]
    # A handful of samples says nothing about a percentage.
    $countable=$instance.WarmSamples -ge $minimumValues
    $sparse=$countable -and $coverage -lt $minimumCoverage
    if($gap -gt $limit){$problems.Add("$label was not sampled for $([math]::Round($gap,1)) minutes")}
    if($sparse){$problems.Add("$label has only $([math]::Round($coverage,1))% of the samples")}
    $enough=$true
    $details=@(foreach($name in @($present)+@($needed | Where-Object {$present -notcontains $_})){
        $isNeeded=$needed -contains $name
        $count=0;$change=$null;$lastValid=$null;$share=$null
        # Without a single value, the whole time after the warm-up is one gap.
        $hole=[math]::Max(0,$window)
        if($instance.Series.ContainsKey($name)){
            $series=$instance.Series[$name]
            $count=$series.Values.Count
            $hole=[math]::Max(0,[math]::Max($series.Gap,($instance.Last-$series.LastAt).TotalMinutes))
            if($count){$lastValid=$series.LastAt.ToString('O')}
            $change=Get-WatGrowth $series.Values ($minutes/60)
        }
        if($window -gt 0 -and $interval -gt 0){$share=[math]::Min(100,100*$count*$interval/$window)}
        if($change -and $limits.ContainsKey($name) -and $change.Growth -gt $limits[$name]){
            $growing.Add($name)
            $growth.Add("$label $name grew by $($change.Growth). The limit is $($limits[$name])")
        }
        if($isNeeded){
            if($count -lt $minimumValues){$enough=$false}
            if($countable -and !$count){
                $unmeasured.Add($name)
                $problems.Add("$label has no valid $name")
            }elseif($hole -gt $limit -and $hole -gt $gap){
                $problems.Add("$label has no valid $name for $([math]::Round($hole,1)) minutes" + $(if($lastValid){". Last valid at $lastValid"}))
            }elseif($countable -and !$sparse -and $share -lt $minimumCoverage){
                $problems.Add("$label has a valid $name in only $([math]::Round($share,1))% of the samples")
            }
        }
        if($change -or $isNeeded){
            [pscustomobject][ordered]@{Name=$name
                First=$(if($change){$change.First});Last=$(if($change){$change.Last});Growth=$(if($change){$change.Growth});PerDay=$(if($change){$change.PerDay})
                ValidSamples=$count
                CoveragePercent=$(if($null -ne $share){[math]::Round($share,1)})
                LongestGapMinutes=[math]::Round($hole,1)
                LastValidUtc=$lastValid}
        }
    })
    $tail=($end-$instance.Last).TotalMinutes
    return [pscustomobject]@{Instance=$instance;Label=$label;Hours=$minutes/60;Gap=$gap;Coverage=$coverage;Tail=$tail
        ReachesEnd=($tail -le $limit);Enough=$enough;Problems=$problems;Unmeasured=$unmeasured;Growing=$growing;Growth=$growth;Metrics=$details}
}

$state=[ordered]@{}
foreach($role in 'Service','Agent','Desktop'){$state[$role]=[pscustomobject]@{Instances=[ordered]@{};Absent=0;LastAbsent=$null}}
$columns=$null
$rows=0
$fileEnd=$null
$number=0.0
Import-Csv -LiteralPath $Path | ForEach-Object {
    $row=$_
    if($null -eq $columns){
        $columns=@($row.PSObject.Properties | ForEach-Object {$_.Name})
        foreach($name in 'Utc','Role','ProcessId'){if($columns -notcontains $name){throw "Not a WinAutoTask resource CSV. Missing column $name"}}
        $present=@($metrics | Where-Object {$columns -contains $_})
        $presentGui=@($guiMetrics | Where-Object {$columns -contains $_})
        $hasStart=$columns -contains 'StartedUtc'
        $hasCpu=$columns -contains 'CpuMs'
    }
    $rows++
    # A power loss can cut off the last row. It says nothing about the process.
    if(!$row.Role -or !$row.ProcessId -or -not $state.Contains($row.Role)){return}
    $target=$state[$row.Role]
    $at=[datetime]::Parse($row.Utc,$invariant,[Globalization.DateTimeStyles]::RoundtripKind)
    if($null -eq $fileEnd -or $at -gt $fileEnd){$fileEnd=$at}
    if([int]$row.ProcessId -le 0){$target.Absent++;$target.LastAbsent=$at;return}
    $key=$row.ProcessId + '|' + $(if($hasStart){$row.StartedUtc})
    if(-not $target.Instances.Contains($key)){
        # LastAt starts at the end of the warm-up, so values that begin late leave a gap as well.
        $series=@{}
        foreach($name in $present){$series[$name]=[pscustomobject]@{Values=(New-Object Collections.Generic.List[double]);LastAt=$at.AddMinutes($WarmupMinutes);Gap=0.0}}
        $target.Instances.Add($key,[pscustomobject]@{ProcessId=$row.ProcessId;First=$at;Last=$at;Samples=0;WarmSamples=0;Gaps=(New-Object Collections.Generic.List[double])
            CpuFirst=$null;CpuLast=$null;CpuFirstAt=$null;CpuLastAt=$null;Series=$series})
    }
    $instance=$target.Instances[$key]
    # A clock set back also leaves an unknown period.
    if($instance.Samples){$instance.Gaps.Add([math]::Abs(($at-$instance.Last).TotalMinutes))}
    $instance.Samples++
    $instance.Last=$at
    if($hasCpu -and $row.CpuMs){
        $instance.CpuLast=[double]::Parse($row.CpuMs,$invariant)
        $instance.CpuLastAt=$at
        if($null -eq $instance.CpuFirst){$instance.CpuFirst=$instance.CpuLast;$instance.CpuFirstAt=$at}
    }
    if(($at-$instance.First).TotalMinutes -lt $WarmupMinutes){return}
    $instance.WarmSamples++
    # GetGuiResources returns 0 when it fails. One zero is real only if the other count was read.
    $guiRead=$false
    foreach($name in $presentGui){if($row.$name -and $row.$name -ne '0'){$guiRead=$true}}
    foreach($name in $present){
        # Export-Csv may use a decimal comma. Blank means the value could not be read. A running process never has 0 bytes, handles or threads.
        if(!$row.$name -or -not [double]::TryParse($row.$name.Replace(',','.'),[Globalization.NumberStyles]::Float,$invariant,[ref]$number)){continue}
        if(-not ($number -gt 0 -or ($number -eq 0 -and $guiRead -and $guiMetrics -contains $name))){continue}
        $series=$instance.Series[$name]
        $series.Values.Add($number)
        $gap=($at-$series.LastAt).TotalMinutes
        if($gap -gt $series.Gap){$series.Gap=$gap}
        $series.LastAt=$at
    }
}
if(!$rows){throw 'The CSV has no rows.'}

$report=@(foreach($role in $state.Keys){
    $target=$state[$role]
    $instances=@($target.Instances.Values)
    if(!$instances.Count){
        [pscustomobject][ordered]@{Role=$role;Result='NoData';Instances=0;Restarts=0;AbsentSamples=$target.Absent;LongestHours=0;CoveragePercent=$null
            LongestGapMinutes=$null;EndGapMinutes=$null;CpuMsPerMinute=$null;Growing=@();Unmeasured=@();Reasons=@();Metrics=@()}
        continue
    }
    $restarts=$instances.Count-(Get-WatPeakOverlap $instances)
    $checked=@($instances | ForEach-Object {Get-WatInstanceReport $_ $required[$role] $fileEnd} | Sort-Object Hours -Descending)
    # Another session may have run longer but signed out earlier. Prefer one that is long enough and still running at the end.
    $longest=$checked | Where-Object {$_.Hours -ge $MinimumHours -and $_.ReachesEnd} | Select-Object -First 1
    if(!$longest){$longest=$checked[0]}
    $growing=@($checked | ForEach-Object {$_.Growing} | Sort-Object -Unique)
    $unmeasured=@($checked | ForEach-Object {$_.Unmeasured} | Sort-Object -Unique)
    $ended=$null -ne $target.LastAbsent -and $target.LastAbsent -gt $longest.Instance.Last
    $interrupted=New-Object Collections.Generic.List[string]
    if($restarts -gt 0){$interrupted.Add("Restarted $restarts time(s)")}
    if($role -eq 'Service' -and $target.Absent){$interrupted.Add("Not running in $($target.Absent) sample(s)")}
    elseif($ended){$interrupted.Add("$($longest.Label) ended before the recording did")}
    $missing=New-Object Collections.Generic.List[string]
    if($longest.Hours -lt $MinimumHours){$missing.Add("$($longest.Label) covers $([math]::Round($longest.Hours,2)) of $MinimumHours hours")}
    if(!$longest.ReachesEnd){$missing.Add("$($longest.Label) has no sample in the last $([math]::Round($longest.Tail,1)) minutes of the recording")}
    # Every session counts. A leak in the data that is missing from a second session would stay hidden.
    foreach($item in $checked){foreach($problem in $item.Problems){$missing.Add($problem)}}
    if(!$missing.Count -and (!$longest.Enough -or $null -eq $longest.Coverage)){$missing.Add("$($longest.Label) has too few valid values")}
    $result=if($growing){'Growing'}
        elseif($interrupted.Count){'Interrupted'}
        elseif($missing.Count){'Incomplete'}
        else{'Stable'}
    $reasons=@($checked | ForEach-Object {$_.Growth})+@($interrupted)+@($missing)
    if($reasons.Count -gt $maximumReasons){$reasons=@($reasons | Select-Object -First $maximumReasons)+"$($reasons.Count-$maximumReasons) more"}
    $cpuMinutes=if($null -ne $longest.Instance.CpuFirst){($longest.Instance.CpuLastAt-$longest.Instance.CpuFirstAt).TotalMinutes}else{0}
    [pscustomobject][ordered]@{
        Role=$role;Result=$result;Instances=$instances.Count;Restarts=$restarts;AbsentSamples=$target.Absent
        LongestHours=[math]::Round($longest.Hours,2)
        CoveragePercent=$(if($null -ne $longest.Coverage){[math]::Round($longest.Coverage,1)})
        LongestGapMinutes=$(if($null -ne $longest.Gap){[math]::Round($longest.Gap,1)})
        EndGapMinutes=[math]::Round($longest.Tail,1)
        # Only the time between the first and last CPU reading counts. Missing readings must not lower the rate.
        CpuMsPerMinute=$(if($cpuMinutes -gt 0){[math]::Round(($longest.Instance.CpuLast-$longest.Instance.CpuFirst)/$cpuMinutes,1)})
        Growing=$growing;Unmeasured=$unmeasured;Reasons=$reasons;Metrics=$longest.Metrics
    }
})
if($Json){ConvertTo-Json -InputObject $report -Depth 4 | Set-Content -LiteralPath $Json -Encoding UTF8}
$report
