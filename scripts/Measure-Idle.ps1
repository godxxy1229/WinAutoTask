<#
.SYNOPSIS
Opt-in idle cost measurement for an installed WinAutoTask (O2). Read-only except for the measurement folder.

.DESCRIPTION
Tracks short-lived WinAutoTask processes (health task, reconcile helper, display helper), reports missed
samples, samples the service and agent, and summarizes the service's own opt-in counters.
Creating %ProgramData%\WinAutoTask\Data\measure enables the counters for processes started afterwards.
The health task picks it up on its next run. The service needs a restart (-Restart) to start writing.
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
                    if (h.IsInvalid || !queue.TryAdd(new StartInfo { Id = id, Handle = h,
                        Parent = Convert.ToInt32(e["ParentProcessID"]), Name = (string)e["ProcessName"],
                        Utc = DateTime.FromFileTimeUtc(Convert.ToInt64(e["TIME_CREATED"])) })) Missed++;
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
            while (queue.TryTake(out var item)) { item.Handle.Dispose(); Missed++; }
            queue.Dispose();
        }
    }
    // exit, wall ms, cpu ms, user ms, peak working set bytes, peak private bytes. Null while running.
    public static long[] Finish(SafeProcessHandle h) {
        if (WaitForSingleObject(h, 0) != 0) return null;
        uint code; long created, exited, kernel, user; Counters c;
        GetExitCodeProcess(h, out code);
        GetProcessTimes(h, out created, out exited, out kernel, out user);
        bool memory = K32GetProcessMemoryInfo(h, out c, (uint)Marshal.SizeOf(typeof(Counters)));
        return new long[] { (int)code, (exited - created) / 10000, (kernel + user) / 10000, user / 10000,
            memory ? (long)c.peakWs.ToUInt64() : -1, memory ? (long)c.peakPagefile.ToUInt64() : -1 };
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
        return [pscustomobject]@{Utc=[datetime]::UtcNow.ToString('O');Role=$role;ProcessId=$id;CpuMs=[long]$p.TotalProcessorTime.TotalMilliseconds;
            PrivateMiB=[math]::Round($p.PrivateMemorySize64/1MB,2);WorkingSetMiB=[math]::Round($p.WorkingSet64/1MB,2);Handles=$p.HandleCount;Threads=$p.Threads.Count}
    }catch{return $null}finally{$p.Dispose()}
}
function Read-WatCsv([string]$name,[int]$skip){
    $file=Join-Path $measure $name
    if(-not (Test-Path -LiteralPath $file)){return @()}
    return @(Import-Csv -LiteralPath $file | Select-Object -Skip $skip)
}
function Get-WatRows([string]$name){
    $file=Join-Path $measure $name
    if(Test-Path -LiteralPath $file){return @(Import-Csv -LiteralPath $file).Count}
    return 0
}

