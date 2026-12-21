[CmdletBinding()]
param(
    [ValidateRange(1,8760)][int]$Hours=72,
    [ValidateRange(1,3600)][int]$IntervalSeconds=60,
    [string]$Output=(Join-Path (Get-Location) ('WinAutoTask-' + (Get-Date -Format yyyyMMdd-HHmmss) + '.csv')),
    [switch]$Once,
    # Optional short run and profile label for comparing idle profiles (O2). Measure-Idle.ps1 adds short-lived processes.
    [ValidateRange(0,525600)][int]$Minutes=0,
    [ValidatePattern('^[A-Za-z0-9._-]{0,40}$')][string]$Profile=''
)
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
if(Test-Path -LiteralPath $Output){throw 'Choose a new output file.'}
$timer=[Diagnostics.Stopwatch]::StartNew()
$prior=@{}
if(-not ('WinAutoTaskMeasure' -as [type])){
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class WinAutoTaskMeasure {
    [DllImport("user32.dll")] public static extern uint GetGuiResources(IntPtr process, uint flags);
}
'@
}
$csvOptions=@{}
if($PSVersionTable.PSVersion.Major -lt 6){$csvOptions.NoTypeInformation=$true}
do {
    $now=$timer.Elapsed.TotalSeconds
    $current=@{}
    $service=Get-CimInstance -ClassName Win32_Service -Filter "Name='WinAutoTask'"
    $svcId=if($service){[int]$service.ProcessId}else{0}
    $state=if($service){$service.State}else{'Absent'}
    $running=@(Get-CimInstance -ClassName Win32_PerfRawData_PerfProc_Process -Filter "Name LIKE 'WinAutoTask%'")
    $stamp=[datetime]::UtcNow.ToString('O')
    foreach($role in 'Service','Agent','Desktop'){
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
            if($item){
                $procId=[int]$item.IDProcess
                $key="$role/$procId/$($item.ElapsedTime)"
                $ticks=[long]$item.PercentProcessorTime
                $private=[math]::Round($item.WorkingSetPrivate/1MB,2)
                $handles=$item.HandleCount
                $threads=$item.ThreadCount
                $bytes=[math]::Round($item.PrivateBytes/1MB,2)
                if($role -ne 'Service'){
                    $process=$null
                    try{
                        $process=[Diagnostics.Process]::GetProcessById($procId)
                        $gdi=[WinAutoTaskMeasure]::GetGuiResources($process.Handle,0)
                        $userObjects=[WinAutoTaskMeasure]::GetGuiResources($process.Handle,1)
                    }catch{ }finally{if($process){$process.Dispose()}}
                }
                $current[$key]=@($ticks,$now)
                if($prior.ContainsKey($key) -and $now -gt $prior[$key][1] -and $ticks -ge $prior[$key][0]){
                    $cpu=[math]::Round(($ticks-$prior[$key][0])/100000/($now-$prior[$key][1])/[Environment]::ProcessorCount,4)
                }
            }
            [pscustomobject]@{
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
            } | Export-Csv -LiteralPath $Output @csvOptions -Append -Encoding UTF8
        }
    }
    $prior=$current
    if($Once -or ($Minutes -gt 0 -and $timer.Elapsed.TotalMinutes -ge $Minutes) -or ($Minutes -eq 0 -and $timer.Elapsed.TotalHours -ge $Hours)){break}
    Start-Sleep -Seconds $IntervalSeconds
}while($true)
Write-Output $Output
