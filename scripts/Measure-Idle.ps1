<#
.SYNOPSIS
Opt-in idle cost measurement for an installed WinAutoTask (O2). Read-only except for the measurement folder.

.DESCRIPTION
Reads the rows that the health task, reconcile helper and display helper write about their own runs, watches
process starts from the outside, samples the service and agent, and summarizes the service's opt-in counters.
An open settings window is sampled as well. GDI and USER objects are read for the agent and settings window only.
A run seen by both sources counts once. runs.csv holds that combined list. short-lived.csv is the outside view only.
Creating %ProgramData%\WinAutoTask\Data\measure enables the counters for processes started afterwards.
The health task and helpers pick it up on their next run. The service needs a restart (-Restart) to start writing.
Command lines are read only to label a process. They are never written.
No schedule, power or display action is requested. Requires an elevated session.

.EXAMPLE
.\Measure-Idle.ps1 -Minutes 3 -Restart -Smoke -Output $env:RUNNER_TEMP\wat-idle
.EXAMPLE
.\Measure-Idle.ps1 -Minutes 1440 -Profile monitors-9 -Keep
#>
[CmdletBinding()]
param(
    [ValidateRange(1,43200)][int]$Minutes=10,
    [ValidatePattern('^[A-Za-z0-9._-]{1,40}$')][string]$Profile='unlabeled',
    [string]$Output=(Join-Path (Get-Location) ('WinAutoTask-idle-' + (Get-Date -Format yyyyMMdd-HHmmss))),
    [switch]$Restart,
    [switch]$Keep,
    [switch]$Smoke,
    [int]$MaxStartupSeconds=30,
    [int]$MaxServiceCpuMsPerMinute=1500,
    [int]$MaxHealthCpuMs=3000,
    [int]$MaxHandleGrowth=500
)
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
$principal=[Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
if(-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)){throw 'Run from an elevated session.'}
if(Test-Path -LiteralPath $Output){throw 'Choose a new output folder.'}
$data=Join-Path $env:ProgramData 'WinAutoTask\Data'
$measure=Join-Path $data 'measure'
$service=Get-CimInstance -ClassName Win32_Service -Filter "Name='WinAutoTask'"
if(-not $service -or -not (Test-Path -LiteralPath $data)){throw 'WinAutoTask is not installed.'}
$exe=$service.PathName.Trim()
if($exe.StartsWith('"')){$exe=$exe.Substring(1,$exe.IndexOf('"',1)-1)}else{$exe=($exe -split '\s+')[0]}
if(-not ('WinAutoTaskIdle' -as [type])){
    Add-Type -ReferencedAssemblies System.Diagnostics.Process,System.Management,System.ComponentModel.Primitives,System.Collections.Concurrent,System.Threading,System.Runtime.InteropServices -TypeDefinition @'
using System;
using System.Collections.Concurrent;
using System.Management;
using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
public static class WinAutoTaskIdle {
    [StructLayout(LayoutKind.Sequential)] struct Counters { public uint cb, faults; public UIntPtr peakWs, ws, a, b, c, d, pagefile, peakPagefile; }
    [DllImport("kernel32.dll", SetLastError=true)] static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll")] static extern uint WaitForSingleObject(SafeProcessHandle h, uint ms);
    [DllImport("kernel32.dll")] static extern bool GetExitCodeProcess(SafeProcessHandle h, out uint code);
    [DllImport("kernel32.dll")] static extern bool GetProcessTimes(SafeProcessHandle h, out long created, out long exited, out long kernel, out long user);
    [DllImport("kernel32.dll")] static extern bool K32GetProcessMemoryInfo(SafeProcessHandle h, out Counters c, uint size);
    [DllImport("user32.dll")] static extern uint GetGuiResources(SafeProcessHandle h, uint flags);
    // GDI and USER object counts. GetGuiResources returns 0 when it fails. A process with a window
    // or tray icon never has zero of both, so that result is reported as unreadable (null).
    public static int[] Gui(int pid) {
        using var h = OpenProcess(0x1000, false, pid);
        if (h.IsInvalid) return null;
        int gdi = (int)GetGuiResources(h, 0), user = (int)GetGuiResources(h, 1);
        return gdi > 0 || user > 0 ? new[] { gdi, user } : null;
    }
    public sealed class StartInfo {
        public int Id, Parent;
        public string Name;
        public DateTime Utc;
        public SafeProcessHandle Handle;
    }
    // Acquire the handle as soon as WMI signals a start, even when PowerShell is busy
    // restarting the service or processing a previous event. No polling of process lists.
    public sealed class Watch : IDisposable {
        readonly ManagementEventWatcher watcher = new ManagementEventWatcher(
            "SELECT * FROM Win32_ProcessStartTrace WHERE ProcessName LIKE 'WinAutoTask%'");
        readonly BlockingCollection<StartInfo> queue = new BlockingCollection<StartInfo>(128);
        bool closed;
        public int Missed { get; private set; }
        public Watch() {
            watcher.EventArrived += Arrived;
            try { watcher.Start(); } catch { Dispose(); throw; }
        }
        void Arrived(object sender, EventArrivedEventArgs args) {
            lock(queue) {
                if (closed) return;
                SafeProcessHandle h = null;
                try {
                    using var e = args.NewEvent;
                    int id = Convert.ToInt32(e["ProcessID"]);
                    h = OpenProcess(0x1000 | 0x100000, false, id);
                    // WMI may deliver a valid start after a fast helper has already
                    // exited. Keep the event for independent PID/time correlation.
                    if (h.IsInvalid) { h.Dispose(); h = null; Missed++; }
                    if (!queue.TryAdd(new StartInfo { Id = id, Handle = h,
                        Parent = Convert.ToInt32(e["ParentProcessID"]), Name = (string)e["ProcessName"],
                        Utc = DateTime.FromFileTimeUtc(Convert.ToInt64(e["TIME_CREATED"])) })) { if (h != null) Missed++; }
                    else h = null;
                } catch (Exception) { Missed++; }
                finally { h?.Dispose(); }
            }
        }
        public StartInfo Next(int timeout) => queue.TryTake(out var item, timeout) ? item : null;
        public void Dispose() {
            lock(queue) { if (closed) return; closed = true; }
            watcher.EventArrived -= Arrived;
            watcher.Dispose();
            while (queue.TryTake(out var item)) { if (item.Handle != null) { item.Handle.Dispose(); Missed++; } }
            queue.Dispose();
        }
    }
    // exit, wall ms, cpu ms, user ms, peak working set bytes, peak private bytes. Null while running.
    // The last value is the creation time as a UTC file time, the same clock a process uses for its own report.
    public static long[] Finish(SafeProcessHandle h) {
        if (WaitForSingleObject(h, 0) != 0) return null;
        uint code; long created, exited, kernel, user; Counters c;
        GetExitCodeProcess(h, out code);
        GetProcessTimes(h, out created, out exited, out kernel, out user);
        bool memory = K32GetProcessMemoryInfo(h, out c, (uint)Marshal.SizeOf(typeof(Counters)));
        return new long[] { (int)code, (exited - created) / 10000, (kernel + user) / 10000, user / 10000,
            memory ? (long)c.peakWs.ToUInt64() : -1, memory ? (long)c.peakPagefile.ToUInt64() : -1, created };
    }
}
'@
}
function Get-WatPercentile([double[]]$values,[double]$p){
    if(-not $values -or $values.Count -eq 0){return $null}
    $sorted=@($values | Sort-Object)
    return $sorted[[math]::Min($sorted.Count-1,[math]::Ceiling($p*$sorted.Count)-1)]
}
function Get-WatSample([string]$role,[int]$id){
    $p=$null
    try{$p=Get-Process -Id $id -ErrorAction Stop}catch{return $null}
    try{
        # Windows may give the number of an exited process to another program.
        if($p.ProcessName -notlike 'WinAutoTask*'){return $null}
        $gdi=$userObjects=$null
        if($role -ne 'Service'){
            $gui=[WinAutoTaskIdle]::Gui($id)
            if($gui){$gdi,$userObjects=$gui}
        }
        return [pscustomobject]@{Utc=[datetime]::UtcNow.ToString('O');Role=$role;ProcessId=$id;CpuMs=[long]$p.TotalProcessorTime.TotalMilliseconds;
            PrivateMiB=[math]::Round($p.PrivateMemorySize64/1MB,2);WorkingSetMiB=[math]::Round($p.WorkingSet64/1MB,2);Handles=$p.HandleCount;Threads=$p.Threads.Count
            GDIObjects=$gdi;UserObjects=$userObjects;StartedUtc=$p.StartTime.ToUniversalTime().ToString('O')}
    }catch{return $null}finally{$p.Dispose()}
}
# First and last valid values of the most sampled process of one role. Values that were never read stay blank.
# GuiSamples below Samples means that GDI and USER objects are missing for part of the run.
function Get-WatResidentSummary([object[]]$Samples,[string]$Role){
    $set=@($Samples | Where-Object {$_ -and $_.Role -eq $Role})
    $groups=@($set | Group-Object {[string]$_.ProcessId + '|' + $_.StartedUtc} | Sort-Object Count -Descending)
    $rows=@(if($groups.Count){$groups[0].Group})
    $span=0;$cpu=$null
    if($rows.Count -gt 1){
        $span=((ConvertTo-WatUtc $rows[-1].Utc)-(ConvertTo-WatUtc $rows[0].Utc)).TotalMinutes
        if($span -gt 0){$cpu=[math]::Round(($rows[-1].CpuMs-$rows[0].CpuMs)/$span,1)}
    }
    $item=[ordered]@{Role=$Role;Processes=$groups.Count;Samples=$rows.Count
        GuiSamples=@($rows | Where-Object {$null -ne $_.GDIObjects -and $null -ne $_.UserObjects}).Count
        Minutes=[math]::Round($span,1);CpuMsPerMinute=$cpu}
    foreach($name in 'PrivateMiB','Handles','GDIObjects','UserObjects'){
        $valid=@($rows | Where-Object {$null -ne $_.$name} | ForEach-Object {$_.$name})
        $item[$name + 'First']=$(if($valid.Count){$valid[0]})
        $item[$name + 'Last']=$(if($valid.Count){$valid[-1]})
    }
    return [pscustomobject]$item
}
function ConvertTo-WatUtc([string]$text){
    return [datetime]::Parse($text,[Globalization.CultureInfo]::InvariantCulture,[Globalization.DateTimeStyles]::RoundtripKind)
}
# Combines self-reported runs with processes seen from the outside so that each run appears once.
# The self-report wins. An observed process is added only when no self-report has its PID and start time.
function Join-WatRuns([object[]]$Reported,[object[]]$Observed,[double]$ToleranceSeconds=2){
    $seen=@{}
    $all=@(foreach($row in @($Observed)){
        if(-not $row){continue}
        $entry=[pscustomobject]@{Row=$row;Started=ConvertTo-WatUtc $row.Utc;Matched=$false}
        $key=[string]$row.ProcessId
        if(-not $seen.ContainsKey($key)){$seen[$key]=New-Object Collections.Generic.List[object]}
        $seen[$key].Add($entry)
        $entry
    })
    foreach($item in @($Reported)){
        if(-not $item){continue}
        $row=$item.Row
        $started=(ConvertTo-WatUtc $row.utc).AddMilliseconds(-[double]$row.wall_ms)
        $match=$null
        if($seen.ContainsKey([string]$row.pid)){
            $match=$seen[[string]$row.pid] | Where-Object {-not $_.Matched -and [math]::Abs(($_.Started-$started).TotalSeconds) -le $ToleranceSeconds} |
                Sort-Object {[math]::Abs(($_.Started-$started).TotalSeconds)} | Select-Object -First 1
        }
        if($match){$match.Matched=$true}
        [pscustomobject]@{StartedUtc=$started.ToString('O');Role=$item.Role;Source='self-report';AlsoObserved=[bool]$match;ProcessId=[int]$row.pid
            Exit=[long]$row.exit;WallMs=[long]$row.wall_ms;CpuMs=[long]$row.cpu_ms;PeakWorkingSetMiB=$row.peak_ws_mib}
    }
    foreach($entry in $all){
        if($entry.Matched){continue}
        $row=$entry.Row
        [pscustomobject]@{StartedUtc=$row.Utc;Role=$row.Role;Source='process watch';AlsoObserved=$true;ProcessId=[int]$row.ProcessId
            Exit=[long]$row.Exit;WallMs=[long]$row.WallMs;CpuMs=[long]$row.CpuMs;PeakWorkingSetMiB=$row.PeakWorkingSetMiB}
    }
}
function Get-WatMatchedStarts([object[]]$Reported,[object[]]$Starts){
    # Reuse the one-to-one match. Never count a delayed start as an extra CPU sample.
    if(!$Reported.Count -or !$Starts.Count){return 0}
    $events=@(foreach($s in $Starts){
        if($s.Name -eq 'WinAutoTask.Service.exe'){
            [pscustomobject]@{Utc=$s.Utc;ProcessId=$s.ProcessId;Role='Start';CpuMs=0;WallMs=0;Exit=0;PeakWorkingSetMiB=$null}
        }
    })
    return @(Join-WatRuns $Reported $events | Where-Object {$_.Source -eq 'self-report' -and $_.AlsoObserved}).Count
}
# The watcher may see only the service or a readiness probe. In strict mode
# Measure-Object -Property returns no object for an empty filtered sequence.
function Get-WatObservedCpu([object[]]$Observations){
    $total=0.0
    foreach($item in $Observations){
        if($item.Role -notin 'Probe','Service'){$total+=[double]$item.CpuMs}
    }
    return $total
}
function Get-WatRunSummary([object[]]$Runs,[string]$Role,[double]$ElapsedMinutes){
    $set=@($Runs | Where-Object {$_ -and $_.Role -eq $Role})
    $cpu=@($set | ForEach-Object {[double]$_.CpuMs})
    $total=if($cpu.Count){($cpu | Measure-Object -Sum).Sum}else{0}
    return [pscustomobject][ordered]@{
        Role=$Role; Runs=$set.Count
        SelfReported=@($set | Where-Object Source -eq 'self-report').Count
        ObservedOnly=@($set | Where-Object Source -eq 'process watch').Count
        NonZeroExits=@($set | Where-Object Exit -ne 0).Count
        CpuMsTotal=$total
        CpuMsPerMinute=$(if($ElapsedMinutes -gt 0){[math]::Round($total/$ElapsedMinutes,1)}else{$null})
        CpuMsP50=(Get-WatPercentile $cpu 0.5); CpuMsP95=(Get-WatPercentile $cpu 0.95)
    }
}
# A crashed health task may have no self-report. Use the same matched runs for the summary and smoke.
function Get-WatHealthCheck([object[]]$Runs,[datetime]$Settled,[double]$ElapsedMinutes,[int]$Minutes,[int]$MaxHealthCpuMs){
    $tasks=@($Runs | Where-Object Role -eq 'Health')
    $stats=Get-WatRunSummary $tasks 'Health' $ElapsedMinutes
    $source=if(!$stats.Runs){'none'}elseif(!$stats.SelfReported){'process watch'}elseif(!$stats.ObservedOnly){'self-report'}else{'mixed'}
    # Only the exit check exempts tasks that started during a requested restart.
    $errors=@($tasks | Where-Object {$_.Exit -ne 0 -and (ConvertTo-WatUtc $_.StartedUtc) -ge $Settled}).Count
    $peaks=@(foreach($task in $tasks){if($null -ne $task.PeakWorkingSetMiB -and $task.PeakWorkingSetMiB -ne ''){[double]$task.PeakWorkingSetMiB}})
    [pscustomobject]@{
        ByRole=$stats; Source=$source; NonZeroExits=$errors
        WallMsP95=(Get-WatPercentile @(foreach($task in $tasks){$task.WallMs}) 0.95)
        PeakWorkingSetMiBMax=$(if($peaks.Count){($peaks | Measure-Object -Maximum).Maximum})
        Failures=@(
            if($Minutes -ge 2 -and !$stats.Runs){'no health task run observed'}
            if($errors){'health task reported a non-zero exit'}
            if($null -ne $stats.CpuMsP95 -and $stats.CpuMsP95 -gt $MaxHealthCpuMs){"health CPU p95 $($stats.CpuMsP95) ms"}
        )
    }
}
# Reads the copies in the output folder, so the summary and the saved files always agree.
function Read-WatCsv([string]$name,[int]$skip){
    $file=Join-Path $Output $name
    if(-not (Test-Path -LiteralPath $file)){return @()}
    return @(Import-Csv -LiteralPath $file | Select-Object -Skip $skip)
}
function Get-WatRows([string]$name){
    $file=Join-Path $measure $name
    if(Test-Path -LiteralPath $file){return @(Import-Csv -LiteralPath $file).Count}
    return 0
}
function Save-WatLogs{
    foreach($name in $logs){
        $file=Join-Path $measure $name
        if(-not (Test-Path -LiteralPath $file -PathType Leaf)){continue}
        for($try=1;$try -le 5;$try++){
            try{Copy-Item -LiteralPath $file -Destination (Join-Path $Output $name) -Force;break}
            catch{if($try -eq 5){Write-Warning ("Could not copy $name. " + $_.Exception.Message)}else{Start-Sleep -Milliseconds 100}}
        }
    }
}
# Turns measurement off. A running process may add one more row meanwhile, so retry briefly.
function Remove-WatMeasureFolder{
    if(-not (Test-Path -LiteralPath $measure)){return}
    if((Get-Item -LiteralPath $measure -Force).Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)){throw 'Unexpected measurement folder link'}
    for($try=1;$try -le 10;$try++){
        try{
            foreach($name in $logs){
                $file=Join-Path $measure $name
                if(Test-Path -LiteralPath $file -PathType Leaf){Remove-Item -LiteralPath $file}
            }
            # Leave any unrelated contents in place.
            if(Get-ChildItem -LiteralPath $measure -Force | Where-Object {$logs -notcontains $_.Name}){break}
            [IO.Directory]::Delete($measure)
            return
        }catch{Start-Sleep -Milliseconds 200}
    }
    Write-Warning "Measurement is still on because the folder could not be removed. Delete it to turn measurement off. $measure"
}

