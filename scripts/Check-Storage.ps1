# Included by Check-Installer.ps1 on a clean, disposable GitHub-hosted Windows VM.
if($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted'){throw 'Disposable GitHub-hosted Windows runner required.'}
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class InstalledStorage {
    [DllImport("wofutil.dll", CharSet=CharSet.Unicode, ExactSpelling=true)]
    static extern int WofIsExternalFile(string path, out int external, out uint provider, out ulong info, ref uint length);
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, ExactSpelling=true, SetLastError=true)]
    static extern uint GetCompressedFileSizeW(string path, out uint high);
    public static string Mode(string path) {
        uint n=8;
        int hr=WofIsExternalFile(path, out int external, out uint provider, out ulong info, ref n);
        if(hr<0) Marshal.ThrowExceptionForHR(hr);
        if(external==0) return "none";
        if(provider!=2 || n<4) throw new Exception("Unexpected WOF provider");
        return (uint)info switch { 0 => "xpress4k", 1 => "lzx", _ => "unknown" };
    }
    public static long Bytes(string path) {
        uint low=GetCompressedFileSizeW(path,out uint high);
        if(low==UInt32.MaxValue) throw new System.ComponentModel.Win32Exception();
        return ((long)high<<32)+low;
    }
}
'@

function Test-InstalledStorage([string]$Folder,[string]$Expected) {
    $core=Join-Path $Folder 'System.Private.CoreLib.dll'
    $bundled=Test-Path -LiteralPath (Join-Path $Folder 'coreclr.dll')
    if($bundled -ne ($Expected -ne 'shared')){throw "Expected $Expected, bundled=$bundled"}
    if($bundled){
        foreach($probe in $core,(Join-Path $Folder 'PresentationFramework.dll')){
            $mode=[InstalledStorage]::Mode($probe)
            if($mode -ne $Expected){throw "Expected $Expected, got $mode on $probe"}
        }
    }
    if([InstalledStorage]::Mode((Join-Path $data 'state.db')) -ne 'none'){throw 'Unexpected database compression'}
    Write-Host "PASS installed storage $Expected"
}

