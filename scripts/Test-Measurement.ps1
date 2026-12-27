# Checks the measurement scripts with synthetic data in a temporary folder.
# Never queries or changes an installed WinAutoTask, so it is safe on any PC. Works in Windows PowerShell 5.1 and PowerShell 7.
[CmdletBinding()]
param(
    # Also avoid the local test process's real GUI handles.
    [switch]$SyntheticOnly
)
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
$invariant=[Globalization.CultureInfo]::InvariantCulture
function Assert-WatEqual($expected,$actual,[string]$what){
    if([string]$expected -cne [string]$actual){throw "FAIL $what. Expected '$expected', got '$actual'"}
}
foreach($name in 'Measure.ps1','Measure-Idle.ps1','Measure-Report.ps1','Measure-Budget.ps1','Measure-Coverage.ps1'){
    $tokens=$null;$errors=$null
    $tree=[Management.Automation.Language.Parser]::ParseFile((Join-Path $PSScriptRoot $name),[ref]$tokens,[ref]$errors)
    if($errors){throw "FAIL $name does not parse. $($errors[0])"}
    if($name -eq 'Measure-Idle.ps1'){$idle=$tree}
}

# Measure-Idle.ps1 needs elevation and an installed service. Load only its pure functions.
$wanted='Get-WatObservedCpu','Get-WatPercentile','ConvertTo-WatUtc','Join-WatRuns','Get-WatMatchedStarts','Get-WatRunSummary','Get-WatResidentSummary','Get-WatHealthCheck'
$found=@($idle.FindAll({param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $wanted -contains $node.Name},$true))
Assert-WatEqual $wanted.Count $found.Count 'functions in Measure-Idle.ps1'
foreach($function in $found){. ([scriptblock]::Create($function.Extent.Text))}

$base=[datetime]::new(2026,12,21,0,0,0,[DateTimeKind]::Utc)
function New-WatReported([string]$role,[int]$id,[double]$startSecond,[int]$cpu,[int]$exit=0){
    [pscustomobject]@{Role=$role;Row=[pscustomobject]@{utc=$base.AddSeconds($startSecond).AddMilliseconds(300).ToString('O');pid="$id";exit="$exit";wall_ms='300';cpu_ms="$cpu";peak_ws_mib='41.39'}}
}
function New-WatObserved([string]$role,[int]$id,[double]$startSecond,[int]$cpu,[int]$exit=0){
    [pscustomobject]@{Utc=$base.AddSeconds($startSecond).ToString('O');Role=$role;Name='WinAutoTask.Service.exe';ProcessId=$id;ParentId=1;Exit=$exit;WallMs=310;CpuMs=$cpu;UserMs=1;PeakWorkingSetMiB=42}
}
$probeOnly=@((New-WatObserved 'Probe' 10 1 42), (New-WatObserved 'Service' 11 2 12))
Assert-WatEqual 0 (Get-WatObservedCpu @()) 'empty observation set'
Assert-WatEqual 0 (Get-WatObservedCpu $probeOnly) 'only excluded processes observed'
Assert-WatEqual 9 (Get-WatObservedCpu ($probeOnly + @((New-WatObserved 'Health' 12 3 9)))) 'observed worker CPU'
$reported=@(
    (New-WatReported 'Health' 100 0 200), (New-WatReported 'Health' 101 60 240), (New-WatReported 'Health' 100 120 260),
    (New-WatReported 'Reconcile' 200 5 400), (New-WatReported 'Display' 300 10 50 4)
)
$observed=@(
    (New-WatObserved 'Health' 100 0.01 210),            # Same run as the first self-report.
    (New-WatObserved 'ServiceChild' 200 5.01 410),      # Exited before its command line could be read.
    (New-WatObserved 'Reconcile' 201 70 900 -1),        # Killed, so it left no self-report.
    (New-WatObserved 'Health' 101 600 220),             # PID used again much later.
    (New-WatObserved 'Probe' 400 1 30)
)
$runs=@(Join-WatRuns $reported $observed)
Assert-WatEqual 2 (Get-WatMatchedStarts $reported $observed) 'independent start events match process ID and time'
Assert-WatEqual 0 (Get-WatMatchedStarts $reported @()) 'empty observer is not coverage'
Assert-WatEqual 0 (Get-WatMatchedStarts $reported @($observed[3])) 'recycled PID is not a match'
Assert-WatEqual 1 (Get-WatMatchedStarts $reported @($observed[0],$observed[0])) 'duplicate starts are counted once'
Assert-WatEqual 8 $runs.Count 'combined run count'
$health=Get-WatRunSummary $runs 'Health' 10
Assert-WatEqual '4/3/1/920/92/220' (@($health.Runs,$health.SelfReported,$health.ObservedOnly,$health.CpuMsTotal,$health.CpuMsPerMinute,$health.CpuMsP50) -join '/') 'health runs count once'
$reconcile=Get-WatRunSummary $runs 'Reconcile' 10
Assert-WatEqual '2/1/1/1300/1' (@($reconcile.Runs,$reconcile.SelfReported,$reconcile.ObservedOnly,$reconcile.CpuMsTotal,$reconcile.NonZeroExits) -join '/') 'killed reconcile stays visible'
$display=Get-WatRunSummary $runs 'Display' 10
Assert-WatEqual '1/1/0/50/1' (@($display.Runs,$display.SelfReported,$display.ObservedOnly,$display.CpuMsTotal,$display.NonZeroExits) -join '/') 'unobserved display run'
Assert-WatEqual 0 @($runs | Where-Object Role -eq 'ServiceChild').Count 'self-report labels an unlabeled child'
Assert-WatEqual 0 @(Join-WatRuns @() @()).Count 'no runs'
Assert-WatEqual '0/0/' (@((Get-WatRunSummary @() 'Display' 10).Runs,(Get-WatRunSummary @() 'Display' 10).CpuMsTotal,(Get-WatRunSummary @() 'Display' 10).CpuMsP50) -join '/') 'empty role'

# The third run may crash before writing its row. A matched start is counted only once.
$settled=$base.AddSeconds(5)
$logged=@((New-WatReported Health 301 25 100),(New-WatReported Health 302 85 100))
$watched=@((New-WatObserved Health 301 25 105),(New-WatObserved Health 302 85 105))
foreach($case in @('mixed',0,120,0),@('mixed',2,120,1),@('mixed',0,4500,1),@('mixed',2,4500,2),
                 @('process watch',2,4500,2),@('self-report',2,4500,2)){
    $source,$code,$cost,$issues=$case
    $reports=@($logged)
    if($source -eq 'process watch'){$reports=@()}
    if($source -eq 'self-report'){$reports+=New-WatReported Health 303 145 $cost $code}
    $events=$watched+@(New-WatObserved Health 303 145 $cost $code)
    $check=Get-WatHealthCheck @(Join-WatRuns $reports $events) $settled 3 3 3000
    Assert-WatEqual "$source/3/$cost/$([int]($code -ne 0))/$issues" (@($check.Source,$check.ByRole.Runs,
        $check.ByRole.CpuMsP95,$check.NonZeroExits,$check.Failures.Count) -join '/') "health smoke $source, exit $code, CPU $cost"
}
$overlap=@((New-WatObserved Health 304 4.9 120 2),(New-WatObserved Probe 305 15 4500 2))
$check=Get-WatHealthCheck @(Join-WatRuns $logged $overlap) $settled 3 3 3000
Assert-WatEqual '3/1/0/0' (@($check.ByRole.Runs,$check.ByRole.NonZeroExits,$check.NonZeroExits,$check.Failures.Count) -join '/') 'only restart-overlap exits are exempt'
Assert-WatEqual 1 (Get-WatHealthCheck @() $settled 3 3 3000).Failures.Count 'no health run observed'

