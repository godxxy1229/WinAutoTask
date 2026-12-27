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

Result describes only the trend, the restarts and the completeness of the recording. It compares the first and last
quarter, so a rise in the last hours or a high but even CPU load can still be Stable. Separate checks cover those.

RecentMemory compares the median private memory of the last hour with the lower of two earlier medians, the 24 hours
before it and everything before it. Steady is within MaxPrivateGrowthMiB. Step is above it, so observe it again.
Rising is above it and still climbed in each of the last three hours.
For a recorded schedule, SampleCoverage checks unique time slots. RecentGrowth compares the final six hourly
medians of handles and tray GDI and USER objects. A single jump is not sustained growth.
CpuBudget is Within or Over MaxCpuMsPerMinute, for the whole instance and for the last hour.
ServiceState is Running or NotRunning as Windows reported it. The CSV does not record whether the service answered.
A check without enough data is NotAssessed, never a pass. Notices explains every check that needs a look.

Assessment combines them. Pass needs Stable and every check. Attention means that something was found. Incomplete means
that nothing was found but something could not be assessed.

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
    # CPU time per process. 480 is 0.2% of a PC with four logical processors. Use 120 for each logical processor.
    [ValidateRange(0,10000000)][double]$MaxCpuMsPerMinute=480,
    [string]$Json,
    # Soak checkpoints exclude startup CPU. Standalone reports retain the whole-instance average.
    [switch]$ExcludeWarmupCpu,
    # Test-Soak supplies complete service and agent pairs from Measure-Budget.
    [Collections.Generic.HashSet[long]]$PairedUtcTicks
)
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
. "$PSScriptRoot/Measure-Coverage.ps1"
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
# The last hour and the six hours before it must be measured. Three values are the fewest that keep one peak out of an hourly median.
$recentHours=7
$minimumHourValues=3
if($Json -and (Test-Path -LiteralPath $Json)){throw 'Choose a new JSON file.'}