New-Item -ItemType Directory -Path $Output | Out-Null
$watch=[WinAutoTaskIdle+Watch]::new()
$created=$false
$tracked=@{}
$short=New-Object Collections.Generic.List[object]
$samples=New-Object Collections.Generic.List[object]
$startupMs=$null
$runningMs=$null
try{
    if(-not (Test-Path -LiteralPath $measure)){New-Item -ItemType Directory -Path $measure | Out-Null; $created=$true}
    $skipHealth=Get-WatRows 'health.csv'
    $skipService=Get-WatRows 'service.csv'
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
    $responsiveUtc=[datetime]::UtcNow.AddSeconds(5)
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
            try{
                $line=''
                try{$line=[string](Get-CimInstance -ClassName Win32_Process -Filter "ProcessId=$id" -ErrorAction Stop).CommandLine}catch{}
                $role=switch -Regex ($line){
                    '--health'{'Health';break}
                    '--reconcile'{'Reconcile';break}
                    '--display'{'Display';break}
                    '--signal|--check'{'Probe';break}
                    default{
                        if($id -eq $svcId){'Service'}elseif($parent -eq $PID){'Probe'}elseif($parent -eq $svcId){'ServiceChild'}else{$arrival.Name}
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
                $short.Add([pscustomobject]@{Utc=$t.Utc;Role=$t.Role;Name=$t.Name;ProcessId=$id;ParentId=$t.Parent;Exit=$done[0];WallMs=$done[1];CpuMs=$done[2];UserMs=$done[3];
                    PeakWorkingSetMiB=$(if($done[4] -ge 0){[math]::Round($done[4]/1MB,2)})
                    PeakPrivateMiB=$(if($done[5] -ge 0){[math]::Round($done[5]/1MB,2)})})
            }
        }
        if([datetime]::UtcNow -ge $nextSample){
            $s=Get-WatSample 'Service' $svcId
            if($s){
                $samples.Add($s)
                if(!$first -and [datetime]::UtcNow -ge $baselineAt){$first=$s}
            }
            foreach($agent in @(Get-Process -Name 'WinAutoTask.Agent' -ErrorAction SilentlyContinue)){
                $a=Get-WatSample 'Agent' $agent.Id; if($a){$samples.Add($a)}; $agent.Dispose()
            }
            $nextSample=[datetime]::UtcNow.AddSeconds(60)
        }
    }
    $last=Get-WatSample 'Service' $svcId
    $endId=[int](Get-CimInstance -ClassName Win32_Service -Filter "Name='WinAutoTask'").ProcessId
}finally{
    $watch.Dispose()
    foreach($t in $tracked.Values){$t.Handle.Dispose()}
}
$health=@(Read-WatCsv 'health.csv' $skipHealth)
$counters=@(Read-WatCsv 'service.csv' $skipService)
foreach($name in 'health.csv','service.csv'){
    $file=Join-Path $measure $name
    if(Test-Path -LiteralPath $file){Copy-Item -LiteralPath $file -Destination (Join-Path $Output $name)}
}
if($created -and -not $Keep){
    # Leave any unrelated contents in place.
    if((Get-Item -LiteralPath $measure).Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)){throw 'Unexpected measurement folder link'}
    foreach($name in 'health.csv','service.csv'){
        $file=Join-Path $measure $name
        if(Test-Path -LiteralPath $file -PathType Leaf){Remove-Item -LiteralPath $file}
    }
    if(!(Get-ChildItem -LiteralPath $measure -Force | Select-Object -First 1)){[IO.Directory]::Delete($measure)}
}
$short | Export-Csv -LiteralPath (Join-Path $Output 'short-lived.csv') -NoTypeInformation -Encoding UTF8
$samples | Export-Csv -LiteralPath (Join-Path $Output 'samples.csv') -NoTypeInformation -Encoding UTF8

$healthCpu=@($health | ForEach-Object {[double]$_.cpu_ms})
$healthSource='self-report'
if($healthCpu.Count -eq 0){$healthCpu=@($short | Where-Object Role -eq 'Health' | ForEach-Object {[double]$_.CpuMs}); $healthSource='process watch'}
# Runs that overlap a requested restart may legitimately report a missed pipe call. Only settled runs count.
$settled=$responsiveUtc
$healthExits=@($health | Where-Object {
    $ended=[datetime]::Parse($_.utc,[Globalization.CultureInfo]::InvariantCulture,[Globalization.DateTimeStyles]::RoundtripKind)
    $ended.AddMilliseconds(-[double]$_.wall_ms) -ge $settled
} | ForEach-Object {[int]$_.exit}) +
    @(if(-not $health){$short | Where-Object {$_.Role -eq 'Health' -and [datetime]::Parse($_.Utc,[Globalization.CultureInfo]::InvariantCulture,[Globalization.DateTimeStyles]::RoundtripKind) -ge $settled} | ForEach-Object {[int]$_.Exit}})