# Agent and settings window samples. The last GUI reading failed and must not look like a drop to zero.
$resident=@(foreach($minute in 0..4){
    [pscustomobject]@{Utc=$base.AddMinutes($minute).ToString('O');Role='Agent';ProcessId=20;CpuMs=100+30*$minute;PrivateMiB=30+$minute;Handles=340
        GDIObjects=$(if($minute -lt 4){17+$minute});UserObjects=$(if($minute -lt 4){25});StartedUtc=$base.ToString('O')}
})
$resident+=[pscustomobject]@{Utc=$base.ToString('O');Role='Agent';ProcessId=21;CpuMs=5;PrivateMiB=9;Handles=9;GDIObjects=9;UserObjects=9;StartedUtc=$base.ToString('O')}
$item=Get-WatResidentSummary $resident 'Agent'
Assert-WatEqual '2/5/4/4/30' (@($item.Processes,$item.Samples,$item.GuiSamples,$item.Minutes,$item.CpuMsPerMinute) -join '/') 'agent summary'
Assert-WatEqual '30/34/340/340/17/20/25/25' (@($item.PrivateMiBFirst,$item.PrivateMiBLast,$item.HandlesFirst,$item.HandlesLast,$item.GDIObjectsFirst,$item.GDIObjectsLast,$item.UserObjectsFirst,$item.UserObjectsLast) -join '/') 'agent values'
$item=Get-WatResidentSummary $resident 'Desktop'
Assert-WatEqual '0/0/0//' (@($item.Processes,$item.Samples,$item.GuiSamples,$item.CpuMsPerMinute,$item.GDIObjectsLast) -join '/') 'settings window not open'