function Get-WatMedian([Collections.Generic.List[double]]$values){
    if(!$values.Count){return $null}
    $sorted=$values.ToArray()
    [Array]::Sort($sorted)
    $middle=[int][math]::Floor($sorted.Count/2)
    if($sorted.Count % 2){return [double]$sorted[$middle]}
    return ($sorted[$middle-1]+$sorted[$middle])/2
}
# Six complete hours distinguish a sustained rise from a single step or spike.
function Get-WatRecentGrowth($instance,$coverage,[string]$role){
    $check=[pscustomobject]@{Result='NotAssessed';Growing=@();HourlyMedians=[ordered]@{};Notice=''}
    if($coverage.Result -ne 'Pass' -or $coverage.TailHourPercent.Count -ne 6){return $check}
    $names=@('Handles')
    if($role -eq 'Agent'){$names+=$guiMetrics}
    foreach($name in $names){
        $hours=@(foreach($i in 1..6){,[Collections.Generic.List[double]]::new()})
        foreach($sample in $instance.Tail){
            $age=($coverage.EndSlot-$sample.Slot)*$coverage.IntervalSeconds
            if($age -ge 0 -and $age -lt 21600){$hours[5-[int][math]::Floor($age/3600)].Add([double]$sample.Row.$name)}
        }
        $medians=@(foreach($hour in $hours){if($hour.Count -ge $minimumHourValues){Get-WatMedian $hour}})
        if($medians.Count -ne 6){
            $check.Notice="PID $($instance.ProcessId) has too few valid $name readings in the last six hours"
            return $check
        }
        $check.HourlyMedians[$name]=$medians
        $net=$medians[5]-$medians[0]
        $ups=0;$largest=0.0
        for($i=1;$i -le 5;$i++){
            $delta=$medians[$i]-$medians[$i-1]
            if($delta -ge $limits[$name]/10){$ups++}
            $largest=[math]::Max($largest,$delta)
        }
        if($net -gt $limits[$name] -and $ups -ge 4 -and $largest -le 0.60*$net){$check.Growing+=$name}
    }
    if($check.Growing.Count){
        $check.Result='Growing'
        $check.Notice="PID $($instance.ProcessId) showed sustained growth over the last six hours in $($check.Growing -join ', ')"
    }else{$check.Result='Steady'}
    return $check
}
# Median of the first and last quarter. Single peaks and garbage collections barely move it.
function Get-WatGrowth($values,[double]$hours){
    if($values.Count -lt $minimumValues){return $null}
    $quarter=[int][math]::Floor($values.Count/4)
    $first=Get-WatMedian $values.GetRange(0,$quarter)
    $last=Get-WatMedian $values.GetRange($values.Count-$quarter,$quarter)
    return [pscustomobject]@{First=[math]::Round($first,2);Last=[math]::Round($last,2);Growth=$last-$first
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
# Compares the last hour with earlier levels. A baseline of only a few hours would already contain a step that is a few hours old.
# The day before it also finds a rise after an early high level that dominates the whole run.
function Get-WatRecentMemory($instance){
    $label="PID $($instance.ProcessId)"
    $check=[pscustomobject]@{Result='NotAssessed';Short=$false;Recent=$null;Baseline=$null;Notice=''}
    if(($instance.Last-$instance.First).TotalMinutes-$WarmupMinutes -lt 60*$recentHours){
        $check.Short=$true
        $check.Notice="$label recent memory was not assessed. It needs $recentHours hours after the warm-up"
        return $check
    }
    $hours=@(foreach($hour in 1..$recentHours){,(New-Object Collections.Generic.List[double])})
    $values=New-Object Collections.Generic.List[double]
    if($instance.Series.ContainsKey('PrivateMiB')){$values=$instance.Series['PrivateMiB'].Values}
    $before=$values.Count
    $previous=New-Object Collections.Generic.List[double]
    for($i=$values.Count-1;$i -ge 0;$i--){
        $age=[int][math]::Floor(($instance.Last-$instance.MemoryAt[$i]).TotalHours)
        if($age -gt 24){break}
        if($age -lt 0){continue}
        if($age -lt $recentHours){$hours[$age].Add($values[$i])}
        if($age -eq 0){$before=$i}else{$previous.Add($values[$i])}
    }
    # Newest first. One of the earlier hours may be missing, the last hour may not.
    $medians=@(foreach($hour in $hours){if($hour.Count -ge $minimumHourValues){Get-WatMedian $hour}})
    if($hours[0].Count -lt $minimumHourValues -or $medians.Count -lt $recentHours-1){
        $check.Notice="$label recent memory was not assessed. The last $recentHours hours have too few valid PrivateMiB values"
        return $check
    }
    $baseline=[math]::Min((Get-WatMedian $previous),(Get-WatMedian $values.GetRange(0,$before)))
    $rise=$medians[0]-$baseline
    $check.Recent=[math]::Round($medians[0],2)
    $check.Baseline=[math]::Round($baseline,2)
    if($rise -le $MaxPrivateGrowthMiB){$check.Result='Steady';return $check}
    # A single step can cross one hour and so raise two hourly medians. Three in a row are a continuing rise.
    $margin=$MaxPrivateGrowthMiB/20
    $climbs=$true
    foreach($i in 0..2){if($medians[$i]-$medians[$i+1] -le $margin){$climbs=$false}}
    $check.Result=if($climbs){'Rising'}else{'Step'}
    $check.Notice="$label PrivateMiB is $([math]::Round($rise,2)) above its earlier level of $($check.Baseline)" + $(
        if($climbs){' and rose in each of the last three hours'}else{'. It is not rising steadily. Observe it again before calling it a leak'})
    return $check
}
# Checks the average and the last hour. A load that began recently barely moves the average of a long run.
function Get-WatCpuCheck($instance,[double]$limit){
    $label="PID $($instance.ProcessId)"
    $check=[pscustomobject]@{Result='NotAssessed';Short=$false;Average=$null;Recent=$null;Notice=''}
    $average=$recent=$null
    $count=$instance.CpuValues.Count
    if($count){
        $lastAt=$instance.CpuAt[$count-1]
        # Only the time between the first and last CPU reading counts. Missing readings must not lower the rate.
        $minutes=($lastAt-$instance.CpuAt[0]).TotalMinutes
        if($minutes -gt 0){
            $average=($instance.CpuValues[$count-1]-$instance.CpuValues[0])/$minutes
            $check.Average=[math]::Round($average,1)
        }
        if(($instance.Last-$lastAt).TotalMinutes -le $limit){
            for($i=$count-2;$i -ge 0;$i--){
                $minutes=($lastAt-$instance.CpuAt[$i]).TotalMinutes
                if($minutes -lt 60){continue}
                # After a long gap this would be the average of many hours.
                if($minutes -le 60+$limit){
                    $recent=($instance.CpuValues[$count-1]-$instance.CpuValues[$i])/$minutes
                    $check.Recent=[math]::Round($recent,1)
                }
                break
            }
        }
    }
    # Startup work would dominate the average of a short run.
    if(($instance.Last-$instance.First).TotalMinutes -lt $WarmupMinutes+60){
        $check.Short=$true
        $check.Notice="$label CPU was not assessed. It needs one hour after the warm-up"
        return $check
    }
    $over=@(
        if($null -ne $average -and $average -gt $MaxCpuMsPerMinute){"$($check.Average) ms per minute on average"}
        if($null -ne $recent -and $recent -gt $MaxCpuMsPerMinute){"$($check.Recent) ms per minute in the last hour"}
    )
    if($over.Count){
        $check.Result='Over'
        $check.Notice="$label CPU time was $($over -join ' and '). The budget is $MaxCpuMsPerMinute"
    }elseif($null -eq $check.Average){$check.Notice="$label CPU was not assessed. It has no usable CpuMs"}
    elseif($null -eq $check.Recent){$check.Notice="$label CPU was not assessed. The last hour has no usable CpuMs"}
    else{$check.Result='Within'}
    return $check
}
# Every session counts, except those too short to judge while another one can be judged.
function Get-WatJudged($checks){
    $judged=@($checks | Where-Object {!$_.Short})
    if($judged.Count){return $judged}
    return $checks
}
function Get-WatWorst($checks,[string[]]$order){
    foreach($result in $order){foreach($check in $checks){if($check.Result -eq $result){return $check}}}
}
# Windows only knows whether the process runs. A service that hangs is still Running here.
function Get-WatServiceState($target){
    $other=@($target.States.Keys | Where-Object {$_ -and $_ -ne 'Running'})
    if($other.Count){
        $seen=@($other | ForEach-Object {"$_ in $($target.States[$_]) sample(s)"}) -join ', '
        return [pscustomobject]@{Result='NotRunning';Notice="Windows reported the service as $seen. Last at $($target.LastNotRunning.ToString('O'))"}
    }
    if(!$target.States.Count -or $target.States.Contains('')){
        return [pscustomobject]@{Result='NotAssessed';Notice='The service state was not recorded in every sample'}
    }
    return [pscustomobject]@{Result='Running';Notice=''}
}
# Checks one process instance. Problems describe missing data. Its length is judged separately.
function Get-WatInstanceReport($instance,[string[]]$needed,[datetime]$end,[string]$role){
    $minutes=($instance.Last-$instance.First).TotalMinutes
    $window=$minutes-$WarmupMinutes
    $interval=0;$gap=$null;$coverage=$null
    if($instance.Gaps.Count){
        $interval=Get-WatMedian $instance.Gaps
        $gap=($instance.Gaps | Measure-Object -Maximum).Maximum
        # Estimate missing timestamps separately from the share of valid readings at those timestamps.
        if($minutes -gt 0){$coverage=[math]::Min(100.0,100.0*$instance.Gaps.Count*$interval/$minutes)}
    }
    $limit=$MaxGapMinutes
    if($interval -gt 40){$limit=[math]::Max($limit,[math]::Min(90.0,1.5*$interval))}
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
        $hole=[math]::Max(0.0,$window)
        if($instance.Series.ContainsKey($name)){
            $series=$instance.Series[$name]
            $count=$series.Values.Count
            $hole=[math]::Max(0.0,[math]::Max($series.Gap,($instance.Last-$series.LastAt).TotalMinutes))
            if($count){$lastValid=$series.LastAt.ToString('O')}
            $change=Get-WatGrowth $series.Values ($minutes/60)
        }
        if($instance.WarmSamples){$share=100.0*$count/$instance.WarmSamples}
        if($change -and $limits.ContainsKey($name) -and $change.Growth -gt $limits[$name]){
            $growing.Add($name)
            $growth.Add("$label $name grew by $([math]::Round($change.Growth,2)). The limit is $($limits[$name])")
        }
        if($isNeeded){
            if($count -lt $minimumValues){$enough=$false}
            if($countable -and !$count){
                $unmeasured.Add($name)
                $problems.Add("$label has no valid $name")
            }elseif($hole -gt $limit -and $hole -gt $gap){
                $problems.Add("$label has no valid $name for $([math]::Round($hole,1)) minutes" + $(if($lastValid){". Last valid at $lastValid"}))
            }elseif($countable -and $share -lt $minimumCoverage){
                $problems.Add("$label has a valid $name in only $([math]::Round($share,1))% of the samples")
            }
        }
        if($change -or $isNeeded){
            [pscustomobject][ordered]@{Name=$name
                First=$(if($change){$change.First});Last=$(if($change){$change.Last});Growth=$(if($change){[math]::Round($change.Growth,2)});PerDay=$(if($change){$change.PerDay})
                ValidSamples=$count
                CoveragePercent=$(if($null -ne $share){[math]::Round($share,1)})
                LongestGapMinutes=[math]::Round($hole,1)
                LastValidUtc=$lastValid}
        }
    })
    $tail=($end-$instance.Last).TotalMinutes
    $scheduled=Get-WatSampleCoverage $(if($role -ne 'Desktop'){$plan}) $instance.Slots $end $MinimumHours $WarmupMinutes
    return [pscustomobject]@{Instance=$instance;Label=$label;Hours=$minutes/60;Gap=$gap;Coverage=$coverage;Tail=$tail
        ReachesEnd=($tail -le $limit);Enough=$enough;Problems=$problems;Unmeasured=$unmeasured;Growing=$growing;Growth=$growth;Metrics=$details
        Scheduled=$scheduled;Recent=(Get-WatRecentGrowth $instance $scheduled $role)
        Memory=(Get-WatRecentMemory $instance);Cpu=(Get-WatCpuCheck $instance $limit)}
}