function Measure-InstalledStorage([string]$Mode) {
    $files=Get-ChildItem -LiteralPath $folder -Recurse -File
    $bytes=($files | ForEach-Object {[InstalledStorage]::Bytes($_.FullName)} | Measure-Object -Sum).Sum
    $svcTimes=@()
    $uiTimes=@()
    $uiCpu=@()
    $startupCpu=@()
    $service=Get-Service -Name WinAutoTask
    $exe=Join-Path $folder 'WinAutoTask.Desktop.exe'
    for($trial=0;$trial -lt 6;$trial++){
        $service.Stop()
        $service.WaitForStatus('Stopped',[timespan]::FromSeconds(30))
        $timer=[Diagnostics.Stopwatch]::StartNew()
        $service.Start()
        $view=(Invoke-ScheduleRequest @{Op='Read'}).View
        $ready=$timer.ElapsedMilliseconds
        if(!$view.Data.Paused -or $view.Diagnostics.Mode -ne 'Normal'){throw 'Invalid service response after restart'}
        $serviceId=(Get-CimInstance Win32_Service -Filter "Name='WinAutoTask'").ProcessId
        $p=Get-Process -Id $serviceId
        if($p.Path -ne (Join-Path $folder 'WinAutoTask.Service.exe')){throw 'Unexpected service instance'}
        if($trial){$svcTimes+=$ready; $startupCpu+=$p.TotalProcessorTime.TotalMilliseconds}
        $p.Dispose()
        $timer.Restart()
        $ui=Start-Process -FilePath $exe -ArgumentList '--live' -WindowStyle Hidden -PassThru
        try {
            if(!$ui.WaitForInputIdle(20000) -or $ui.HasExited){throw 'Desktop startup timeout'}
            if($trial){$uiTimes+=$timer.ElapsedMilliseconds; $uiCpu+=$ui.TotalProcessorTime.TotalMilliseconds}
            if(!$ui.CloseMainWindow() -or !$ui.WaitForExit(5000)){
                if(!$ui.HasExited){$ui.Kill();$ui.WaitForExit()}
            }
        }finally{$ui.Dispose()}
    }
    $service.Dispose()
    Start-Sleep -Seconds 4
    $p=Get-Process -Id $serviceId
    try{
        $cpu=$p.TotalProcessorTime.TotalMilliseconds
        $timer.Restart()
        Start-Sleep -Seconds 20
        $p.Refresh()
        $idleCpu=($p.TotalProcessorTime.TotalMilliseconds-$cpu)/$timer.Elapsed.TotalMilliseconds*100/[Environment]::ProcessorCount
        $private=$p.PrivateMemorySize64/1MB
        $ws=$p.WorkingSet64/1MB
        $cpu=$p.TotalProcessorTime.TotalMilliseconds
        $timer.Restart()
        for($j=0;$j -lt 1000;$j++){ $null=Invoke-ScheduleRequest @{Op='Read'} }
        $p.Refresh()
        if($p.HasExited){throw 'Unexpected service exit during measurement'}
        $loadCpu=$p.TotalProcessorTime.TotalMilliseconds-$cpu
        $loadPrivate=$p.PrivateMemorySize64/1MB
    }finally{$p.Dispose()}
    Confirm-Fixture
    [pscustomobject]@{
        Mode=$Mode;MiB=[math]::Round($bytes/1MB,2)
        ServiceMs=($svcTimes|Sort-Object)[2];DesktopIdleMs=($uiTimes|Sort-Object)[2]
        ServiceCpuMs=[math]::Round(($startupCpu|Sort-Object)[2],1)
        DesktopCpuMs=[math]::Round(($uiCpu|Sort-Object)[2],1)
        IdleCpuPct=[math]::Round($idleCpu,4)
        IdlePrivateMiB=[math]::Round($private,2);IdleWorkingSetMiB=[math]::Round($ws,2)
        ReadCpuMs=[math]::Round($loadCpu,1);ReadPrivateMiB=[math]::Round($loadPrivate,2)
        ServiceSamples=$svcTimes;DesktopSamples=$uiTimes
    }
}

# Same temporary setup helper and pending marker as a real upgrade.
function New-SetupStage {
    $stage=Join-Path $env:RUNNER_TEMP ('wat-rollback-'+[guid]::NewGuid().ToString('N'))
    $null=New-Item -ItemType Directory -Path $stage
    Get-ChildItem -LiteralPath $folder|ForEach-Object {
        if($_.Name -notlike 'unins*'){Copy-Item -LiteralPath $_.FullName -Destination $stage -Recurse}
    }
    $stage
}

function Invoke-TestSetupStep([string]$Stage,[string]$Step,[int]$Expected){
    $p=Start-Process -FilePath (Join-Path $Stage 'WinAutoTask.Setup.exe') -WorkingDirectory $Stage -ArgumentList $Step -PassThru -WindowStyle Hidden
    try{
        if(!$p.WaitForExit(120000) -or $p.ExitCode -ne $Expected){
            Get-Content -LiteralPath (Join-Path $env:ProgramData 'WinAutoTask\setup.log') -Tail 10 | Out-Host
            throw "Unexpected result for $Step ($($p.ExitCode))"
        }
    }finally{$p.Dispose()}
}

function Get-SetupResults {
    @(Get-ChildItem -LiteralPath (Join-Path $env:ProgramData 'WinAutoTask') -Filter 'setup.log*' -File |
        Sort-Object LastWriteTimeUtc | Select-String -Pattern ' Result: app=.*' | ForEach-Object {$_.Matches[0].Value.Trim()})
}

# Runs one step and requires exactly one new result line that matches.
function Confirm-SetupResult([string]$Pattern,[scriptblock]$Step){
    $before=@(Get-SetupResults).Count
    & $Step
    $added=@(Get-SetupResults | Select-Object -Skip $before)
    if($added.Count -ne 1 -or $added[0] -notmatch $Pattern){throw "Expected one result like $Pattern, got: $($added -join ' | ')"}
    Write-Host "PASS $($added[0])"
}