$folder=Join-Path ([IO.Path]::GetTempPath()) ('wat-report-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $folder | Out-Null
try{
    # Each instance is Role, PID, first hour, last hour, private MiB per day, handles per day and optionally USER objects per day.
    # Skip leaves out whole rows between two hours. Blank empties the named columns between two hours, or in every row.
    # Down adds samples in which DownRole is not running. The agent and desktop get GDI and USER objects, the service does not.
    function New-WatSeries([string]$name,[object[]]$instances,[switch]$Old,[double[]]$Down=@(),[string]$DownRole='Service',[double[]]$Skip=@(),
        [string[]]$Blank=@(),[double[]]$BlankHours=@(0,100000),[int]$BlankEvery=1,[int]$Step=10,[string]$Gdi='17',[string]$User='25'){
        $lines=New-Object Collections.Generic.List[string]
        $lines.Add('Utc,ServiceState,Role,ProcessId,CpuPercent,PrivateWorkingSetMiB,PrivateMiB,Handles,Threads,GDIObjects,UserObjects,Profile' + $(if(!$Old){',CpuMs,StartedUtc'}))
        $columns=@($lines[0] -split ',')
        $empty=@($Blank | ForEach-Object {[Array]::IndexOf($columns,$_)})
        foreach($i in $instances){
            $role,$id,$from,$to,$memory,$handles,$objects=$i
            for($minute=60*$from;$minute -le 60*$to;$minute+=$Step){
                if($Skip.Count -and $minute -ge 60*$Skip[0] -and $minute -lt 60*$Skip[1]){continue}
                $days=($minute-60*$from)/1440
                $noise=($minute/10)%3
                $line=@($base.AddMinutes($minute).ToString('O'),'Running',$role,$id,'0.01',(8+$noise/10+$memory*$days).ToString('0.00',$invariant),
                    (13+$noise/10+$memory*$days).ToString('0.00',$invariant),(350+$noise+[math]::Floor($handles*$days)).ToString($invariant),'14','','','test')
                if($role -ne 'Service'){$line[9]=$Gdi;$line[10]=$(if($objects){[string][math]::Floor([int]$User+$objects*$days)}else{$User})}
                if(!$Old){$line+=[string][math]::Floor(300+40*($minute-60*$from));$line+=$base.AddHours($from).ToString('O')}
                if($empty.Count -and $minute -ge 60*$BlankHours[0] -and $minute -lt 60*$BlankHours[1] -and ($minute/$Step)%$BlankEvery -eq 0){foreach($column in $empty){$line[$column]=''}}
                $lines.Add($line -join ',')
            }
        }
        foreach($hour in $Down){$lines.Add($base.AddHours($hour).ToString('O') + ",Stopped,$DownRole,0,,,,,,,,test" + $(if(!$Old){',,'}))}
        $file=Join-Path $folder ($name + '.csv')
        [IO.File]::WriteAllLines($file,$lines)
        return $file
    }
    function Test-WatSeries([string]$expected,[string]$file,[string]$role='Service',[hashtable]$options=@{}){
        $item=& (Join-Path $PSScriptRoot 'Measure-Report.ps1') -Path $file @options | Where-Object Role -eq $role
        Assert-WatEqual $expected $item.Result ([IO.Path]::GetFileNameWithoutExtension($file) + ' ' + $role)
        return $item
    }
    $stable=New-WatSeries 'stable' @(,@('Service',10,0,80,0,0))
    $item=Test-WatSeries 'Stable' $stable
    Assert-WatEqual '0/80/100/40' (@($item.Restarts,$item.LongestHours,$item.CoveragePercent,$item.CpuMsPerMinute) -join '/') 'stable details'
    [void](Test-WatSeries 'NoData' $stable 'Agent')
    [void](Test-WatSeries 'Incomplete' $stable 'Service' @{MinimumHours=720})
    [void](Test-WatSeries 'Stable' (New-WatSeries 'old-format' @(,@('Service',10,0,80,0,0)) -Old))
    $item=Test-WatSeries 'Growing' (New-WatSeries 'memory' @(,@('Service',10,0,80,6,0)))
    Assert-WatEqual 'PrivateMiB' ($item.Growing -join ',') 'growing metric'
    $rate=($item.Metrics | Where-Object Name -eq 'PrivateMiB').PerDay
    if([math]::Abs($rate-6) -gt 0.3){throw "FAIL daily growth. Expected about 6, got $rate"}
    $item=Test-WatSeries 'Growing' (New-WatSeries 'handles' @(,@('Service',10,0,80,0,60)))
    Assert-WatEqual 'Handles' ($item.Growing -join ',') 'growing handles'
    # Every instance looks flat, yet the PID keeps changing. This must never pass.
    $item=Test-WatSeries 'Interrupted' (New-WatSeries 'restarts' @(@('Service',10,0,30,0,0),@('Service',11,30.5,60,0,0),@('Service',10,60.5,150,0,0)))
    Assert-WatEqual '3/2' (@($item.Instances,$item.Restarts) -join '/') 'reused PID is a new instance'
    [void](Test-WatSeries 'Interrupted' (New-WatSeries 'stopped' @(,@('Service',10,0,80,0,0)) -Down 81))
    $item=Test-WatSeries 'Incomplete' (New-WatSeries 'gap' @(,@('Service',10,0,80,0,0)) -Skip 20,40)
    Assert-WatEqual 1210 $item.LongestGapMinutes 'gap length'
    # Two signed-in users at the same time are not a restart. Growth in the shorter session still counts.
    $item=Test-WatSeries 'Stable' (New-WatSeries 'sessions' @(@('Agent',20,0,80,0,0),@('Agent',21,5,79,0,0))) 'Agent'
    Assert-WatEqual '2/0' (@($item.Instances,$item.Restarts) -join '/') 'parallel sessions'
    $item=Test-WatSeries 'Growing' (New-WatSeries 'session-leak' @(@('Agent',20,0,80,0,0),@('Agent',21,5,79,8,0))) 'Agent'
    if($item.Reasons -notmatch '^PID 21 PrivateMiB grew by '){throw "FAIL growth names the session. Got '$($item.Reasons -join ',')'"}

    # Missing data must never pass as Stable. Required values depend on the role.
    $values='CpuPercent','PrivateWorkingSetMiB','PrivateMiB','Handles','Threads','GDIObjects','UserObjects','CpuMs'
    foreach($role in 'Agent','Desktop'){
        $item=Test-WatSeries 'Stable' (New-WatSeries "gui-$role" @(,@($role,20,0,80,0,0))) $role
        Assert-WatEqual '0/0' (@(@($item.Reasons).Count,@($item.Unmeasured).Count) -join '/') "$role without problems"
        $item=Test-WatSeries 'Incomplete' (New-WatSeries "gui-absent-$role" @(,@($role,20,0,80,0,0)) -Blank 'GDIObjects','UserObjects') $role
        Assert-WatEqual 'GDIObjects,UserObjects' ($item.Unmeasured -join ',') "$role unmeasured values"
        Assert-WatEqual '0/0//' (@($item.Metrics | Where-Object Name -like '*Objects' | ForEach-Object {$_.ValidSamples}) + @(($item.Metrics | Where-Object Name -eq 'GDIObjects').LastValidUtc,($item.Metrics | Where-Object Name -eq 'GDIObjects').Growth) -join '/') "$role unmeasured details"
    }
    $item=Test-WatSeries 'Incomplete' (New-WatSeries 'user-absent' @(,@('Agent',20,0,80,0,0)) -Blank 'UserObjects') 'Agent'
    Assert-WatEqual 'UserObjects' ($item.Unmeasured -join ',') 'one unmeasured value'
    # Older collectors wrote 0 when Windows refused the query. A single zero next to a real count is valid.
    $item=Test-WatSeries 'Incomplete' (New-WatSeries 'gui-refused' @(,@('Agent',20,0,80,0,0)) -Gdi 0 -User 0) 'Agent'
    Assert-WatEqual 'GDIObjects,UserObjects' ($item.Unmeasured -join ',') 'refused query is unmeasured'
    [void](Test-WatSeries 'Stable' (New-WatSeries 'no-gdi' @(,@('Agent',20,0,80,0,0)) -Gdi 0) 'Agent')
    $item=Test-WatSeries 'Growing' (New-WatSeries 'user-growth' @(,@('Agent',20,0,80,0,0,40))) 'Agent'
    Assert-WatEqual 'UserObjects' ($item.Growing -join ',') 'growing USER objects'
    # A CSV without the GUI columns, such as an older samples.csv.
    $bare=Join-Path $folder 'no-gui-columns.csv'
    $csvOptions=@{}
    if($PSVersionTable.PSVersion.Major -lt 6){$csvOptions.NoTypeInformation=$true}
    Import-Csv -LiteralPath (Join-Path $folder 'gui-Agent.csv') | Select-Object Utc,Role,ProcessId,PrivateMiB,Handles,StartedUtc | Export-Csv -LiteralPath $bare @csvOptions
    $item=Test-WatSeries 'Incomplete' $bare 'Agent'
    Assert-WatEqual 'GDIObjects,UserObjects' ($item.Unmeasured -join ',') 'missing columns are unmeasured'

    # The last day has rows but no values. The valid part alone is long enough in the second case.
    foreach($hours in 80,104){
        foreach($role in 'Service','Agent'){
            $item=Test-WatSeries 'Incomplete' (New-WatSeries "last-day-$hours" @(,@($role,20,0,$hours,0,0)) -Blank $values -BlankHours ($hours-24),1000) $role
            $metric=$item.Metrics | Where-Object Name -eq 'Handles'
            Assert-WatEqual ('1450/' + $base.AddMinutes(60*($hours-24)-10).ToString('O')) (@($metric.LongestGapMinutes,$metric.LastValidUtc) -join '/') "$role last valid value at $hours h"
            Assert-WatEqual 40 $item.CpuMsPerMinute 'missing CPU readings do not lower the rate'
        }
    }
    $item=Test-WatSeries 'Incomplete' (New-WatSeries 'late-handles' @(,@('Service',10,0,80,0,0)) -Blank 'Handles' -BlankHours 0,4)
    Assert-WatEqual 180 ($item.Metrics | Where-Object Name -eq 'Handles').LongestGapMinutes 'gap before the first valid value'

    # Two hours without rows, or without one value, although 98% of the samples exist.
    $item=Test-WatSeries 'Incomplete' (New-WatSeries 'missing-130' @(,@('Service',10,0,80,0,0)) -Skip 33.5,35.5)
    Assert-WatEqual 130 $item.LongestGapMinutes 'missing rows'
    $item=Test-WatSeries 'Incomplete' (New-WatSeries 'blank-130' @(,@('Agent',20,0,80,0,0)) -Blank 'UserObjects' -BlankHours 33.5,35.5) 'Agent'
    Assert-WatEqual '10/130' (@($item.LongestGapMinutes,($item.Metrics | Where-Object Name -eq 'UserObjects').LongestGapMinutes) -join '/') 'missing value'
    [void](Test-WatSeries 'Stable' (Join-Path $folder 'missing-130.csv') 'Service' @{MaxGapMinutes=150})
    [void](Test-WatSeries 'Stable' (New-WatSeries 'missing-50' @(,@('Service',10,0,80,0,0)) -Skip 33.5,34.1))
    [void](Test-WatSeries 'Incomplete' (New-WatSeries 'scattered' @(,@('Service',10,0,80,0,0)) -Blank 'PrivateMiB' -BlankEvery 5))
    # Hourly samples are the slowest that Measure.ps1 takes. One missing sample is already a gap of two hours.
    [void](Test-WatSeries 'Stable' (New-WatSeries 'hourly' @(,@('Service',10,0,80,0,0)) -Step 60))
    [void](Test-WatSeries 'Incomplete' (New-WatSeries 'hourly-gap' @(,@('Service',10,0,80,0,0)) -Step 60 -Skip 33,34))

    # The agent ran long enough, then disappeared for the last day while the service went on.
    $item=Test-WatSeries 'Interrupted' (New-WatSeries 'agent-gone' @(@('Service',10,0,104,0,0),@('Agent',20,0,80,0,0)) -Down (81..104) -DownRole 'Agent') 'Agent'
    Assert-WatEqual 1440 $item.EndGapMinutes 'time since the agent ended'
    $item=Test-WatSeries 'Incomplete' (New-WatSeries 'agent-rows-end' @(@('Service',10,0,104,0,0),@('Agent',20,0,80,0,0))) 'Agent'
    Assert-WatEqual 1440 $item.EndGapMinutes 'time since the last agent row'
    # One user signs out early. The other session alone meets every condition.
    $item=Test-WatSeries 'Stable' (New-WatSeries 'sign-out' @(@('Agent',20,0,80,0,0),@('Agent',21,20,100,0,0))) 'Agent'
    Assert-WatEqual '80/0' (@($item.LongestHours,$item.EndGapMinutes) -join '/') 'session that reaches the end'
    # A second session whose GUI counts were never read keeps the role from passing.
    $lines=@(Get-Content -LiteralPath (Join-Path $folder 'sessions.csv') | ForEach-Object {if($_ -match ',Agent,21,'){$_ -replace ',14,17,25,',',14,,,'}else{$_}})
    $second=Join-Path $folder 'second-session.csv'
    [IO.File]::WriteAllLines($second,[string[]]$lines)
    $item=Test-WatSeries 'Incomplete' $second 'Agent'
    Assert-WatEqual 'PID 21 has no valid GDIObjects,PID 21 has no valid UserObjects' ($item.Reasons -join ',') 'reasons name the session'
    # A power loss can cut off the last row.
    $cut=Join-Path $folder 'cut-off.csv'
    [IO.File]::WriteAllText($cut,[IO.File]::ReadAllText($stable) + '2026-12-24T08:1')
    [void](Test-WatSeries 'Stable' $cut)

    # The checks beside the trend. Memory and CPU come from the hours left until the end of an 80 hour recording.
    # The trend stays Stable in all of these cases, so only the separate checks can report them.
    function New-WatLevels([string]$name,[scriptblock]$Memory={20},[scriptblock]$CpuPerMinute={40},[scriptblock]$State={'Running'}){
        $lines=New-Object Collections.Generic.List[string]
        $lines.Add('Utc,ServiceState,Role,ProcessId,PrivateMiB,Handles,CpuMs,StartedUtc')
        $cpu=0.0
        for($minute=0;$minute -le 4800;$minute+=10){
            $left=(4800-$minute)/60
            $cpu+=10*(& $CpuPerMinute $left)
            # Joining strings always uses a decimal point. No value becomes an empty column.
            $lines.Add((@($base.AddMinutes($minute).ToString('O'),(& $State $left),'Service','10',"$(& $Memory $left)",'350',$cpu.ToString('0',$invariant),$base.ToString('O')) -join ','))
        }
        $file=Join-Path $folder ($name + '.csv')
        [IO.File]::WriteAllLines($file,$lines)
        return $file
    }
    function Test-WatChecks([string]$expected,[string]$file,[hashtable]$options=@{}){
        $item=Test-WatSeries 'Stable' $file 'Service' $options
        Assert-WatEqual $expected (@($item.Assessment,$item.RecentMemory,$item.CpuBudget,$item.ServiceState) -join '/') ([IO.Path]::GetFileNameWithoutExtension($file) + ' checks')
        Assert-WatEqual 0 @($item.Reasons).Count 'the checks leave the trend reasons alone'
        return $item
    }
    $item=Test-WatChecks 'Pass/Steady/Within/Running' (New-WatLevels 'level')
    Assert-WatEqual '20/20/40/40/0' (@($item.RecentPrivateMiB,$item.BaselinePrivateMiB,$item.CpuMsPerMinute,$item.CpuMsPerMinuteLastHour,@($item.Notices).Count) -join '/') 'level details'
    # Two samples at the end, two hours earlier in the day, and a short dip.
    [void](Test-WatChecks 'Pass/Steady/Within/Running' (New-WatLevels 'peaks' {param($left) if($left -lt 0.3 -or ($left -ge 3 -and $left -lt 5)){500}else{20}}))
    [void](Test-WatChecks 'Pass/Steady/Within/Running' (New-WatLevels 'dip' {param($left) if($left -ge 1 -and $left -lt 6){5}else{20}}))
    foreach($hours in 1,2.5,6,9){
        $item=Test-WatChecks 'Attention/Step/Within/Running' (New-WatLevels "step-$hours" {param($left) if($left -le $hours){50}else{20}})
        Assert-WatEqual '50/20' (@($item.RecentPrivateMiB,$item.BaselinePrivateMiB) -join '/') "step $hours hours before the end"
    }
    # The first half was higher, so the median of the whole run alone would hide this step.
    [void](Test-WatChecks 'Attention/Step/Within/Running' (New-WatLevels 'step-after-high' {param($left) if($left -gt 35){60}elseif($left -le 5){45}else{20}}))
    foreach($hours in 4,6){
        $item=Test-WatChecks 'Attention/Rising/Within/Running' (New-WatLevels "ramp-$hours" {param($left) 20+30*[math]::Max(0,$hours-$left)/$hours})
        if($item.Notices -notmatch '^PID 10 PrivateMiB is .* rose in each of the last three hours$'){throw "FAIL rising notice. Got '$($item.Notices -join ',')'"}
    }
    [void](Test-WatChecks 'Pass/Steady/Within/Running' (Join-Path $folder 'step-6.csv') @{MaxPrivateGrowthMiB=30})
    # Fifty minutes without a value are short enough for the trend, but the last hour is unknown.
    $item=Test-WatChecks 'Incomplete/NotAssessed/Within/Running' (New-WatLevels 'unknown-hour' {param($left) if($left -ge 1){20}})
    if($item.Notices -notmatch 'too few valid PrivateMiB values$'){throw "FAIL notice for missing memory. Got '$($item.Notices -join ',')'"}
    $item=Test-WatChecks 'Incomplete/NotAssessed/Within/Running' (Join-Path $folder 'hourly.csv')

    # One logical processor stays busy, for the whole run or only since two hours.
    $item=Test-WatChecks 'Attention/Steady/Over/Running' (New-WatLevels 'busy' -CpuPerMinute {60000})
    Assert-WatEqual 'PID 10 CPU time was 60000 ms per minute on average and 60000 ms per minute in the last hour. The budget is 480' ($item.Notices -join ',') 'busy notice'
    $item=Test-WatChecks 'Attention/Steady/Over/Running' (New-WatLevels 'busy-late' -CpuPerMinute {param($left) if($left -lt 2){6000}else{40}})
    Assert-WatEqual 'PID 10 CPU time was 6000 ms per minute in the last hour. The budget is 480' ($item.Notices -join ',') 'late load notice'
    [void](Test-WatChecks 'Attention/Steady/Over/Running' (Join-Path $folder 'level.csv') @{MaxCpuMsPerMinute=39})
    # Older recordings have no CpuMs. That is unknown, not within the budget.
    [void](Test-WatChecks 'Incomplete/Steady/NotAssessed/Running' (Join-Path $folder 'old-format.csv'))
    # The last reading alone says nothing about the last hour when the one before it is 20 hours old.
    [void](Test-WatChecks 'Incomplete/Steady/NotAssessed/Running' (New-WatSeries 'cpu-gap' @(,@('Service',10,0,80,0,0)) -Blank 'CpuMs' -BlankHours 60,79.9))

    # The process ID stayed the same, yet Windows reported another state once.
    $item=Test-WatChecks 'Attention/Steady/Within/NotRunning' (New-WatLevels 'paused' -State {param($left) if($left -eq 10){'Paused'}else{'Running'}})
    Assert-WatEqual ('Windows reported the service as Paused in 1 sample(s). Last at ' + $base.AddHours(70).ToString('O')) ($item.Notices -join ',') 'state notice'
    [void](Test-WatChecks 'Incomplete/Steady/Within/NotAssessed' (New-WatLevels 'no-state' -State {''}))
    $item=Test-WatSeries 'Interrupted' (Join-Path $folder 'stopped.csv')
    Assert-WatEqual 'Attention/NotRunning/0/' (@($item.Assessment,$item.ServiceState,$item.Restarts,$item.LastRestartUtc) -join '/') 'stopped service'
    # Restarts are counted apart from the memory and CPU of the process that runs now.
    $item=Test-WatSeries 'Interrupted' (Join-Path $folder 'restarts.csv')
    Assert-WatEqual ('Attention/2/' + $base.AddHours(60.5).ToString('O') + '/Steady/Within/Running') (@($item.Assessment,$item.Restarts,$item.LastRestartUtc,$item.RecentMemory,$item.CpuBudget,$item.ServiceState) -join '/') 'restarted service'
    $never=Join-Path $folder 'never-started.csv'
    [IO.File]::WriteAllLines($never,[string[]]@('Utc,ServiceState,Role,ProcessId',($base.ToString('O') + ',Stopped,Service,0')))
    $item=Test-WatSeries 'NoData' $never
    Assert-WatEqual 'Attention/NotRunning/NotAssessed/NotAssessed' (@($item.Assessment,$item.ServiceState,$item.RecentMemory,$item.CpuBudget) -join '/') 'service never ran'
    $item=Test-WatSeries 'NoData' $never 'Agent'
    Assert-WatEqual 'NoData/' (@($item.Assessment,$item.ServiceState) -join '/') 'agent never ran'
    # A short second session cannot be judged and does not hide the first. A long one with a late step counts.
    $item=Test-WatSeries 'Stable' (New-WatSeries 'short-session' @(@('Agent',20,0,80,0,0),@('Agent',21,79,80,0,0))) 'Agent'
    Assert-WatEqual 'Pass/Steady/Within/' (@($item.Assessment,$item.RecentMemory,$item.CpuBudget,$item.ServiceState) -join '/') 'short second session'
    $lines=@(Get-Content -LiteralPath (Join-Path $folder 'level.csv') | ForEach-Object {$_ -replace ',Service,10,',',Agent,20,'})
    $lines+=@(Get-Content -LiteralPath (Join-Path $folder 'step-6.csv') | Select-Object -Skip 1 | ForEach-Object {$_ -replace ',Service,10,',',Agent,21,'})
    $second=Join-Path $folder 'second-step.csv'
    [IO.File]::WriteAllLines($second,[string[]]$lines)
    $item=Test-WatSeries 'Incomplete' $second 'Agent'
    Assert-WatEqual 'Attention/Step/PID 21 PrivateMiB is 30 above its earlier level of 20. It is not rising steadily. Observe it again before calling it a leak' (@($item.Assessment,$item.RecentMemory,($item.Notices -join ',')) -join '/') 'step in a second session'

    $json=Join-Path $folder 'report.json'
    [void](Test-WatSeries 'Stable' $stable 'Service' @{Json=$json})
    $saved=Get-Content -Raw -LiteralPath $json | ConvertFrom-Json
    Assert-WatEqual 'Service,Agent,Desktop' (@($saved | ForEach-Object {$_.Role}) -join ',') 'JSON roles'
    Assert-WatEqual 'PrivateMiB,PrivateWorkingSetMiB,Handles,Threads' (@(@($saved)[0].Metrics | ForEach-Object {$_.Name}) -join ',') 'JSON metrics'

    # The combined target. Twelve hours with the service at 200 and the agent at 200 CPU ms per minute, 40 and 30 MiB.
    # Edit changes one row and gets the hour. A row whose Role is emptied is left out.
    function New-WatPairs([string]$name,[scriptblock]$Edit={},[int]$ServiceCpu=200,[int]$AgentCpu=200,[string]$Processors='4'){
        $lines=New-Object Collections.Generic.List[string]
        $lines.Add('Utc,ServiceState,Role,ProcessId,PrivateWorkingSetMiB,CpuMs,LogicalProcessors,StartedUtc')
        for($minute=0;$minute -le 720;$minute+=10){
            foreach($role in 'Service','Agent'){
                $row=@{State='Running';Role=$role;Id='10';Memory=40;Cpu=$ServiceCpu*$minute;Start=$base.ToString('O')}
                if($role -eq 'Agent'){$row.Id='20';$row.Memory=30;$row.Cpu=$AgentCpu*$minute}
                & $Edit $row ($minute/60)
                if($row.Role){$lines.Add((@($base.AddMinutes($minute).ToString('O'),$row.State,$row.Role,$row.Id,"$($row.Memory)","$($row.Cpu)",$Processors,$row.Start) -join ','))}
            }
        }
        $file=Join-Path $folder ($name + '.csv')
        [IO.File]::WriteAllLines($file,$lines)
        return $file
    }
    function Test-WatBudget([string]$expected,[string]$file,[hashtable]$options=@{}){
        if(!$options.ContainsKey('MinimumHours')){$options.MinimumHours=12}
        $item=& (Join-Path $PSScriptRoot 'Measure-Budget.ps1') -Path $file @options
        Assert-WatEqual $expected $item.Result ([IO.Path]::GetFileNameWithoutExtension($file) + " budget ($($item.Reasons -join ', '))")
        Assert-WatEqual ($expected -eq 'Pass') (@($item.Reasons).Count -eq 0) 'only a pass has no reasons'
        return $item
    }
    $pairs=New-WatPairs 'pairs'
    # Both Windows PowerShell and pwsh read the new columns, even when the soak runner is unavailable.
    $start=$base.ToString('O')
    $scheduled=Join-Path $folder 'planned.csv'
    $planned=[IO.File]::ReadAllLines($pairs)
    $planned[0]+=',PrivateMiB,Handles,GDIObjects,UserObjects,CaptureStartUtc,IntervalSeconds'
    for($i=1;$i -lt $planned.Length;$i++){$planned[$i]+=",30,200,20,22,$start,600"}
    [IO.File]::WriteAllLines($scheduled,$planned)
    $budget=Test-WatBudget 'Pass' $scheduled
    Assert-WatEqual '73/73/67/100' (@($budget.SampleCoverage.Present,$budget.SampleCoverage.Expected,
        $budget.SampleCoverage.PostWarmupExpected,$budget.SampleCoverage.WorstTailHourPercent) -join '/') 'inclusive planned coverage'
    $agent=Test-WatSeries 'Stable' $scheduled Agent @{MinimumHours=12}
    Assert-WatEqual 'Pass/Steady/6' (@($agent.Assessment,$agent.RecentGrowth,$agent.HourlyMedians.Handles.Count) -join '/') 'planned agent'
    foreach($broken in @('mixed interval',2,"$start,300"),@('blank interval',2,"$start,"),
                       @('invalid interval',1,"$start,0"),@('invalid start',1,'morning,600'),
                       @('mixed start',2,'2026-12-21T00:00:01Z,600')){
        $copy=$planned.Clone()
        $copy[$broken[1]]=$copy[$broken[1]].Replace("$start,600",$broken[2])
        [IO.File]::WriteAllLines($scheduled,$copy)
        Assert-WatEqual 'Incomplete' (Test-WatBudget 'Incomplete' $scheduled).SampleCoverage.Result $broken[0]
        [void](Test-WatSeries 'Incomplete' $scheduled Agent @{MinimumHours=12})
    }
    [IO.File]::WriteAllLines($scheduled,[string[]]($planned -replace ',600$',',300'))
    $budget=Test-WatBudget 'Incomplete' $scheduled
    Assert-WatEqual '73/145/100' (@($budget.SampleCoverage.Present,$budget.SampleCoverage.Expected,$budget.PairedPercent) -join '/') 'legacy paired percentage stays separate'
    [void](Test-WatSeries 'Incomplete' $scheduled Agent @{MinimumHours=12})
    # Of 1,460 scheduled slots, 1,400 are after warm-up. Exercise each boundary independently.
    . "$PSScriptRoot/Measure-Coverage.ps1"
    $plan=New-WatSamplePlan ([pscustomobject]@{CaptureStartUtc=$start;IntervalSeconds='60'}) @('CaptureStartUtc','IntervalSeconds')
    $slots=[Collections.Generic.HashSet[long]]::new()
    for($i=0;$i -lt 1460;$i++){
        if($i -lt 3 -or ($i -ge 60 -and $i -lt 700 -and $i%10 -eq 0) -or ($i -ge 1400 -and $i%10 -eq 0)){continue}
        [void]$slots.Add((Get-WatSampleSlot $plan $base.AddMinutes($i)))
        [void]$slots.Add((Get-WatSampleSlot $plan $base.AddMinutes($i).AddSeconds(29)))
    }
    $atLimit=Get-WatSampleCoverage $plan $slots $base.AddMinutes(1459) 24 60
    Assert-WatEqual 'Pass/95/95/90' (@($atLimit.Result,$atLimit.Percent,$atLimit.PostWarmupPercent,$atLimit.WorstTailHourPercent) -join '/') 'duplicate slots and exact limits'
    [void]$slots.Remove(4)
    $low=Get-WatSampleCoverage $plan $slots $base.AddMinutes(1459) 24 60
    Assert-WatEqual 'Incomplete/95' (@($low.Result,$low.PostWarmupPercent) -join '/') 'whole recording below 95%'
    [void]$slots.Add(4);[void]$slots.Add(2);[void]$slots.Remove(701)
    $low=Get-WatSampleCoverage $plan $slots $base.AddMinutes(1459) 24 60
    Assert-WatEqual 'Incomplete/95' (@($low.Result,$low.Percent) -join '/') 'post-warm-up below 95%'
    [void]$slots.Add(701);[void]$slots.Add(60);[void]$slots.Remove(1401)
    $low=Get-WatSampleCoverage $plan $slots $base.AddMinutes(1459) 24 60
    Assert-WatEqual 'Incomplete/95/88.33' (@($low.Result,$low.PostWarmupPercent,$low.WorstTailHourPercent) -join '/') 'last hour below 90%'
    if ($PSVersionTable.PSVersion -ge [version]'7.4') {
        # Virtual samples check both decision paths. This is not elapsed-time evidence.
        $soak=Join-Path $PSScriptRoot 'Test-Soak.ps1'
        $sample=Join-Path $folder 'synthetic-long.csv'
        $series=[Collections.Generic.List[string]]::new()
        $series.Add('Utc,ServiceState,Role,ProcessId,PrivateWorkingSetMiB,PrivateMiB,Handles,Threads,GDIObjects,UserObjects,CpuMs,LogicalProcessors,CaptureStartUtc,IntervalSeconds,StartedUtc')
        $start=$base.ToString('O')
        for($minute=0;$minute -le 720*60;$minute+=10){
            $at=$base.AddMinutes($minute).ToString('O')
            $series.Add("$at,Running,Service,120,20,30,250,15,,,$($minute*50),4,$start,600,$start")
            $series.Add("$at,Running,Agent,234,18,24,201,16,20,22,$($minute*25),4,$start,600,$start")
            if($minute -eq 72*60 -or $minute -eq 720*60){
                [IO.File]::WriteAllLines($sample,$series)
                $hours=[int]($minute/60)
                $long=& $soak -Path $sample -Hours $hours -RequirePass -Json (Join-Path $folder "synthetic-$hours.json")
                Assert-WatEqual 'Pass' $long.ResourceContinuity "synthetic $hours hours"
                Assert-WatEqual (1+6*$hours) $long.Combined.SampleCoverage.Expected "scheduled $hours hours"
                if($hours -eq 72){
                    Assert-WatEqual 'Incomplete' (& $soak -Path $sample -Hours 720).ResourceContinuity 'early month checkpoint'
                    $legacy=Join-Path $folder 'no-cadence.csv'
                    $oldRows=$series -replace 'CaptureStartUtc,IntervalSeconds,','' -replace "$start,600,",''
                    [IO.File]::WriteAllLines($legacy,[string[]]$oldRows)
                    $oldReport=& $soak -Path $legacy
                    Assert-WatEqual 'Incomplete/Pass/NotAssessed' (@($oldReport.ResourceContinuity,$oldReport.Combined.Result,
                        $oldReport.Combined.SampleCoverage.Result) -join '/') 'legacy report cannot certify a soak'
                    Assert-WatEqual 'Stable/Stable' ($oldReport.Processes.Result -join '/') 'legacy trends stay readable'
                }
            }
        }

        # Three-minute pairs, with 1,440 post-warm-up samples for exact coverage boundaries.
        # Vary cadence without changing which GUI readings were lost.
        function Test-WatCheckpoint([string]$case,[string]$expected){
            $lines=[Collections.Generic.List[string]]::new()
            $lines.Add($series[0])
            $seconds=0
            $last=if($case -in 'shortTail','trailingHour'){1422}elseif($case -eq 'justBelow90'){1438}else{1439}
            for($i=-20;$i -le $last;$i++){
                $step=180
                if($case -eq 'delayed92' -and $i -gt 0){$step=if($i%10 -lt 8){168}else{228}}
                if($case -like 'gap*' -and $i -in 500,501){$step=[int]$case.Substring(3)/2}
                if($i -gt -20){$seconds+=$step}
                $at=$base.AddSeconds($seconds).ToString('O')
                $missing=switch($case){
                    'exact90' {$i%10 -eq 0}
                    'justBelow90' {$i%10 -eq 0}
                    'below90' {$i%10 -eq 0 -or $i -in 5,15,25,35}
                    'regular92' {$i%12 -eq 0}
                    'delayed92' {$i%12 -eq 0}
                    default {$case -like 'gap*' -and $i -eq 500}
                }
                $gui=if($missing){','}else{'20,22'}
                $cpu=[math]::Floor(450*$seconds/60)
                if($case -eq 'warmCpu'){$cpu+=50*[math]::Min(3600,$seconds)}
                if($case -eq 'afterCpu'){$cpu+=50*[math]::Max(0,[math]::Min(3600,$seconds-3600))}
                $id=if($case -eq 'restart' -and $i -ge -10){121}else{120}
                $high=($case -eq 'shortTail' -and $i -ge 1421) -or ($case -eq 'trailingHour' -and $i -ge 1412) -or
                      ($case -eq 'splitHour' -and $i -ge 1390 -and $i -lt 1410)
                $ws=if($high){84}else{40}
                $lines.Add("$at,Running,Service,$id,$ws,90,250,15,,,$cpu,4,$start,180,$start")
                $lines.Add("$at,Running,Agent,234,30,42,201,16,$gui,$([math]::Floor($seconds/3)),4,$start,180,$start")
            }
            [IO.File]::WriteAllLines($sample,$lines)
            $report=$null
            $threw=$false
            try{& $soak -Path $sample -Hours 72 -RequirePass | ForEach-Object {$report=$_}}
            catch{
                if($_.Exception.Message -ne "Resource continuity is $expected at the 72 hour checkpoint."){throw}
                $threw=$true
            }
            Assert-WatEqual $expected $report.ResourceContinuity "$case verdict"
            Assert-WatEqual ($expected -ne 'Pass') $threw "$case RequirePass"
            return $report
        }
        $warm=Test-WatCheckpoint 'warmCpu' 'Pass'
        $svc=$warm.Processes | Where-Object Role -eq Service
        Assert-WatEqual '450/450/0.1958' (@($svc.CpuMsPerMinute,$svc.CpuMsPerMinuteLastHour,$warm.Combined.CpuPercent) -join '/') 'warm-up CPU excluded'
        Assert-WatEqual 'Over' (Test-WatSeries 'Stable' $sample).CpuBudget 'standalone CPU includes startup'
        $late=Test-WatCheckpoint 'afterCpu' 'Attention'
        Assert-WatEqual 'Over' ($late.Processes | Where-Object Role -eq Service).CpuBudget 'CPU after warm-up counts'
        Assert-WatEqual 'Interrupted' (Test-WatCheckpoint 'restart' 'Attention').Combined.Result 'warm-up restart counts'
        foreach($case in 'shortTail','splitHour','trailingHour'){
            $expected=if($case -eq 'shortTail'){'Pass'}else{'Attention'}
            $budget=(Test-WatCheckpoint $case $expected).Combined
            $memory=if($case -eq 'shortTail'){'Pass/70/114'}else{'Over/114/114'}
            Assert-WatEqual $memory (@($budget.Result,$budget.HighestHourMiB,$budget.PeakMiB) -join '/') "$case rolling memory"
        }
        # The original per-metric 90% boundary still applies. Complete pairs now need 95% as well.
        foreach($case in @('exact90','Incomplete',1296,90),@('justBelow90','Incomplete',1295,90),@('below90','Incomplete',1292,89.7),
                         @('regular92','Incomplete',1320,91.7),@('delayed92','Incomplete',1320,91.7),
                         @('gap600','Pass',1439,99.9,10),@('gap601','Incomplete',1439,99.9,10),@('gap610','Incomplete',1439,99.9,10.2)){
            $name,$expected,$valid,$share,$gap=$case
            $long=Test-WatCheckpoint $name $expected
            $combined=if($gap){'Pass'}else{'Incomplete'}
            Assert-WatEqual $combined $long.Combined.Result "$name complete service and agent pairs"
            $agent=$long.Processes | Where-Object Role -eq Agent
            $low=@($agent.Reasons | Where-Object {$_ -match 'valid GDIObjects in only'}).Count
            Assert-WatEqual ($name -in 'justBelow90','below90') ($low -gt 0) "$name original metric threshold"
            $metric=$agent.Metrics | Where-Object Name -eq GDIObjects
            Assert-WatEqual $valid $metric.ValidSamples "$name valid readings"
            Assert-WatEqual $share $metric.CoveragePercent "$name valid share"
            if($gap){Assert-WatEqual $gap $metric.LongestGapMinutes "$name gap"}
        }

        # The same two-minute timestamps can mean a good recording or half of a one-minute recording.
        function Test-WatTail([string]$case,[int]$interval,[string]$expected){
            $lines=[Collections.Generic.List[string]]::new()
            $lines.Add($series[0])
            $step=if($case -in 'planned','missing'){2}else{5}
            for($m=0;$m -le 4320;$m+=$step){
                if($case -eq 'sparse' -and $m -in 4270,4290){continue}
                $at=$base.AddMinutes($m).ToString('O')
                $t=[math]::Max(0,$m-3960)
                $s=$a=$g=$u=0
                switch($case){
                    'rise' {$s=$a=$g=$u=$t}
                    'sparse' {$a=$t}
                    'limits' {
                        $h=[math]::Max(0,[int][math]::Ceiling($t/60)-1)
                        $s=20*$h
                        $a=@(0,40,40,80,80,120)[$h]
                        $g=@(0,5,10,15,15,75)[$h]
                        $u=@(0,10,20,30,30,75)[$h]
                    }
                    'transient' {
                        if($t -gt 120){$s=360}
                        if($t -gt 150){$a=360}
                        if($t -gt 335 -and $t -le 350){$g=360}
                        if($t){$u=3*(($t-1)%120)}
                    }
                    'plateau' {$a=[math]::Min(360,[math]::Max(0,$m-3600))}
                }
                $lines.Add("$at,Running,Service,120,20,30,$(250+$s),15,,,$($m*50),4,$start,$interval,$start")
                $lines.Add("$at,Running,Agent,234,18,24,$(201+$a),16,$(20+$g),$(22+$u),$($m*25),4,$start,$interval,$start")
            }
            [IO.File]::WriteAllLines($sample,$lines)
            $json=Join-Path $folder "tail-$case.json"
            $threw=$false
            try{[void](& $soak -Path $sample -RequirePass -Json $json)}
            catch{
                if($_.Exception.Message -ne "Resource continuity is $expected at the 72 hour checkpoint."){throw}
                $threw=$true
            }
            $report=Get-Content -Raw -LiteralPath $json | ConvertFrom-Json
            Assert-WatEqual $expected $report.ResourceContinuity "$case saved verdict"
            Assert-WatEqual ($expected -ne 'Pass') $threw "$case RequirePass"
            return $report
        }
        $plan=(Test-WatTail planned 120 Pass).Combined.SampleCoverage
        Assert-WatEqual '2161/2161/100' (@($plan.Present,$plan.Expected,$plan.Percent) -join '/') 'intentional two minutes'
        $plan=(Test-WatTail missing 60 Incomplete).Combined.SampleCoverage
        Assert-WatEqual '2161/4321/50.01/50.01/50' (@($plan.Present,$plan.Expected,$plan.Percent,
            $plan.PostWarmupPercent,$plan.WorstTailHourPercent) -join '/') 'every other scheduled pair missing'
        $rise=Test-WatTail rise 300 Attention
        $agent=$rise.Processes[1]
        Assert-WatEqual 'Stable/Growing/Handles' (@($rise.Processes[0].Result,$rise.Processes[0].RecentGrowth,
            ($rise.Processes[0].RecentGrowing -join ',')) -join '/') 'service handles in the final six hours'
        Assert-WatEqual 'GDIObjects,Handles,UserObjects' ($agent.RecentGrowing -join ',') 'all tray counters'
        Assert-WatEqual '233.5,293.5,353.5,413.5,473.5,533.5' ($agent.HourlyMedians.Handles -join ',') 'hourly handle medians'
        $limits=Test-WatTail limits 300 Attention
        Assert-WatEqual 'Steady' $limits.Processes[0].RecentGrowth 'exactly 100 handles'
        Assert-WatEqual 'UserObjects' ($limits.Processes[1].RecentGrowing -join ',') 'four increases and at most 60% in one jump'
        $sparse=Test-WatTail sparse 300 Incomplete
        Assert-WatEqual '83.33/NotAssessed' (@($sparse.Combined.SampleCoverage.WorstTailHourPercent,
            $sparse.Processes[1].RecentGrowth) -join '/') 'incomplete final hour suppresses new growth check'
        $transient=Test-WatTail transient 300 Pass
        Assert-WatEqual 'Steady/Steady' ($transient.Processes.RecentGrowth -join '/') 'steps, spike and sawtooth'
        $plateau=(Test-WatTail plateau 300 Attention).Processes[1]
        Assert-WatEqual 'Growing/Steady' (@($plateau.Result,$plateau.RecentGrowth) -join '/') 'existing trend warning survives a flat final six hours'
    }
    $item=Test-WatBudget 'Pass' $pairs
    Assert-WatEqual 'NotAssessed' $item.SampleCoverage.Result 'legacy CSV has no reliable schedule'
    Assert-WatEqual '0.1667/4/70/70/12/100/NotProvided' (@($item.CpuPercent,$item.LogicalProcessors,$item.HighestHourMiB,$item.PeakMiB,$item.Hours,$item.PairedPercent,$item.Health) -join '/') 'budget details'
    [void](Test-WatBudget 'Incomplete' $pairs @{MinimumHours=72})
    # The number of processors comes from the recording or the operator, never from this PC.
    $unknown=New-WatPairs 'unknown-processors' -Processors ''
    $item=Test-WatBudget 'Incomplete' $unknown
    Assert-WatEqual '/' (@($item.CpuPercent,$item.LogicalProcessors) -join '/') 'no CPU share without the processor count'
    [void](Test-WatBudget 'Pass' $unknown @{LogicalProcessors=4})
    Assert-WatEqual 0.3333 (Test-WatBudget 'Over' $unknown @{LogicalProcessors=2}).CpuPercent 'share of two processors'
    $refused=$false
    try{[void](& (Join-Path $PSScriptRoot 'Measure-Budget.ps1') -Path $pairs -LogicalProcessors 8)}catch{$refused=$_.Exception.Message -like 'The CSV was recorded with 4 *'}
    Assert-WatEqual $true $refused 'contradicting processor count'
    # Each process alone is within the target. Together they are not.
    Assert-WatEqual 0.25 (Test-WatBudget 'Over' (New-WatPairs 'pair-cpu' -ServiceCpu 300 -AgentCpu 300)).CpuPercent 'combined CPU'
    # Sixty 62-second intervals, exactly 8 ms/s on four processors, then one more millisecond.
    $boundary=Join-Path $folder 'cpu-boundary.csv'
    $rows=@('Utc,ServiceState,Role,ProcessId,PrivateWorkingSetMiB,CpuMs,LogicalProcessors,StartedUtc')
    $rows+=@(foreach($i in 0..60){
        $seconds=$i*62
        $at=$base.AddSeconds($seconds).ToString('O')
        "$at,Running,Service,10,40,$($seconds*7),4,$($base.ToString('O'))"
        "$at,Running,Agent,20,30,$seconds,4,$($base.ToString('O'))"
    })
    [IO.File]::WriteAllLines($boundary,[string[]]$rows)
    Assert-WatEqual 0.2 (Test-WatBudget 'Pass' $boundary @{MinimumHours=1;WarmupMinutes=0}).CpuPercent 'exact CPU limit'
    $rows[-1]=$rows[-1].Replace(',3720,',',3721,')
    [IO.File]::WriteAllLines($boundary,[string[]]$rows)
    Assert-WatEqual 0.2 (Test-WatBudget 'Over' $boundary @{MinimumHours=1;WarmupMinutes=0}).CpuPercent 'above CPU limit before display rounding'
    Assert-WatEqual 105 (Test-WatBudget 'Over' (New-WatPairs 'pair-memory' {param($row,$hour) $row.Memory+=17.5})).HighestHourMiB 'combined memory'
    Assert-WatEqual '70/540' (@((Test-WatBudget 'Pass' (New-WatPairs 'pair-peak' {param($row,$hour) if($hour -eq 5 -and $row.Role -eq 'Agent'){$row.Memory=500}})) | ForEach-Object {$_.HighestHourMiB;$_.PeakMiB}) -join '/') 'short peak'
    [void](Test-WatBudget 'Over' (New-WatPairs 'pair-late' {param($row,$hour) if($hour -ge 11){$row.Memory+=20}}))
    # Anything but one uninterrupted pair must not pass.
    [void](Test-WatBudget 'Interrupted' (New-WatPairs 'pair-no-agent' {param($row,$hour) if($row.Role -eq 'Agent'){$row.Id='0';$row.Memory=$row.Cpu=$row.Start=''}}))
    [void](Test-WatBudget 'Incomplete' (New-WatPairs 'pair-one-role' {param($row,$hour) if($row.Role -eq 'Agent'){$row.Role=''}}))
    $item=Test-WatBudget 'Interrupted' (New-WatPairs 'pair-restart' {param($row,$hour) if($row.Role -eq 'Agent' -and $hour -ge 6){$row.Start=$base.AddHours(6).ToString('O');$row.Cpu=200*60*($hour-6)}})
    Assert-WatEqual '1/0.1667' (@($item.ProcessChanges,$item.CpuPercent) -join '/') 'restart with the same PID'
    [void](Test-WatBudget 'Interrupted' (New-WatPairs 'pair-paused' {param($row,$hour) if($hour -eq 6){$row.State='Paused'}}))
    [void](Test-WatBudget 'Incomplete' (New-WatPairs 'pair-gap' {param($row,$hour) if($hour -ge 6 -and $hour -lt 8){$row.Role=''}}))
    [void](Test-WatBudget 'Incomplete' (New-WatPairs 'pair-blank' {param($row,$hour) if($row.Role -eq 'Agent' -and $hour % 1 -eq 0){$row.Memory=''}}) @{MaxGapMinutes=30})
    # A CSV from before the required columns existed.
    [void](Test-WatBudget 'Incomplete' $bare @{LogicalProcessors=4})
    # Warm-up excludes resource costs only. A long early gap must not turn into a healthy run.
    $lateMissing=New-WatPairs 'pair-after-warmup' {param($row,$hour) if($hour -in 4,6,8){$row.Memory=''}}
    $lateResult=Test-WatBudget 'Incomplete' $lateMissing @{WarmupMinutes=180;MaxGapMinutes=30}
    Assert-WatEqual 94.5 $lateResult.PostWarmupPairedPercent 'post-warm-up completeness'
    $early=Test-WatBudget 'Incomplete' (New-WatPairs 'pair-early-gap' {param($row,$hour) if($hour -gt 0 -and $hour -lt 11){$row.Role=''}})
    Assert-WatEqual '12/1/660' (@($early.Hours,$early.ObservedHours,$early.LongestGapMinutes) -join '/') 'calendar vs observed'
    $short=Test-WatBudget 'Incomplete' (New-WatPairs 'pair-short-high' {param($row,$hour) if($hour -gt 0 -and $hour -lt 11.5){$row.Role=''}} -ServiceCpu 4000)
    Assert-WatEqual 30 $short.CpuMinutes 'short high CPU sample'
    Assert-WatEqual 1 @($short.Reasons | Where-Object {$_ -like 'Short CPU sample*'}).Count 'short CPU warning'
    $fragment=Test-WatBudget 'Incomplete' (New-WatPairs 'short-memory' {param($row,$hour) $row.Memory=60}) @{WarmupMinutes=690}
    Assert-WatEqual '/120' (@($fragment.HighestHourMiB,$fragment.PeakMiB) -join '/') 'half an hour cannot establish a high hour'
    [void](Test-WatBudget 'Interrupted' (New-WatPairs 'pair-warmup-restart' {param($row,$hour) if($hour -ge 0.5 -and $row.Role -eq 'Service'){$row.Id='11'}}))
    [void](Test-WatBudget 'Pass' (New-WatPairs 'pair-warmup-cost' {param($row,$hour) if($hour -lt 1){$row.Memory=500}}))
    # The health log of the same period.
    foreach($case in @('Ok','Pass',12,-1),@('Failed','Unhealthy',12,300),@('Failed','Unhealthy',12,15),@('Incomplete','Incomplete',6,-1)){
        $log=Join-Path $folder "health-$($case[0]).csv"
        $lines=@('utc,pid,exit,wall_ms,cpu_ms') + @(for($minute=0;$minute -le 60*$case[2];$minute+=5){"$($base.AddMinutes($minute).ToString('O')),$minute,$(if($minute -eq $case[3]){2}else{0}),300,60"})
        [IO.File]::WriteAllLines($log,[string[]]$lines)
        Assert-WatEqual $case[0] (Test-WatBudget $case[1] $pairs @{HealthPath=$log}).Health 'health log'
    }

    # One sample with a stand-in for the system query. The function hides the cmdlet, so nothing on this PC is read.
    $startedAt=$base.AddHours(3)
    # Measure.ps1 finds this variable through its caller. 0 means that no agent runs.
    $agentPid=0
    function Get-CimInstance([string]$ClassName,[string]$Filter){
        if($ClassName -eq 'Win32_Service'){return [pscustomobject]@{ProcessId=900;State='Running'}}
        foreach($process in @('WinAutoTask.Service',900),@('WinAutoTask.Agent',$agentPid)){
            if($process[1]){[pscustomobject]@{Name=$process[0];IDProcess=$process[1];ElapsedTime=$startedAt.ToFileTimeUtc();PercentProcessorTime=3000000;WorkingSetPrivate=8MB;PrivateBytes=13MB;HandleCount=350;ThreadCount=14}}
        }
    }
    $sample=Join-Path $folder 'once.csv'
    [void](& (Join-Path $PSScriptRoot 'Measure.ps1') -Once -Output $sample -Profile synthetic -IntervalSeconds 120)
    $row=@(Import-Csv -LiteralPath $sample)
    Assert-WatEqual 3 $row.Count 'one row per role'
    Assert-WatEqual ('900/13/350/300/' + $startedAt.ToString('O')) (@($row[0].ProcessId,$row[0].PrivateMiB,$row[0].Handles,$row[0].CpuMs,$row[0].StartedUtc) -join '/') 'sampled service row'
    Assert-WatEqual ([Environment]::ProcessorCount) $row[0].LogicalProcessors 'recorded processor count'
    Assert-WatEqual '120,120,120' ($row.IntervalSeconds -join ',') 'recorded cadence'
    Assert-WatEqual 1 @($row.CaptureStartUtc | Sort-Object -Unique).Count 'one recorded origin'
    Assert-WatEqual $true ($row[0].CaptureStartUtc -clike '*Z' -and $row[0].CaptureStartUtc -le $row[0].Utc) 'capture origin precedes sampling'
    if($SyntheticOnly){Write-Output 'PASS measurement scripts (synthetic only)';return}

    # The test process stands in for the agent. It owns one menu and one brush, so both counts must be read.
    if(-not ('WinAutoTaskTestGui' -as [type])){
        Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class WinAutoTaskTestGui {
    [DllImport("user32.dll")] public static extern IntPtr CreateMenu();
    [DllImport("user32.dll")] public static extern bool DestroyMenu(IntPtr menu);
    [DllImport("gdi32.dll")] public static extern IntPtr CreateSolidBrush(uint color);
    [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr item);
}
'@
    }
    $menu=[WinAutoTaskTestGui]::CreateMenu()
    $brush=[WinAutoTaskTestGui]::CreateSolidBrush(255)
    try{
        $agentPid=$PID
        $sample=Join-Path $folder 'gui.csv'
        [void](& (Join-Path $PSScriptRoot 'Measure.ps1') -Once -Output $sample)
        $row=@(Import-Csv -LiteralPath $sample | Where-Object Role -eq 'Agent')
        if([int]$row[0].GDIObjects -lt 1 -or [int]$row[0].UserObjects -lt 1){throw "FAIL GUI objects of a readable process. Got '$($row[0].GDIObjects)' and '$($row[0].UserObjects)'"}
    }finally{[void][WinAutoTaskTestGui]::DestroyMenu($menu);[void][WinAutoTaskTestGui]::DeleteObject($brush)}
    # No process has this number. An unreadable count is blank, never 0, and the operator is told once.
    $agentPid=[int]::MaxValue
    $sample=Join-Path $folder 'gui-unreadable.csv'
    $told=@(& (Join-Path $PSScriptRoot 'Measure.ps1') -Once -Output $sample 3>&1 | Where-Object {$_ -is [Management.Automation.WarningRecord]})
    $row=@(Import-Csv -LiteralPath $sample | Where-Object Role -eq 'Agent')
    Assert-WatEqual '//13/1' (@($row[0].GDIObjects,$row[0].UserObjects,$row[0].PrivateMiB,$told.Count) -join '/') 'unreadable GUI objects'
}finally{Remove-Item -LiteralPath $folder -Recurse -Force}
Write-Output 'PASS measurement scripts'
