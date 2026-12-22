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
$wanted='Get-WatPercentile','ConvertTo-WatUtc','Join-WatRuns','Get-WatMatchedStarts','Get-WatRunSummary'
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

$folder=Join-Path ([IO.Path]::GetTempPath()) ('wat-report-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $folder | Out-Null
try{
    # Each instance is Role, PID, first hour, last hour, private MiB per day, handles per day.
    function New-WatSeries([string]$name,[object[]]$instances,[switch]$Old,[double[]]$Down=@(),[double[]]$Skip=@()){
        $lines=New-Object Collections.Generic.List[string]
        $lines.Add('Utc,ServiceState,Role,ProcessId,CpuPercent,PrivateWorkingSetMiB,PrivateMiB,Handles,Threads,GDIObjects,UserObjects,Profile' + $(if(!$Old){',CpuMs,StartedUtc'}))
        foreach($i in $instances){
            $role,$id,$from,$to,$memory,$handles=$i
            for($minute=60*$from;$minute -le 60*$to;$minute+=10){
                if($Skip.Count -and $minute -ge 60*$Skip[0] -and $minute -lt 60*$Skip[1]){continue}
                $days=($minute-60*$from)/1440
                $noise=($minute/10)%3
                $line=@($base.AddMinutes($minute).ToString('O'),'Running',$role,$id,'0.01',(8+$noise/10+$memory*$days).ToString('0.00',$invariant),
                    (13+$noise/10+$memory*$days).ToString('0.00',$invariant),(350+$noise+[math]::Floor($handles*$days)).ToString($invariant),'14','','','test')
                if(!$Old){$line+=[string][math]::Floor(300+40*($minute-60*$from));$line+=$base.AddHours($from).ToString('O')}
                $lines.Add($line -join ',')
            }
        }
        foreach($hour in $Down){$lines.Add($base.AddHours($hour).ToString('O') + ',Stopped,Service,0,,,,,,,,test' + $(if(!$Old){',,'}))}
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
    [void](Test-WatSeries 'Growing' (New-WatSeries 'session-leak' @(@('Agent',20,0,80,0,0),@('Agent',21,5,79,8,0))) 'Agent')
    $json=Join-Path $folder 'report.json'
    [void](Test-WatSeries 'Stable' $stable 'Service' @{Json=$json})
    $saved=Get-Content -Raw -LiteralPath $json | ConvertFrom-Json
    Assert-WatEqual 'Service,Agent,Desktop' (@($saved | ForEach-Object {$_.Role}) -join ',') 'JSON roles'
    Assert-WatEqual 'PrivateMiB,PrivateWorkingSetMiB,Handles,Threads' (@(@($saved)[0].Metrics | ForEach-Object {$_.Name}) -join ',') 'JSON metrics'

    # One sample with a stand-in for the system query. The function hides the cmdlet, so nothing on this PC is read.
    $startedAt=$base.AddHours(3)
    function Get-CimInstance([string]$ClassName,[string]$Filter){
        if($ClassName -eq 'Win32_Service'){return [pscustomobject]@{ProcessId=900;State='Running'}}
        return [pscustomobject]@{Name='WinAutoTask.Service';IDProcess=900;ElapsedTime=$startedAt.ToFileTimeUtc();PercentProcessorTime=3000000;WorkingSetPrivate=8MB;PrivateBytes=13MB;HandleCount=350;ThreadCount=14}
    }
    $sample=Join-Path $folder 'once.csv'
    [void](& (Join-Path $PSScriptRoot 'Measure.ps1') -Once -Output $sample -Profile synthetic)
    $row=@(Import-Csv -LiteralPath $sample)
    Assert-WatEqual 3 $row.Count 'one row per role'
    Assert-WatEqual ('900/13/350/300/' + $startedAt.ToString('O')) (@($row[0].ProcessId,$row[0].PrivateMiB,$row[0].Handles,$row[0].CpuMs,$row[0].StartedUtc) -join '/') 'sampled service row'
}finally{Remove-Item -LiteralPath $folder -Recurse -Force}
Write-Output 'PASS measurement scripts'
