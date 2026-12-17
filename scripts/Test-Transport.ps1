[CmdletBinding()]
param([Parameter(Mandatory)][string]$AppDirectory,[ValidateRange(1,1000000)][int]$Requests=100000,
    [ValidateRange(0,128)][int]$TestGen0MiB=0, [switch]$TraceGc)
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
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
    $data=[Text.Encoding]::UTF8.GetBytes('{"Op":"Read"}')
    $frame=[byte[]]([BitConverter]::GetBytes($data.Length)+$data)
    $head=[byte[]]::new(4)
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
            if($length -lt 1 -or $length -gt 32768){throw 'Unexpected response length'}
            $buf=[byte[]]::new($length)
            $conn.ReadExactly($buf,0,$length)
            if($i -eq 1 -or $i%5000 -eq 0 -or $i -eq $Requests){
                $r=ConvertFrom-Json ([Text.Encoding]::UTF8.GetString($buf))
                if(!$r.View.Demo -or !$r.View.Data.Paused -or $r.Error){throw 'Unexpected response'}
                $proc.Refresh()
                $samples+=[pscustomobject]@{Requests=$i;Seconds=[math]::Round($sw.Elapsed.TotalSeconds,2);Handles=$proc.HandleCount;Threads=$proc.Threads.Count;PrivateMiB=[math]::Round($proc.PrivateMemorySize64/1MB,2)}
            }
        }finally{$conn.Dispose()}
    }
    $samples | Format-Table -AutoSize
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