$state=[ordered]@{}
foreach($role in 'Service','Agent','Desktop'){$state[$role]=[pscustomobject]@{Instances=[ordered]@{};Absent=0;LastAbsent=$null;States=[ordered]@{};LastNotRunning=$null}}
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
        $hasState=$columns -contains 'ServiceState'
        $plan=New-WatSamplePlan $row $columns
        $hasCounters=$hasStart -and $hasCpu -and $hasState -and $columns -contains 'PrivateMiB' -and
            $columns -contains 'PrivateWorkingSetMiB' -and $columns -contains 'Handles'
    }
    if($plan){Confirm-WatSamplePlan $plan $row}
    $rows++
    # A power loss can cut off the last row. It says nothing about the process.
    if(!$row.Role -or !$row.ProcessId -or -not $state.Contains($row.Role)){return}
    $target=$state[$row.Role]
    $at=[datetime]::Parse($row.Utc,$invariant,[Globalization.DateTimeStyles]::RoundtripKind)
    if($null -eq $fileEnd -or $at -gt $fileEnd){$fileEnd=$at}
    if($hasState -and $row.Role -eq 'Service'){
        $reported=[string]$row.ServiceState
        $target.States[$reported]=1+$(if($target.States.Contains($reported)){$target.States[$reported]}else{0})
        if($reported -and $reported -ne 'Running'){$target.LastNotRunning=$at}
    }
    $processId=0
    if(![int]::TryParse($row.ProcessId,[ref]$processId) -or $processId -le 0){$target.Absent++;$target.LastAbsent=$at;return}
    $key=$row.ProcessId + '|' + $(if($hasStart){$row.StartedUtc})
    if(-not $target.Instances.Contains($key)){
        # LastAt starts at the end of the warm-up, so values that begin late leave a gap as well.
        $series=@{}
        foreach($name in $present){$series[$name]=[pscustomobject]@{Values=(New-Object Collections.Generic.List[double]);LastAt=$at.AddMinutes($WarmupMinutes);Gap=0.0}}
        $target.Instances.Add($key,[pscustomobject]@{ProcessId=$row.ProcessId;First=$at;Last=$at;Samples=0;WarmSamples=0;Gaps=(New-Object Collections.Generic.List[double])
            Slots=[Collections.Generic.HashSet[long]]::new();Tail=[Collections.Generic.Queue[object]]::new()
            CpuValues=(New-Object Collections.Generic.List[double]);CpuAt=(New-Object Collections.Generic.List[datetime])
            MemoryAt=(New-Object Collections.Generic.List[datetime]);Series=$series})
    }
    $instance=$target.Instances[$key]
    # A clock set back also leaves an unknown period.
    if($instance.Samples){$instance.Gaps.Add([math]::Abs(($at-$instance.Last).TotalMinutes))}
    if($plan -and !$plan.Issue -and $row.Role -ne 'Desktop'){
        $slot=Get-WatSampleSlot $plan $at
        if($at -lt $instance.Last){$plan.Issue='The sample clock went backwards'}
        if($slot -ge 0 -and $hasCounters -and ($row.Role -eq 'Service' -or $presentGui.Count -eq 2) -and
            ($null -eq $PairedUtcTicks -or $PairedUtcTicks.Contains($at.Ticks)) -and
            (Test-WatSampleValues $row $at) -and $instance.Slots.Add($slot)){
            $tail=$instance.Tail
            while($tail.Count -and ($slot-$tail.Peek().Slot)*$plan.Seconds -ge 21600){[void]$tail.Dequeue()}
            $tail.Enqueue([pscustomobject]@{Slot=$slot;Row=$row})
        }
    }
    $instance.Samples++
    $instance.Last=$at
    $warm=($at-$instance.First).TotalMinutes -ge $WarmupMinutes
    if(($warm -or !$ExcludeWarmupCpu) -and $hasCpu -and $row.CpuMs -and
        [double]::TryParse($row.CpuMs.Replace(',','.'),[Globalization.NumberStyles]::Float,$invariant,[ref]$number) -and
        $number -ge 0 -and ![double]::IsInfinity($number)){
        $instance.CpuValues.Add($number)
        $instance.CpuAt.Add($at)
    }
    if(!$warm){return}
    $instance.WarmSamples++
    # GetGuiResources returns 0 when it fails. One zero is real only if the other count was read.
    $guiRead=$false
    foreach($name in $presentGui){if($row.$name -and $row.$name -ne '0'){$guiRead=$true}}
    foreach($name in $present){
        # Export-Csv may use a decimal comma. Blank means the value could not be read. A running process never has 0 bytes, handles or threads.
        if(!$row.$name -or -not [double]::TryParse($row.$name.Replace(',','.'),[Globalization.NumberStyles]::Float,$invariant,[ref]$number)){continue}
        if([double]::IsInfinity($number) -or -not ($number -gt 0 -or ($number -eq 0 -and $guiRead -and $guiMetrics -contains $name))){continue}
        $series=$instance.Series[$name]
        $series.Values.Add($number)
        if($name -eq 'PrivateMiB'){$instance.MemoryAt.Add($at)}
        $gap=($at-$series.LastAt).TotalMinutes
        if($gap -gt $series.Gap){$series.Gap=$gap}
        $series.LastAt=$at
    }
}
if(!$rows){throw 'The CSV has no rows.'}

