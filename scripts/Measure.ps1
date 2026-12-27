[CmdletBinding()]
param(
    [ValidateRange(1,8760)][int]$Hours=72,
    [ValidateRange(1,3600)][int]$IntervalSeconds=60,
    [string]$Output=(Join-Path (Get-Location) ('WinAutoTask-' + (Get-Date -Format yyyyMMdd-HHmmss) + '.csv')),
    [switch]$Once,
    # Optional short run and profile label for comparing idle profiles (O2). Measure-Idle.ps1 adds short-lived processes.
    # Measure-Report.ps1 summarizes the result per process instance.
    # Measure-Budget.ps1 checks the combined idle target of the service and the agent.
    [ValidateRange(0,525600)][int]$Minutes=0,
    [ValidatePattern('^[A-Za-z0-9._-]{0,40}$')][string]$Profile=''
)
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
if(Test-Path -LiteralPath $Output){throw 'Choose a new output file.'}
$prior=@{}
$failed=0
$pending=New-Object Collections.Generic.List[object]
$guiWarned=$false
if(-not ('WinAutoTaskGui' -as [type])){
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class WinAutoTaskGui {
    [DllImport("user32.dll")] static extern uint GetGuiResources(IntPtr process, uint flags);
    [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint access, bool inherit, int id);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
    // GDI and USER object counts. GetGuiResources returns 0 when it fails. A process with a window
    // or tray icon never has zero of both, so that result is reported as unreadable (null).
    public static int[] Read(int id) {
        IntPtr process = OpenProcess(0x1000, false, id);
        if (process == IntPtr.Zero) return null;
        try {
            int gdi = (int)GetGuiResources(process, 0), user = (int)GetGuiResources(process, 1);
            return gdi > 0 || user > 0 ? new[] { gdi, user } : null;
        } finally { CloseHandle(process); }
    }
}
'@
}
$csvOptions=@{}
if($PSVersionTable.PSVersion.Major -lt 6){$csvOptions.NoTypeInformation=$true}
# Keep the planned start even when the first query fails.
$captureStart=[datetime]::UtcNow.ToString('O')
$timer=[Diagnostics.Stopwatch]::StartNew()
do {
    $now=$timer.Elapsed.TotalSeconds
    $current=@{}
    $roles='Service','Agent','Desktop'
    try{
        $service=Get-CimInstance -ClassName Win32_Service -Filter "Name='WinAutoTask'"
        $svcId=if($service){[int]$service.ProcessId}else{0}
        $state=if($service){$service.State}else{'Absent'}
        $running=@(Get-CimInstance -ClassName Win32_PerfRawData_PerfProc_Process -Filter "Name LIKE 'WinAutoTask%'")
        $failed=0
    }catch{
        # One failed query must not end a 30 day run. It leaves a gap, which the report shows. Ten in a row stop the run.
        $failed++
        if($Once -or $failed -ge 10){throw}
        $roles=@()
    }
    $stamp=[datetime]::UtcNow.ToString('O')
    foreach($role in $roles){
        $candidates=@($running | Where-Object {
            ($role -eq 'Service' -and $svcId -gt 0 -and $_.IDProcess -eq $svcId) -or
            ($role -ne 'Service' -and $_.Name -match ('^WinAutoTask\.'+$role+'(#\d+)?$'))
        })
        if(!$candidates.Count){$candidates=@($null)}
        foreach($item in $candidates){
            $cpu=$null
            $procId=0
            $private=$null
            $handles=$null
            $threads=$bytes=$gdi=$userObjects=$null
            $cpuMs=$started=$null
            if($item){
                $procId=[int]$item.IDProcess
                $key="$role/$procId/$($item.ElapsedTime)"
                $ticks=[long]$item.PercentProcessorTime
                $cpuMs=[long][math]::Floor($ticks/10000)
                # The raw counter holds the process creation time. Together with the PID it identifies one process instance.
                $started=[datetime]::FromFileTimeUtc([long]$item.ElapsedTime).ToString('O')
                $private=[math]::Round($item.WorkingSetPrivate/1MB,2)
                $handles=$item.HandleCount
                $threads=$item.ThreadCount
                $bytes=[math]::Round($item.PrivateBytes/1MB,2)
                if($role -ne 'Service'){
                    # Blank means unreadable. Measure-Report.ps1 then reports the value as missing.
                    $gui=[WinAutoTaskGui]::Read($procId)
                    if($gui){$gdi,$userObjects=$gui}
                    elseif(!$guiWarned){
                        $guiWarned=$true
                        Write-Warning "GDI and USER objects of $role (PID $procId) could not be read. Without them the report cannot call it Stable. Run this script in the signed-in user's session."
                    }
                }
                $current[$key]=@($ticks,$now)
                if($prior.ContainsKey($key) -and $now -gt $prior[$key][1] -and $ticks -ge $prior[$key][0]){
                    $cpu=[math]::Round(($ticks-$prior[$key][0])/100000/($now-$prior[$key][1])/[Environment]::ProcessorCount,4)
                }
            }
            $pending.Add([pscustomobject]@{
                Utc=$stamp
                ServiceState=$state
                Role=$role
                ProcessId=$procId
                CpuPercent=$cpu
                PrivateWorkingSetMiB=$private
                PrivateMiB=$bytes
                Handles=$handles
                Threads=$threads
                GDIObjects=$gdi
                UserObjects=$userObjects
                Profile=$Profile
                CpuMs=$cpuMs
                # CpuMs can only be turned into a share of the PC with this number, also on another PC.
                LogicalProcessors=[Environment]::ProcessorCount
                CaptureStartUtc=$captureStart
                IntervalSeconds=$IntervalSeconds
                StartedUtc=$started
            })
        }
    }
    $prior=$current
    $finished=$Once -or ($Minutes -gt 0 -and $timer.Elapsed.TotalMinutes -ge $Minutes) -or ($Minutes -eq 0 -and $timer.Elapsed.TotalHours -ge $Hours)
    if($pending.Count){
        # Another program may have the file open. Keep a limited number of rows and write them with the next sample.
        try{$pending | Export-Csv -LiteralPath $Output @csvOptions -Append -Encoding UTF8;$pending.Clear()}
        catch{if($finished -or $pending.Count -ge 1000){throw}}
    }
    if($finished){break}
    Start-Sleep -Seconds $IntervalSeconds
}while($true)
Write-Output $Output