$logs='health.csv','reconcile.csv','display.csv','service.csv'
New-Item -ItemType Directory -Path $Output | Out-Null
$watch=[WinAutoTaskIdle+Watch]::new()
$created=$false
$tracked=@{}
$starts=New-Object Collections.Generic.List[object]
$short=New-Object Collections.Generic.List[object]
$samples=New-Object Collections.Generic.List[object]
$startupMs=$null
$runningMs=$null
try{
    if(-not (Test-Path -LiteralPath $measure)){New-Item -ItemType Directory -Path $measure | Out-Null; $created=$true}
    $skip=@{}
    foreach($name in $logs){$skip[$name]=Get-WatRows $name}
    $observing=[Diagnostics.Stopwatch]::StartNew()
    if($Restart){
        Stop-Service -Name WinAutoTask
        $clock=[Diagnostics.Stopwatch]::StartNew()
        Start-Service -Name WinAutoTask
        $runningMs=$clock.ElapsedMilliseconds
        do{
            & $exe --signal *> $null
            if($LASTEXITCODE -eq 0){$startupMs=$clock.ElapsedMilliseconds}else{Start-Sleep -Milliseconds 250}
        }until($startupMs -ne $null -or $clock.Elapsed.TotalSeconds -gt [math]::Max(60,$MaxStartupSeconds))
    }
    $svcId=[int](Get-CimInstance -ClassName Win32_Service -Filter "Name='WinAutoTask'").ProcessId
    $sampleId=$svcId
    $responsiveUtc=if($Restart){[datetime]::UtcNow.AddSeconds(5)}else{[datetime]::MinValue}
    $first=$null
    $warmupSeconds=if($Restart -and $Minutes -ge 2){60}else{0}
    $baselineAt=[datetime]::UtcNow.AddSeconds($warmupSeconds)
    $deadline=[datetime]::UtcNow.AddMinutes($Minutes)
    $nextSample=[datetime]::UtcNow
    while([datetime]::UtcNow -lt $deadline){
        $arrival=$watch.Next(1000)
        while($arrival){
            $id=$arrival.Id
            $parent=$arrival.Parent
            $handle=$arrival.Handle
            $starts.Add([pscustomobject]@{Utc=$arrival.Utc.ToString('O');ProcessId=$id;Name=$arrival.Name;HandleCaptured=($null -ne $handle)})
            if($null -eq $handle){$arrival=$watch.Next(0);continue}
            try{
                $line=''
                try{$line=[string](Get-CimInstance -ClassName Win32_Process -Filter "ProcessId=$id" -ErrorAction Stop).CommandLine}catch{}
                $role=switch -Regex ($line){
                    '--health'{'Health';break}
                    '--reconcile'{'Reconcile';break}
                    '--display'{'Display';break}
                    # Windows Task Scheduler starts --signal for registered schedules. That is product cost.
                    '--signal'{if($parent -eq $PID){'Probe'}else{'Signal'};break}
                    '--check'{'Probe';break}
                    default{
                        # A service process started after a crash has a new PID and no arguments.
                        if($id -eq $svcId -or ($line -and $arrival.Name -eq 'WinAutoTask.Service.exe' -and $line -notmatch '\s--')){'Service'}
                        elseif($parent -eq $PID){'Probe'}elseif($parent -eq $svcId){'ServiceChild'}else{$arrival.Name}
                    }
                }
                $tracked[$id]=[pscustomobject]@{Handle=$handle;Role=$role;Parent=$parent;Name=$arrival.Name;Utc=$arrival.Utc.ToString('O')}
            }catch{$handle.Dispose();throw}
            $arrival=$watch.Next(0)
        }
        foreach($id in @($tracked.Keys)){
            $t=$tracked[$id]
            $done=[WinAutoTaskIdle]::Finish($t.Handle)
            if($done){
                $t.Handle.Dispose()
                $tracked.Remove($id)
                $startedUtc=if($done[6] -gt 0){[datetime]::FromFileTimeUtc($done[6]).ToString('O')}else{$t.Utc}
                $short.Add([pscustomobject]@{Utc=$startedUtc;Role=$t.Role;Name=$t.Name;ProcessId=$id;ParentId=$t.Parent;Exit=$done[0];WallMs=$done[1];CpuMs=$done[2];UserMs=$done[3];
                    PeakWorkingSetMiB=$(if($done[4] -ge 0){[math]::Round($done[4]/1MB,2)})
                    PeakPrivateMiB=$(if($done[5] -ge 0){[math]::Round($done[5]/1MB,2)})})
            }
        }
        if([datetime]::UtcNow -ge $nextSample){
            $s=if($sampleId -gt 0){Get-WatSample 'Service' $sampleId}
            if(!$s){
                # Follow the service to its new process after a restart.
                $sampleId=[int](Get-CimInstance -ClassName Win32_Service -Filter "Name='WinAutoTask'").ProcessId
                if($sampleId -gt 0){$s=Get-WatSample 'Service' $sampleId}
            }
            if($s){
                $samples.Add($s)
                if(!$first -and $s.ProcessId -eq $svcId -and [datetime]::UtcNow -ge $baselineAt){$first=$s}
            }
            foreach($role in 'Agent','Desktop'){
                foreach($resident in @(Get-Process -Name ('WinAutoTask.' + $role) -ErrorAction SilentlyContinue)){
                    $a=Get-WatSample $role $resident.Id; if($a){$samples.Add($a)}; $resident.Dispose()
                }
            }
            $nextSample=[datetime]::UtcNow.AddSeconds(60)
        }
    }
    $last=Get-WatSample 'Service' $svcId
    $endId=[int](Get-CimInstance -ClassName Win32_Service -Filter "Name='WinAutoTask'").ProcessId
    $observedMinutes=$observing.Elapsed.TotalMinutes
}finally{
    $watch.Dispose()
    foreach($t in $tracked.Values){$t.Handle.Dispose()}
    # Also after an error or Ctrl+C, so an interrupted run does not leave measurement on.
    Save-WatLogs
    if($created -and -not $Keep){Remove-WatMeasureFolder}
}
$health=@(Read-WatCsv 'health.csv' $skip['health.csv'])
$counters=@(Read-WatCsv 'service.csv' $skip['service.csv'])
$reported=@(
    foreach($row in $health){[pscustomobject]@{Role='Health';Row=$row}}
    foreach($row in @(Read-WatCsv 'reconcile.csv' $skip['reconcile.csv'])){[pscustomobject]@{Role='Reconcile';Row=$row}}
    foreach($row in @(Read-WatCsv 'display.csv' $skip['display.csv'])){[pscustomobject]@{Role='Display';Row=$row}}
)
$runs=@(Join-WatRuns $reported $short.ToArray() | Sort-Object StartedUtc)
$matchedStarts=Get-WatMatchedStarts $reported $starts.ToArray()
$starts | Export-Csv -LiteralPath (Join-Path $Output 'starts.csv') -Encoding UTF8
$runs | Export-Csv -LiteralPath (Join-Path $Output 'runs.csv') -Encoding UTF8
$short | Export-Csv -LiteralPath (Join-Path $Output 'short-lived.csv') -Encoding UTF8
$samples | Export-Csv -LiteralPath (Join-Path $Output 'samples.csv') -Encoding UTF8

