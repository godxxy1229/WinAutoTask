# Checks the measurement scripts with synthetic data in a temporary folder.
# Never queries or changes an installed WinAutoTask, so it is safe on any PC. Works in Windows PowerShell 5.1 and PowerShell 7.
[CmdletBinding()]
param()
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
$invariant=[Globalization.CultureInfo]::InvariantCulture
function Assert-WatEqual($expected,$actual,[string]$what){
    if([string]$expected -cne [string]$actual){throw "FAIL $what. Expected '$expected', got '$actual'"}
}
foreach($name in 'Measure.ps1','Measure-Idle.ps1','Measure-Report.ps1'){
    $tokens=$null;$errors=$null
    $tree=[Management.Automation.Language.Parser]::ParseFile((Join-Path $PSScriptRoot $name),[ref]$tokens,[ref]$errors)
    if($errors){throw "FAIL $name does not parse. $($errors[0])"}
    if($name -eq 'Measure-Idle.ps1'){$idle=$tree}
}

# Measure-Idle.ps1 needs elevation and an installed service. Load only its pure functions.
$wanted='Get-WatObservedCpu','Get-WatPercentile','ConvertTo-WatUtc','Join-WatRuns','Get-WatMatchedStarts','Get-WatRunSummary','Get-WatResidentSummary'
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

    $json=Join-Path $folder 'report.json'
    [void](Test-WatSeries 'Stable' $stable 'Service' @{Json=$json})
    $saved=Get-Content -Raw -LiteralPath $json | ConvertFrom-Json
    Assert-WatEqual 'Service,Agent,Desktop' (@($saved | ForEach-Object {$_.Role}) -join ',') 'JSON roles'
    Assert-WatEqual 'PrivateMiB,PrivateWorkingSetMiB,Handles,Threads' (@(@($saved)[0].Metrics | ForEach-Object {$_.Name}) -join ',') 'JSON metrics'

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
    [void](& (Join-Path $PSScriptRoot 'Measure.ps1') -Once -Output $sample -Profile synthetic)
    $row=@(Import-Csv -LiteralPath $sample)
    Assert-WatEqual 3 $row.Count 'one row per role'
    Assert-WatEqual ('900/13/350/300/' + $startedAt.ToString('O')) (@($row[0].ProcessId,$row[0].PrivateMiB,$row[0].Handles,$row[0].CpuMs,$row[0].StartedUtc) -join '/') 'sampled service row'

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