$reconcile=@($short | Where-Object Role -eq 'Reconcile')
$elapsedMin=$null; $svcCpuPerMin=$null
if($first -and $last){
    $elapsedMin=([datetime]$last.Utc-[datetime]$first.Utc).TotalMinutes
    if($elapsedMin -gt 0){$svcCpuPerMin=[math]::Round(($last.CpuMs-$first.CpuMs)/$elapsedMin,1)}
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
    ServiceCpuMsPerMinute=$svcCpuPerMin
    ServicePrivateMiB=@($(if($first){$first.PrivateMiB}),$(if($last){$last.PrivateMiB}))
    ServiceHandles=@($(if($first){$first.Handles}),$(if($last){$last.Handles}))
    ServiceThreads=@($(if($first){$first.Threads}),$(if($last){$last.Threads}))
    HealthRuns=$healthCpu.Count; HealthSource=$healthSource
    HealthNonZeroExits=@($healthExits | Where-Object {$_ -ne 0}).Count
    HealthCpuMsP50=(Get-WatPercentile $healthCpu 0.5); HealthCpuMsP95=(Get-WatPercentile $healthCpu 0.95)
    HealthWallMsP95=(Get-WatPercentile @($health | ForEach-Object {[double]$_.wall_ms}) 0.95)
    HealthPeakWorkingSetMiBMax=$(if($health){(@($health | ForEach-Object {[double]$_.peak_ws_mib}) | Measure-Object -Maximum).Maximum}else{$null})
    ReconcileRuns=$reconcile.Count
    ReconcileCpuMsTotal=$(if($reconcile.Count){($reconcile | Measure-Object CpuMs -Sum).Sum}else{0})
    ShortLivedCpuMsObserved=$(if($short.Count){($short | Where-Object { $_.Role -notin 'Probe','Service' } | Measure-Object CpuMs -Sum).Sum}else{0})
    ShortLivedMissed=$watch.Missed
    PipeAccepted=$(if($lastCounter){[long]$lastCounter.accepted}else{$null})
    PipeServed=$(if($lastCounter){[long]$lastCounter.served}else{$null})
    PipeRequestFaults=$(if($lastCounter){[long]$lastCounter.request_faults}else{$null})
    PipeAcceptFaults=$(if($lastCounter){[long]$lastCounter.accept_faults}else{$null})
    PipePeakActive=$(if($lastCounter){[long]$lastCounter.peak_active}else{$null})
}
$failures=New-Object Collections.Generic.List[string]
if($Smoke){
    if($svcId -le 0 -or $endId -ne $svcId){$failures.Add('service process changed or stopped during the run')}
    if($Restart -and ($startupMs -eq $null -or $startupMs -gt $MaxStartupSeconds*1000)){$failures.Add('service not responsive within ' + $MaxStartupSeconds + ' s')}
    if($Minutes -ge 2 -and $healthCpu.Count -lt 1){$failures.Add('no health task run observed')}
    if($summary.HealthNonZeroExits -gt 0){$failures.Add('health task reported a non-zero exit')}
    if($svcCpuPerMin -eq $null -or $svcCpuPerMin -gt $MaxServiceCpuMsPerMinute){$failures.Add('service idle CPU ' + $svcCpuPerMin + ' ms/min')}
    if($summary.HealthCpuMsP95 -ne $null -and $summary.HealthCpuMsP95 -gt $MaxHealthCpuMs){$failures.Add('health CPU p95 ' + $summary.HealthCpuMsP95 + ' ms')}
    if($first -and $last -and ($last.Handles-$first.Handles) -gt $MaxHandleGrowth){$failures.Add('service handle growth ' + ($last.Handles-$first.Handles))}
    if($Restart -and -not $counters){$failures.Add('service counters missing')}
    if($Minutes -ge 2 -and $health.Count -ge 2 -and !$short.Count){$failures.Add('no process starts captured by the observer')}
}
$summary.SmokeFailures=@($failures)
$summary | ConvertTo-Json -Depth 3 | Set-Content -LiteralPath (Join-Path $Output 'summary.json') -Encoding UTF8
[pscustomobject]$summary | Format-List | Out-String -Width 160 | Write-Output
if($failures.Count){Write-Error ('Idle smoke failed: ' + ($failures -join '; ')) -ErrorAction Continue; exit 1}
Write-Output $Output