$healthCheck=Get-WatHealthCheck $runs $responsiveUtc $observedMinutes $Minutes $MaxHealthCpuMs
$roles=@('Reconcile','Display') + @($runs | ForEach-Object {$_.Role} | Where-Object {$_ -notin 'Health','Reconcile','Display','Probe','Service'} | Sort-Object -Unique)
$byRole=@($healthCheck.ByRole) + @($roles | ForEach-Object {Get-WatRunSummary $runs $_ $observedMinutes})
$reconcile=$byRole | Where-Object Role -eq 'Reconcile'
$residents=@('Agent','Desktop' | ForEach-Object {Get-WatResidentSummary $samples.ToArray() $_})
$elapsedMin=$null; $svcCpuPerMin=$null
if($first -and $last){
    $elapsedMin=([datetime]$last.Utc-[datetime]$first.Utc).TotalMinutes
    if($elapsedMin -gt 0){$svcCpuPerMin=($last.CpuMs-$first.CpuMs)/$elapsedMin}
}
$lastCounter=$counters | Select-Object -Last 1
$readyRow=$counters | Where-Object event -eq 'ready' | Select-Object -Last 1
$summary=[ordered]@{
    Profile=$Profile; Minutes=$Minutes; Utc=[datetime]::UtcNow.ToString('O')
    Os=[Environment]::OSVersion.Version.ToString(); Architecture=[Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString()
    Processors=[Environment]::ProcessorCount
    ServiceRestartedDuringRun=($svcId -ne $endId)
    WarmupSeconds=$warmupSeconds
    StartToRunningMs=$runningMs; StartToResponsiveMs=$startupMs
    ServiceReadyMs=$(if($readyRow){[long]$readyRow.ready_ms}else{$null})
    ServiceCpuMsPerMinute=$(if($null -ne $svcCpuPerMin){[math]::Round($svcCpuPerMin,1)})
    ServicePrivateMiB=@($(if($first){$first.PrivateMiB}),$(if($last){$last.PrivateMiB}))
    ServiceHandles=@($(if($first){$first.Handles}),$(if($last){$last.Handles}))
    ServiceThreads=@($(if($first){$first.Threads}),$(if($last){$last.Threads}))
    HealthRuns=$healthCheck.ByRole.Runs; HealthSource=$healthCheck.Source
    HealthNonZeroExits=$healthCheck.NonZeroExits
    HealthCpuMsP50=$healthCheck.ByRole.CpuMsP50; HealthCpuMsP95=$healthCheck.ByRole.CpuMsP95
    HealthWallMsP95=$healthCheck.WallMsP95
    HealthPeakWorkingSetMiBMax=$healthCheck.PeakWorkingSetMiBMax
    ReconcileRuns=$reconcile.Runs
    ReconcileCpuMsTotal=$reconcile.CpuMsTotal
    ObservedMinutes=[math]::Round($observedMinutes,2)
    # The agent and settings window are resident processes. ResidentByRole and samples.csv cover them.
    ShortLivedCpuMsTotal=($byRole | Where-Object {$_.Role -notin 'WinAutoTask.Agent.exe','WinAutoTask.Desktop.exe'} | Measure-Object CpuMsTotal -Sum).Sum
    ShortLivedCpuMsObserved=(Get-WatObservedCpu $short.ToArray())
    ShortLivedMissed=$watch.Missed
    ProcessStarts=$starts.Count
    MatchedHelperStarts=$matchedStarts
    CompletedObservations=$short.Count
    PipeAccepted=$(if($lastCounter){[long]$lastCounter.accepted}else{$null})
    PipeServed=$(if($lastCounter){[long]$lastCounter.served}else{$null})
    PipeRequestFaults=$(if($lastCounter){[long]$lastCounter.request_faults}else{$null})
    PipeAcceptFaults=$(if($lastCounter){[long]$lastCounter.accept_faults}else{$null})
    PipePeakActive=$(if($lastCounter){[long]$lastCounter.peak_active}else{$null})
    RunsByRole=$byRole
    ResidentByRole=$residents
}
$failures=New-Object Collections.Generic.List[string]
if($Smoke){
    if($svcId -le 0 -or $endId -ne $svcId){$failures.Add('service process changed or stopped during the run')}
    if($Restart -and ($startupMs -eq $null -or $startupMs -gt $MaxStartupSeconds*1000)){$failures.Add('service not responsive within ' + $MaxStartupSeconds + ' s')}
    foreach($failure in $healthCheck.Failures){$failures.Add($failure)}
    if($null -eq $svcCpuPerMin -or $svcCpuPerMin -gt $MaxServiceCpuMsPerMinute){$failures.Add('service idle CPU ' + $summary.ServiceCpuMsPerMinute + ' ms/min')}
    if($first -and $last -and ($last.Handles-$first.Handles) -gt $MaxHandleGrowth){$failures.Add('service handle growth ' + ($last.Handles-$first.Handles))}
    if($Restart -and -not $counters){$failures.Add('service counters missing')}
    if($Minutes -ge 2 -and $health.Count -ge 2 -and !$short.Count -and !$matchedStarts){
        $failures.Add('no completed processes or matching helper starts captured by the observer')
    }
}
$summary.SmokeFailures=@($failures)
$summary | ConvertTo-Json -Depth 3 | Set-Content -LiteralPath (Join-Path $Output 'summary.json') -Encoding UTF8
[pscustomobject]$summary | Select-Object -Property * -ExcludeProperty RunsByRole,ResidentByRole | Format-List | Out-String -Width 160 | Write-Output
$byRole | Format-Table -AutoSize | Out-String -Width 160 | Write-Output
$residents | Format-List | Out-String -Width 160 | Write-Output
foreach($item in $residents){
    if($item.GuiSamples -lt $item.Samples){Write-Warning ($item.Role + ' GDI and USER objects were read in ' + $item.GuiSamples + ' of ' + $item.Samples + ' samples.')}
}
if($failures.Count){Write-Error ('Idle smoke failed: ' + ($failures -join '; ')) -ErrorAction Continue; exit 1}
Write-Output $Output