function Test-StorageRollback {
    if($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted'){throw 'Hosted test VM only'}
    function Read-TestRecoveryPolicy {
        foreach($query in 'qfailure','qfailureflag'){
            sc.exe $query WinAutoTask
            if($LASTEXITCODE){throw "Could not verify $query"}
        }
    }
    $policy=(Read-TestRecoveryPolicy) -join "`n"
    # Damage only a synthetic staging fixture on this disposable VM.
    $stage=New-SetupStage
    Invoke-TestSetupStep $stage 'prepare --no-operator' 0
    try {
        Set-Content -LiteralPath (Join-Path $stage 'fixture.txt') -Value 'original'
        Get-ChildItem -LiteralPath $stage|ForEach-Object { Copy-Item -LiteralPath $_.FullName -Destination $folder -Recurse }
        Set-Content -LiteralPath (Join-Path $folder 'fixture.txt') -Value 'damaged'
        Invoke-TestSetupStep $stage 'compact lzx' 3
        if(!(Select-String -Path (Join-Path $env:ProgramData 'WinAutoTask\setup.log') -SimpleMatch 'differs from the installer: fixture.txt' -Quiet)){
            throw 'Expected an integrity check failure'
        }
    }finally{
        Confirm-SetupResult '^Result: app=restored service=(running|starting) automation=paused before=paused cause=file-mismatch$' {
            Invoke-TestSetupStep $stage 'rollback' 0
        }
    }
    (Get-Service WinAutoTask).WaitForStatus('Running',[TimeSpan]::FromSeconds(30))
    if(Test-Path -LiteralPath (Join-Path $folder 'fixture.txt')){throw 'Rollback left staged content'}
    Test-InstalledStorage $folder 'lzx'
    Confirm-Fixture
    $restored=Get-CimInstance Win32_Service -Filter "Name='WinAutoTask'"
    if($restored.StartMode -ne 'Auto' -or ((Read-TestRecoveryPolicy) -join "`n") -ne $policy){
        throw 'Standalone rollback changed recovery settings'
    }
    $process=Get-Process -Id $restored.ProcessId
    if($process.Path -ne (Join-Path $folder 'WinAutoTask.Service.exe')){throw 'Unexpected service path after rollback'}
    $process.Kill()
    $process.Dispose()
    $watch=[Diagnostics.Stopwatch]::StartNew()
    do {
        Start-Sleep -Seconds 2
        $active=Get-CimInstance Win32_Service -Filter "Name='WinAutoTask'"
    } until(($active.ProcessId -ne $restored.ProcessId -and $active.State -eq 'Running') -or $watch.Elapsed.TotalSeconds -gt 45)
    if($active.State -ne 'Running' -or $active.ProcessId -eq $restored.ProcessId){throw 'Standalone rollback lost crash recovery'}
    Confirm-Fixture
    Write-Host 'PASS standalone rollback restored startup, recovery actions and actual SCM restart'
    Write-Host 'PASS detected damaged payload and restored compressed service, settings, rules and pause'
}

# Unattended failure before any file is replaced. The lock is held on a document, which
# Restart Manager does not inspect, and closing applications is disabled as well.
function Test-BlockedUpgrade([string]$Expected,[IO.FileShare]$Share = [IO.FileShare]::None) {
    $log=Join-Path $env:RUNNER_TEMP 'installer-blocked.log'
    $backups=Join-Path $env:ProgramData 'WinAutoTask\Backup'
    $count=@(Get-ChildItem -LiteralPath $backups -Directory).Count
    $held=[IO.File]::Open((Join-Path $folder 'README.md'),[IO.FileMode]::Open,[IO.FileAccess]::Read,$Share)
    try {
        Confirm-SetupResult '^Result: app=unchanged service=(running|starting) automation=paused before=paused cause=file-locked$' {
            $p=Start-Process -FilePath (Join-Path $Release "WinAutoTask-Offline-$Arch.exe") -WindowStyle Hidden -PassThru -ArgumentList (
                '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /NOCLOSEAPPLICATIONS /SP- /LOG="'+$log+'"')
            try{
                # 7 is Inno Setup's code for a failed preparation step.
                if(!$p.WaitForExit(150000) -or $p.ExitCode -ne 7){throw "Expected exit code 7, got $($p.ExitCode)"}
            }finally{$p.Dispose()}
        }
    }finally{$held.Dispose()}
    if(@(Select-String -LiteralPath $log -Pattern ' Result: app=').Count -ne 1){throw 'Installer log lacks a single result'}
    if(@(Get-ChildItem -LiteralPath $backups -Directory).Count -ne $count -or (Test-Path (Join-Path $backups 'pending'))){throw 'Failed preparation left a partial backup'}
    (Get-Service WinAutoTask).WaitForStatus('Running',[TimeSpan]::FromSeconds(30))
    Test-InstalledStorage $folder $Expected
    Confirm-Fixture
    Write-Host 'PASS blocked unattended upgrade kept the previous version, paused, with its cause'
}

# Leaves the machine as a power loss after the backup would, then runs the real installer.
function Test-InterruptedUpgrade([string]$Expected) {
    $stage=New-SetupStage
    Invoke-TestSetupStep $stage 'prepare --no-operator' 0
    if(!(Test-Path (Join-Path $env:ProgramData 'WinAutoTask\Backup\pending')) -or
        (Test-Path (Join-Path $folder 'WinAutoTask.Service.exe')) -or !(Test-Path (Join-Path $data 'paused'))){throw 'Expected a paused, unfinished upgrade'}
    $before=Get-CimInstance Win32_Service -Filter "Name='WinAutoTask'"
    if($before.State -ne 'Stopped' -or $before.StartMode -ne 'Disabled'){
        throw 'Service could restart during file replacement'
    }
    Invoke-InstallerCheck 'Offline' 'default' $Expected
    $after=Get-CimInstance Win32_Service -Filter "Name='WinAutoTask'"
    if($after.State -ne 'Running' -or $after.StartMode -ne 'Auto'){throw 'Service start policy lost on rollback'}
    Write-Host 'PASS service disabled during interrupted upgrade and automatic again after recovery'
    if(Test-Path (Join-Path $env:ProgramData 'WinAutoTask\Backup\pending')){throw 'Recovered upgrade is still pending'}
    Confirm-Fixture
    Write-Host "PASS interrupted upgrade recovered, stayed paused and kept $Expected"
}

# Starts from an upgrade that already kept $Kept without a /Storage option.
function Test-StoragePolicy([string]$Kept) {
    Test-BlockedUpgrade $Kept
    Test-BlockedUpgrade $Kept ([IO.FileShare]::Read)
    # The sole synthetic rule is disabled. Check a cancellation from a running
    # profile, then an interrupted upgrade that began with a timed pause.
    $stage=New-SetupStage
    $state=(Invoke-ScheduleRequest @{Op='Read'}).View.Data
    $null=Invoke-ScheduleRequest @{Op='Resume';Version=$state.Version}
    if((Invoke-ScheduleRequest @{Op='Read'}).View.Data.Paused){throw 'Expected synthetic profile to be running'}
    Invoke-TestSetupStep $stage 'prepare --no-operator' 0
    Confirm-SetupResult '^Result: app=restored service=(running|starting) automation=paused before=running cause=stopped$' {
        Invoke-TestSetupStep $stage 'rollback' 0
    }
    Confirm-Fixture
    $state=(Invoke-ScheduleRequest @{Op='Read'}).View.Data
    $null=Invoke-ScheduleRequest @{Op='Pause';Version=$state.Version;Until=[DateTimeOffset]::UtcNow.AddHours(1).ToString('o')}
    if(!(Invoke-ScheduleRequest @{Op='Read'}).View.Data.Until){throw 'Missing timed pause'}
    Test-InterruptedUpgrade $Kept
    Invoke-InstallerCheck 'Offline' 'auto' 'shared'
    Confirm-Fixture
    Invoke-InstallerCheck 'Offline' 'default' 'shared'
    Confirm-Fixture
    Write-Host 'PASS explicit automatic selection is respected and a shared installation stays shared'
}

function Test-DeclinedRuntimeDownload {
    $log=Join-Path $env:RUNNER_TEMP 'installer-runtime-declined.log'
    $exe=Join-Path $Release "WinAutoTask-Setup-$Arch.exe"
    $before=Get-CimInstance Win32_Service -Filter "Name='WinAutoTask'"
    $p=Start-Process -FilePath $exe -ArgumentList (
        '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /NOCLOSEAPPLICATIONS /SP- /LOG="'+$log+'"') -WindowStyle Hidden -PassThru
    try {
        if(!$p.WaitForExit(90000) -or $p.ExitCode -ne 7){throw 'Expected prerequisite refusal during preparation'}
    } finally {$p.Dispose()}
    $trace=Get-Content -LiteralPath $log -Raw
    if($trace -notmatch 'Runtime download not approved' -or $trace -match 'Runtime download approved'){
        throw 'Unattended Setup must decline a missing runtime unless expressly allowed'
    }
    $after=Get-CimInstance Win32_Service -Filter "Name='WinAutoTask'"
    if($before.ProcessId -ne $after.ProcessId -or $after.State -ne 'Running' -or
        !(Test-Path -LiteralPath (Join-Path $data 'paused'))){throw 'Declining the runtime disturbed the existing installation'}
    Confirm-Fixture
    Write-Host 'PASS shared Desktop 10 absent, unapproved download declined, existing process and schedules preserved'
}

function Invoke-StorageComparison {
    if($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted'){throw 'Hosted test VM only'}
    Invoke-InstallerCheck 'Offline' 'auto' 'shared'
    New-Fixture
    # Exercise real detection with Desktop 10 temporarily absent. Restore the
    # original directory names even if setup fails. Do not touch other frameworks.
    $desktopRoot=Join-Path $env:ProgramFiles 'dotnet\shared\Microsoft.WindowsDesktop.App'
    $moved=@{}
    try {
        foreach($dir in (Get-ChildItem -LiteralPath $desktopRoot -Directory -Filter '10.0.*')){
            if($dir.Parent.FullName -ne $desktopRoot -or $dir.Name -notmatch '^10\.0\.\d+$' -or
                ($dir.Attributes -band [IO.FileAttributes]::ReparsePoint)){throw 'Unexpected desktop runtime path'}
            $tmp='wat-ci-'+[guid]::NewGuid().ToString('N')
            Rename-Item -LiteralPath $dir.FullName -NewName $tmp -ErrorAction Stop
            $moved[(Join-Path $desktopRoot $tmp)]=$dir.Name
        }
        if(!$moved.Count){throw 'Desktop 10 unavailable for the auto-selection test'}
        Test-DeclinedRuntimeDownload
        Invoke-InstallerCheck 'Offline' 'auto' 'lzx'
        Confirm-Fixture
    } finally {
        foreach($path in $moved.Keys){Rename-Item -LiteralPath $path -NewName $moved[$path] -ErrorAction Stop}
    }
    Test-StorageRollback
    $rows=[Collections.Generic.List[object]]::new()
    foreach($mode in 'none','lzx','xpress4k'){
        Invoke-InstallerCheck 'Offline' $mode
        Confirm-Fixture
        $row=Measure-InstalledStorage $mode
        Write-Host ('STORAGE '+($row|ConvertTo-Json -Compress))
        $rows.Add($row)
        Invoke-InstallerCheck 'Offline' 'default' $mode
        Confirm-Fixture
    }
    if($rows[1].MiB -ge $rows[2].MiB -or $rows[2].MiB -ge $rows[0].MiB){throw 'Unexpected disk size order'}
    $rows|ConvertTo-Json -Depth 4|Set-Content -LiteralPath 'storage-results.json' -Encoding utf8
    Invoke-InstallerCheck 'Offline' 'auto' 'shared'
    Confirm-Fixture
}
