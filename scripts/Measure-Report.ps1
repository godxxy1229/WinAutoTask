<#
.SYNOPSIS
Summarizes one long WinAutoTask resource CSV. Reads the file and changes nothing else.

.DESCRIPTION
Accepts the CSV from Measure.ps1 or samples.csv from Measure-Idle.ps1. Needs no elevation and no installed WinAutoTask.
Memory and handles are compared only within one process instance, identified by PID and start time. A restart
returns memory to its starting level, so a flat line across several PIDs does not show that there is no leak.

Result is one of
  Growing      A process instance grew past a limit.
  Interrupted  The process restarted, or the service was missing from a sample. Not a leak pass.
  Incomplete   No instance was sampled long enough, or too many samples are missing.
  Stable       One uninterrupted instance covers MinimumHours without growing past a limit.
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
    [string]$Json
)
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
$invariant=[Globalization.CultureInfo]::InvariantCulture
$metrics='PrivateMiB','PrivateWorkingSetMiB','WorkingSetMiB','Handles','Threads','GDIObjects','UserObjects'
$limits=@{PrivateMiB=$MaxPrivateGrowthMiB;Handles=$MaxHandleGrowth;GDIObjects=$MaxGuiObjectGrowth;UserObjects=$MaxGuiObjectGrowth}
$minimumValues=12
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

$state=[ordered]@{}
foreach($role in 'Service','Agent','Desktop'){$state[$role]=[pscustomobject]@{Instances=[ordered]@{};Absent=0}}
$columns=$null
$rows=0
Import-Csv -LiteralPath $Path | ForEach-Object {
    $row=$_
    if($null -eq $columns){
        $columns=@($row.PSObject.Properties | ForEach-Object {$_.Name})
        foreach($name in 'Utc','Role','ProcessId'){if($columns -notcontains $name){throw "Not a WinAutoTask resource CSV. Missing column $name"}}
        $present=@($metrics | Where-Object {$columns -contains $_})
        $hasStart=$columns -contains 'StartedUtc'
        $hasCpu=$columns -contains 'CpuMs'
    }
    $rows++
    if(-not $state.Contains($row.Role)){return}
    $target=$state[$row.Role]
    if([int]$row.ProcessId -le 0){$target.Absent++;return}
    $at=[datetime]::Parse($row.Utc,$invariant,[Globalization.DateTimeStyles]::RoundtripKind)
    $key=$row.ProcessId + '|' + $(if($hasStart){$row.StartedUtc})
    if(-not $target.Instances.Contains($key)){
        $values=@{}
        foreach($name in $present){$values[$name]=New-Object Collections.Generic.List[double]}
        $target.Instances.Add($key,[pscustomobject]@{First=$at;Last=$at;Samples=0;Gaps=(New-Object Collections.Generic.List[double]);CpuFirst=$null;CpuLast=$null;Values=$values})
    }
    $instance=$target.Instances[$key]
    if($instance.Samples){$instance.Gaps.Add(($at-$instance.Last).TotalMinutes)}
    $instance.Samples++
    $instance.Last=$at
    if($hasCpu -and $row.CpuMs){
        $instance.CpuLast=[double]::Parse($row.CpuMs,$invariant)
        if($null -eq $instance.CpuFirst){$instance.CpuFirst=$instance.CpuLast}
    }
    if(($at-$instance.First).TotalMinutes -lt $WarmupMinutes){return}
    foreach($name in $present){
        # Export-Csv may use a decimal comma. Blank means the value could not be read.
        if($row.$name){$instance.Values[$name].Add([double]::Parse($row.$name.Replace(',','.'),$invariant))}
    }
}
if(!$rows){throw 'The CSV has no rows.'}

$report=@(foreach($role in $state.Keys){
    $target=$state[$role]
    $instances=@($target.Instances.Values)
    if(!$instances.Count){
        [pscustomobject][ordered]@{Role=$role;Result='NoData';Instances=0;Restarts=0;AbsentSamples=$target.Absent;LongestHours=0;CoveragePercent=$null
            LongestGapMinutes=$null;CpuMsPerMinute=$null;Growing=@();Metrics=@()}
        continue
    }
    $restarts=$instances.Count-(Get-WatPeakOverlap $instances)
    $longest=$instances | Sort-Object {($_.Last-$_.First).Ticks} -Descending | Select-Object -First 1
    $hours=($longest.Last-$longest.First).TotalHours
    $gap=$null;$coverage=$null
    if($longest.Gaps.Count){
        $gap=($longest.Gaps | Measure-Object -Maximum).Maximum
        if($hours -gt 0){$coverage=[math]::Min(100,100*$longest.Gaps.Count*(Get-WatMedian $longest.Gaps)/($hours*60))}
    }
    $growing=@(foreach($i in $instances){
        foreach($name in $limits.Keys){
            if(-not $i.Values.ContainsKey($name)){continue}
            $change=Get-WatGrowth $i.Values[$name] ($i.Last-$i.First).TotalHours
            if($change -and $change.Growth -gt $limits[$name]){$name}
        }
    }) | Sort-Object -Unique
    $details=@(foreach($name in $present){
        $change=Get-WatGrowth $longest.Values[$name] $hours
        if($change){[pscustomobject][ordered]@{Name=$name;First=$change.First;Last=$change.Last;Growth=$change.Growth;PerDay=$change.PerDay}}
    })
    $judged=@($details | Where-Object {$_.Name -in 'PrivateMiB','Handles'}).Count -eq 2
    $result=if($growing){'Growing'}
        elseif($restarts -gt 0 -or ($role -eq 'Service' -and $target.Absent)){'Interrupted'}
        elseif($hours -lt $MinimumHours -or $null -eq $coverage -or $coverage -lt 90 -or !$judged){'Incomplete'}
        else{'Stable'}
    [pscustomobject][ordered]@{
        Role=$role;Result=$result;Instances=$instances.Count;Restarts=$restarts;AbsentSamples=$target.Absent
        LongestHours=[math]::Round($hours,2)
        CoveragePercent=$(if($null -ne $coverage){[math]::Round($coverage,1)})
        LongestGapMinutes=$(if($null -ne $gap){[math]::Round($gap,1)})
        CpuMsPerMinute=$(if($null -ne $longest.CpuFirst -and $hours -gt 0){[math]::Round(($longest.CpuLast-$longest.CpuFirst)/($hours*60),1)})
        Growing=@($growing);Metrics=$details
    }
})
if($Json){ConvertTo-Json -InputObject $report -Depth 4 | Set-Content -LiteralPath $Json -Encoding UTF8}
$report
