# Shared by the CSV readers. An observed gap cannot tell us the planned interval.
function New-WatSamplePlan($row,[string[]]$columns){
    $hasStart=$columns -contains 'CaptureStartUtc'
    $hasInterval=$columns -contains 'IntervalSeconds'
    if(!$hasStart -and !$hasInterval){return $null}
    $plan=[pscustomobject]@{Start=$null;Seconds=0;Text='';Issue='Invalid CaptureStartUtc or IntervalSeconds'}
    $start=[datetime]::MinValue
    if($hasStart -and $hasInterval -and $row.IntervalSeconds -cmatch '^[1-9][0-9]{0,3}$' -and
        [int]$row.IntervalSeconds -le 3600 -and
        [datetime]::TryParseExact($row.CaptureStartUtc,"yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'",
            [cultureinfo]::InvariantCulture,'AssumeUniversal,AdjustToUniversal',[ref]$start)){
        $plan.Start=$start
        $plan.Text=$row.CaptureStartUtc
        $plan.Seconds=[int]$row.IntervalSeconds
        $plan.Issue=''
    }
    return $plan
}

function Confirm-WatSamplePlan($plan,$row){
    if($plan.Issue){return}
    if($row.CaptureStartUtc -cne $plan.Text -or $row.IntervalSeconds -cne [string]$plan.Seconds){
        $plan.Issue='CaptureStartUtc or IntervalSeconds changed during the recording'
    }elseif($row.Utc -cnotlike '*Z'){
        $plan.Issue='A sample has no UTC timestamp'
    }
}

function Get-WatSampleSlot($plan,[datetime]$at){
    if($at -lt $plan.Start){$plan.Issue='A sample precedes CaptureStartUtc';return -1L}
    return [long][math]::Floor(($at-$plan.Start).TotalSeconds/$plan.Seconds+0.5)
}

# Require one usable set of counters at the same instant. The service has no GUI.
function Test-WatSampleValues($row,[datetime]$at){
    $started=[datetime]::MinValue
    $number=0.0
    $id=$handles=$gdi=$user=0
    $ms=0L
    if(![int]::TryParse($row.ProcessId,[ref]$id) -or $id -le 0 -or
        ![datetime]::TryParseExact($row.StartedUtc,"yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'",
            [cultureinfo]::InvariantCulture,'AssumeUniversal,AdjustToUniversal',[ref]$started) -or $started -gt $at -or
        ![int]::TryParse($row.Handles,[ref]$handles) -or $handles -le 0 -or
        ![long]::TryParse($row.CpuMs,[ref]$ms) -or $ms -lt 0){return $false}
    foreach($name in 'PrivateMiB','PrivateWorkingSetMiB'){
        if(!$row.$name -or ![double]::TryParse($row.$name.Replace(',','.'),[Globalization.NumberStyles]::Float,
            [cultureinfo]::InvariantCulture,[ref]$number) -or !($number -gt 0) -or [double]::IsInfinity($number)){return $false}
    }
    if($row.Role -eq 'Service'){return $row.ServiceState -eq 'Running'}
    return [int]::TryParse($row.GDIObjects,[ref]$gdi) -and $gdi -ge 0 -and
        [int]::TryParse($row.UserObjects,[ref]$user) -and $user -ge 0 -and ($gdi -gt 0 -or $user -gt 0)
}

function Get-WatSampleCoverage($plan,$slots,$last,[double]$minimumHours,[int]$warmupMinutes){
    $result=[pscustomobject][ordered]@{
        Result='NotAssessed';CaptureStartUtc=$null;IntervalSeconds=$null;EndSlot=$null
        Present=$null;Expected=$null;Percent=$null;PostWarmupPresent=$null;PostWarmupExpected=$null
        PostWarmupPercent=$null;TailHourPercent=@();WorstTailHourPercent=$null;Reasons=@()
    }
    if(!$plan){
        $result.Reasons=@('The CSV has no CaptureStartUtc or IntervalSeconds')
        return $result
    }
    $result.Result='Incomplete'
    if($plan.Issue){$result.Reasons=@($plan.Issue);return $result}
    $result.CaptureStartUtc=$plan.Text
    $result.IntervalSeconds=$step=$plan.Seconds
    if(!$last -or $last -lt $plan.Start){$result.Reasons=@('No samples in the scheduled period');return $result}

    # Include both endpoints. A short file must not reduce the expected count.
    $end=[long][math]::Max([math]::Floor($minimumHours*3600/$step),[double](Get-WatSampleSlot $plan $last))
    $result.EndSlot=$end
    $warm=[long][math]::Ceiling($warmupMinutes*60/$step)
    $tail=[int[]]::new(6)
    $after=0
    foreach($slot in $slots){
        if($slot -ge $warm){$after++}
        $age=($end-$slot)*$step
        if($age -ge 0 -and $age -lt 21600){$tail[5-[int][math]::Floor($age/3600)]++}
    }
    $result.Present=$slots.Count
    $result.Expected=$end+1
    $result.Percent=[math]::Round(100.0*$slots.Count/$result.Expected,2)
    $result.PostWarmupPresent=$after
    $result.PostWarmupExpected=[math]::Max(0L,$end-$warm+1)
    if($result.PostWarmupExpected){$result.PostWarmupPercent=[math]::Round(100.0*$after/$result.PostWarmupExpected,2)}
    if(100L*$slots.Count -lt 95L*$result.Expected){$result.Reasons+='Less than 95% of scheduled samples are complete'}
    if(!$result.PostWarmupExpected -or 100L*$after -lt 95L*$result.PostWarmupExpected){
        $result.Reasons+='Less than 95% of scheduled post-warm-up samples are complete'
    }
    # Oldest first. Each hour is open on the left and closed on the right.
    if($end*$step -ge 21600+$warmupMinutes*60){
        $worst=100.0
        for($i=0;$i -lt 6;$i++){
            $expected=[math]::Ceiling((6-$i)*3600/$step)-[math]::Ceiling((5-$i)*3600/$step)
            $percent=100.0*$tail[$i]/$expected
            $result.TailHourPercent+=[math]::Round($percent,2)
            $worst=[math]::Min($worst,$percent)
        }
        $result.WorstTailHourPercent=[math]::Round($worst,2)
        if($worst -lt 90){$result.Reasons+='Less than 90% of scheduled samples are complete in at least one of the last six hours'}
    }
    if(!$result.Reasons.Count){$result.Result='Pass'}
    return $result
}
