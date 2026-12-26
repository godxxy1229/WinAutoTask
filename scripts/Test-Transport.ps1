[CmdletBinding()]
param([Parameter(Mandatory)][string]$AppDirectory,[ValidateRange(1,5000000)][int]$Requests=100000,
    [ValidateRange(0,128)][int]$TestGen0MiB=0, [switch]$TraceGc,
    [ValidateRange(0,256)][int]$Schedules=0,
    [ValidateRange(0,3600)][int]$ObserveSeconds=0,
    [ValidateRange(0.001,100)][double]$MaxIdleCpuPercent=0.2)
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
if ($ObserveSeconds -and $TraceGc) {throw 'Measure low-load CPU and trace GC in separate runs.'}
$previous=$env:WAT_TEST_PROFILE
$id=[guid]::NewGuid().ToString('N')
$env:WAT_TEST_PROFILE=$id
$proc=$null
$previousGc=$env:WAT_TEST_GC
$previousPolicy=$env:DOTNET_GCgen0size
$gcFile=Join-Path ([IO.Path]::GetTempPath()) ("wat-gc-$id.txt")
try {
    $exe=(Resolve-Path -LiteralPath (Join-Path $AppDirectory 'WinAutoTask.Service.exe')).Path
    $name='WinAutoTask.Sandbox.v1.'+[Security.Principal.WindowsIdentity]::GetCurrent().User.Value+$id
    $options=@{}
    if($TraceGc){
        $env:WAT_TEST_GC='1'
        $options.RedirectStandardOutput=$gcFile
        Write-Host "Sandbox test Gen0 MiB=$TestGen0MiB (0 uses runtime defaults)"
        Get-CimInstance Win32_Processor | Select-Object NumberOfLogicalProcessors,L3CacheSize | Format-Table
    }
    # Controlled comparison for the disposable child only. No system or service setting is changed.
    $env:DOTNET_GCgen0size=if($TestGen0MiB){([long]$TestGen0MiB*1MB).ToString('X')}else{$null}
    $proc=Start-Process -WindowStyle Hidden -FilePath $exe -ArgumentList '--sandbox' -PassThru @options
    $env:DOTNET_GCgen0size=$previousPolicy
    $env:WAT_TEST_GC=$previousGc
    # Exercise the current desktop schema, including history pagination and storage size.
    $data=[Text.Encoding]::UTF8.GetBytes('{"Op":"Read","Version":29}')
    $frame=[byte[]]([BitConverter]::GetBytes($data.Length)+$data)
    $head=[byte[]]::new(4)
    if($Schedules -or $ObserveSeconds){
        # This is a unique, paused --sandbox instance. Never access the live control pipe.
        function Invoke-SandboxRequest([byte[]]$payload) {
            $pipe=[IO.Pipes.NamedPipeClientStream]::new('.',$name,[IO.Pipes.PipeDirection]::InOut)
            try{
                $pipe.Connect(5000)
                $pipe.Write([BitConverter]::GetBytes($payload.Length),0,4)
                $pipe.Write($payload,0,$payload.Length)
                $pipe.ReadExactly($head,0,4)
                $size=[BitConverter]::ToInt32($head,0)
                if($size -lt 1 -or $size -gt 1MB){throw 'Invalid sandbox response length'}
                $body=[byte[]]::new($size)
                $pipe.ReadExactly($body,0,$size)
                ConvertFrom-Json -InputObject ([Text.Encoding]::UTF8.GetString($body))
            }finally{$pipe.Dispose()}
        }
        $state=Invoke-SandboxRequest $data
        if(!$state.View.Demo -or !$state.View.Data.Paused -or $state.View.Data.Rules.Count){throw 'Expected a new and paused sandbox'}
        if ($state.View.HasMoreHistory -ne $false -or $null -eq $state.View.Storage) {throw 'Missing current snapshot fields'}
        $legacy=Invoke-SandboxRequest ([Text.Encoding]::UTF8.GetBytes('{"Op":"Read"}'))
        if (!$legacy.View.Demo -or $legacy.View.PSObject.Properties['HasMoreHistory'] -or
            $legacy.View.PSObject.Properties['Storage']) {throw 'Incompatible legacy snapshot'}
        Write-Host 'PASS current and legacy snapshot schemas'
    }
    if($Schedules){
        $rules=for($n=0;$n -lt $Schedules;$n++){
            @{ Name="Display $n"; Action=if($n){'MonitorOff'}else{'MonitorOn'}; Enabled=$true
               Time=([timespan]::FromMinutes(480+$n*5)).ToString('hh\:mm\:ss')
               Dates='2027-01-01,2027-12-25' }
        }
        $seed=@{Op='Save'; Version=$state.View.Data.Version; Rules=@($rules)}|ConvertTo-Json -Depth 5 -Compress
        $reply=Invoke-SandboxRequest ([Text.Encoding]::UTF8.GetBytes($seed))
        if($reply.Error){throw "Sandbox setup failed $($reply.Error)"}
        Write-Host "Paused sandbox schedules=$Schedules"
    }
    $sw=[Diagnostics.Stopwatch]::StartNew()
    $samples=@()
    for($i=1;$i -le $Requests;$i++){
        if ($proc.HasExited){throw "Sandbox exited early at $i"}
        if($i%40 -eq 0){
            $client=[IO.Pipes.NamedPipeClientStream]::new('.',$name,[IO.Pipes.PipeDirection]::InOut)
            try{$client.Connect(5000)}finally{$client.Dispose()}
        }
        $conn=[IO.Pipes.NamedPipeClientStream]::new('.',$name,[IO.Pipes.PipeDirection]::InOut)
        try{
            $conn.Connect(5000)
            $conn.Write($frame,0,$frame.Length)
            $conn.ReadExactly($head,0,4)
            $length=[BitConverter]::ToInt32($head,0)
            if($length -lt 1 -or $length -gt 1MB){throw 'Unexpected response length'}
            $buf=[byte[]]::new($length)
            $conn.ReadExactly($buf,0,$length)
            if($i -eq 1 -or $i%5000 -eq 0 -or $i -eq $Requests){
                $r=ConvertFrom-Json ([Text.Encoding]::UTF8.GetString($buf))
                if(!$r.View.Demo -or !$r.View.Data.Paused -or $r.Error -or $r.View.Data.Rules.Count -ne $Schedules -or
                    ($Schedules -gt 0 -and $r.View.Edits.Count -ne $Schedules)){throw 'Unexpected response'}
                $proc.Refresh()
                $samples+=[pscustomobject]@{Requests=$i;Seconds=[math]::Round($sw.Elapsed.TotalSeconds,2);Handles=$proc.HandleCount;Threads=$proc.Threads.Count;PrivateMiB=[math]::Round($proc.PrivateMemorySize64/1MB,2)}
            }
        }finally{$conn.Dispose()}
    }
    $samples | Format-Table -AutoSize
    if($ObserveSeconds){
        # Low-load sampling across the first scheduled backup. One status read
        # every six seconds keeps only this disposable service alive.
        $proc.Refresh()
        $cpu=$proc.TotalProcessorTime
        $sw.Restart()
        $idles=while($sw.Elapsed.TotalSeconds -lt $ObserveSeconds){
            $remaining=[int]($ObserveSeconds*1000 - $sw.ElapsedMilliseconds)
            if($proc.WaitForExit([math]::Clamp($remaining,1,6000))){throw 'Sandbox exited during observation'}
            $r=Invoke-SandboxRequest $data
            if(!$r.View.Demo -or !$r.View.Data.Paused -or $r.Error -or $r.View.Data.Rules.Count -ne $Schedules){
                throw 'Unexpected observation response'
            }
            $proc.Refresh()
            [pscustomobject]@{Elapsed=[math]::Round($sw.Elapsed.TotalSeconds,2)
                CpuMs=[math]::Round(($proc.TotalProcessorTime-$cpu).TotalMilliseconds,1)
                PrivateMiB=[math]::Round($proc.PrivateMemorySize64/1MB,2)
                WorkingSetMiB=[math]::Round($proc.WorkingSet64/1MB,2)
                Handles=$proc.HandleCount; Threads=$proc.Threads.Count
                Backups=$r.View.Diagnostics.Backups.Count}
        }
        $idles | Format-Table -AutoSize
        $utilization=100*$idles[-1].CpuMs/($sw.Elapsed.TotalMilliseconds*[Environment]::ProcessorCount)
        "Observed service CPU {0:N4}% across {1} logical CPUs" -f $utilization,[Environment]::ProcessorCount
        if($ObserveSeconds -ge 330 -and $idles[-1].Backups -ne 1){throw 'First automatic backup missing'}
        if($ObserveSeconds -ge 300 -and $utilization -gt $MaxIdleCpuPercent){
            throw "Sandbox low-load CPU exceeded $MaxIdleCpuPercent% over $ObserveSeconds seconds"
        }
    }
    if (!$proc.WaitForExit(20000) -or $proc.ExitCode -ne 0){throw 'Sandbox did not exit cleanly'}
    if($TraceGc){
        $lines=Get-Content -LiteralPath $gcFile
        if($lines.Count -lt 3){throw 'Missing sandbox GC telemetry'}
        $lines
    }
    if($samples.Count -ge 8){
        $baseline=$samples[[int]($samples.Count/2)]
        if($samples[-1].Handles-$baseline.Handles -gt 40 -or $samples[-1].Threads-$baseline.Threads -gt 12 -or $samples[-1].PrivateMiB-$baseline.PrivateMiB -gt 24){throw 'Unexpected resource growth after warm-up'}
    }
    "PASS $Requests reads plus $([math]::Floor($Requests/40)) disconnected clients"
}finally{
    $env:WAT_TEST_PROFILE=$previous
    $env:WAT_TEST_GC=$previousGc
    $env:DOTNET_GCgen0size=$previousPolicy
    if($proc){$proc.Dispose()}
    if($TraceGc -and (Test-Path -LiteralPath $gcFile)){Remove-Item -LiteralPath $gcFile}
}