$report=@(foreach($role in $state.Keys){
    $target=$state[$role]
    $instances=@($target.Instances.Values)
    $service=if($role -eq 'Service'){Get-WatServiceState $target}
    if(!$instances.Count){
        $stopped=$service -and $service.Result -eq 'NotRunning'
        [pscustomobject][ordered]@{Role=$role;Result='NoData';Assessment=$(if($stopped){'Attention'}else{'NoData'});Instances=0;Restarts=0;LastRestartUtc=$null;AbsentSamples=$target.Absent
            ServiceState=$(if($service){$service.Result});LongestHours=0;CoveragePercent=$null;LongestGapMinutes=$null;EndGapMinutes=$null
            SampleCoverage=$null;RecentGrowth='NotAssessed';RecentGrowing=@();HourlyMedians=$null
            RecentMemory='NotAssessed';RecentPrivateMiB=$null;BaselinePrivateMiB=$null;CpuBudget='NotAssessed';CpuMsPerMinute=$null;CpuMsPerMinuteLastHour=$null
            Growing=@();Unmeasured=@();Reasons=@();Notices=@(if($stopped){$service.Notice});Metrics=@()}
        continue
    }
    $restarts=$instances.Count-(Get-WatPeakOverlap $instances)
    $checked=@($instances | ForEach-Object {Get-WatInstanceReport $_ $required[$role] $fileEnd $role} | Sort-Object Hours -Descending)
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
    if($longest.Scheduled.Result -eq 'Incomplete'){
        foreach($reason in $longest.Scheduled.Reasons){$missing.Add("$($longest.Label) $reason")}
    }
    # Every session counts. A leak in the data that is missing from a second session would stay hidden.
    foreach($item in $checked){foreach($problem in $item.Problems){$missing.Add($problem)}}
    if(!$missing.Count -and (!$longest.Enough -or $null -eq $longest.Coverage)){$missing.Add("$($longest.Label) has too few valid values")}
    $result=if($growing){'Growing'}
        elseif($interrupted.Count){'Interrupted'}
        elseif($missing.Count){'Incomplete'}
        else{'Stable'}
    $reasons=@($checked | ForEach-Object {$_.Growth})+@($interrupted)+@($missing)
    if($reasons.Count -gt $maximumReasons){$reasons=@($reasons | Select-Object -First $maximumReasons)+"$($reasons.Count-$maximumReasons) more"}
    # Recent means the end of the recording, so an instance that ended earlier has no recent memory.
    $current=@($checked | Where-Object {$_.ReachesEnd} | ForEach-Object {$_.Memory})
    if(!$current.Count){$current=@([pscustomobject]@{Result='NotAssessed';Short=$false;Recent=$null;Baseline=$null;Notice='Recent memory was not assessed. No process was sampled until the end of the recording'})}
    $memoryChecks=@(Get-WatJudged $current)
    $memory=Get-WatWorst $memoryChecks 'Rising','Step','NotAssessed','Steady'
    $cpuChecks=@(Get-WatJudged @($checked | ForEach-Object {$_.Cpu}))
    $cpu=Get-WatWorst $cpuChecks 'Over','NotAssessed','Within'
    $recentChecks=@($checked | Where-Object {$_.ReachesEnd -and $_.Hours -ge $MinimumHours} | ForEach-Object {$_.Recent})
    if(!$recentChecks.Count){$recentChecks=@($longest.Recent)}
    $recent=Get-WatWorst $recentChecks 'Growing','NotAssessed','Steady'
    $notices=@(@($service)+$memoryChecks+$cpuChecks+$recentChecks | Where-Object {$_ -and $_.Notice} | ForEach-Object {$_.Notice})
    if($notices.Count -gt $maximumReasons){$notices=@($notices | Select-Object -First $maximumReasons)+"$($notices.Count-$maximumReasons) more"}
    $outcomes=@($result,$memory.Result,$cpu.Result)+@(if($service){$service.Result})
    if($plan -and $role -ne 'Desktop'){$outcomes+=$recent.Result}
    $assessment=if(@($outcomes | Where-Object {'Growing','Interrupted','Rising','Step','Over','NotRunning' -contains $_}).Count){'Attention'}
        elseif(@($outcomes | Where-Object {'Incomplete','NotAssessed' -contains $_}).Count){'Incomplete'}
        else{'Pass'}
    [pscustomobject][ordered]@{
        Role=$role;Result=$result;Assessment=$assessment;Instances=$instances.Count;Restarts=$restarts
        # Sessions of several users overlap, so only the service has one clear last restart.
        LastRestartUtc=$(if($service -and $restarts -gt 0){$instances[-1].First.ToString('O')})
        AbsentSamples=$target.Absent;ServiceState=$(if($service){$service.Result})
        LongestHours=[math]::Round($longest.Hours,2)
        CoveragePercent=$(if($null -ne $longest.Coverage){[math]::Round($longest.Coverage,1)})
        LongestGapMinutes=$(if($null -ne $longest.Gap){[math]::Round($longest.Gap,1)})
        EndGapMinutes=[math]::Round($longest.Tail,1)
        SampleCoverage=$(if($role -ne 'Desktop'){$longest.Scheduled})
        RecentGrowth=$recent.Result;RecentGrowing=@($recentChecks | ForEach-Object {$_.Growing} | Sort-Object -Unique)
        HourlyMedians=$recent.HourlyMedians
        RecentMemory=$memory.Result;RecentPrivateMiB=$memory.Recent;BaselinePrivateMiB=$memory.Baseline
        CpuBudget=$cpu.Result;CpuMsPerMinute=$longest.Cpu.Average;CpuMsPerMinuteLastHour=$longest.Cpu.Recent
        Growing=$growing;Unmeasured=$unmeasured;Reasons=$reasons;Notices=$notices;Metrics=$longest.Metrics
    }
})
if($Json){ConvertTo-Json -InputObject $report -Depth 6 | Set-Content -LiteralPath $Json -Encoding UTF8}
$report
