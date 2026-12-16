[CmdletBinding()]
param(
    [ValidateRange(1,8760)][int]$Hours=72,
    [ValidateRange(1,3600)][int]$IntervalSeconds=60,
    [string]$Output=(Join-Path (Get-Location) ('WinAutoTask-' + (Get-Date -Format yyyyMMdd-HHmmss) + '.csv')),
    [switch]$Once
)
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
if(Test-Path -LiteralPath $Output){throw 'Choose a new output file.'}
$timer=[Diagnostics.Stopwatch]::StartNew()
$prior=@{}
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
            if($item){
                $procId=[int]$item.IDProcess
                $key="$role/$procId/$($item.ElapsedTime)"
                $ticks=[long]$item.PercentProcessorTime
                $private=[math]::Round($item.WorkingSetPrivate/1MB,2)
                $handles=$item.HandleCount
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
                Handles=$handles
            } | Export-Csv -LiteralPath $Output @csvOptions -Append -Encoding UTF8
        }
    }
    $prior=$current
    if($Once -or $timer.Elapsed.TotalHours -ge $Hours){break}
    Start-Sleep -Seconds $IntervalSeconds
}while($true)
Write-Output $Output
