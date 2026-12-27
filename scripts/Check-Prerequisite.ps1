# Dot-sourced by Check-Installer.ps1. Changes to installed runtimes are confined to a dedicated disposable VM.
if($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or
   $env:RUNNER_OS -ne 'Windows'){throw 'Only disposable hosted Windows runners are supported'}

function Confirm-PrivateRuntime {
    $service=Get-CimInstance Win32_Service -Filter "Name='WinAutoTask'"
    if($service.State -ne 'Running' -or !$service.ProcessId){throw 'Service not running'}
    $engine=Get-Process -Id $service.ProcessId
    try {
        $clr=@($engine.Modules | Where-Object ModuleName -eq 'coreclr.dll')
        if($clr.Count -ne 1 -or $clr[0].FileName -ne (Join-Path $folder 'coreclr.dll')){
            throw 'Service is not running the installed private runtime'
        }
    } finally { $engine.Dispose() }
    Test-InstalledStorage $folder 'lzx'
    Confirm-Fixture
}

function Test-RuntimeInstallation {
    if($CheckRuntime -eq $CheckPrivateRuntime -or $CheckRuntime -ne ($First -eq 'Setup') -or
       (Get-Service WinAutoTask -ErrorAction SilentlyContinue)){throw 'Expected a fresh VM and one matching runtime test'}
    $desktopRoot=Join-Path $env:ProgramFiles 'dotnet\shared\Microsoft.WindowsDesktop.App'
    $moved=@{}
    try {
        # Leave Core and the SDK in place so the runner can finish. Remove Desktop 10 from discovery only.
        foreach($dir in (Get-ChildItem -LiteralPath $desktopRoot -Directory -Filter '10.0.*' -ErrorAction SilentlyContinue)){
            if($dir.Parent.FullName -ne $desktopRoot -or $dir.Name -notmatch '^10\.0\.\d+$' -or
                ($dir.Attributes -band [IO.FileAttributes]::ReparsePoint)){throw 'Unexpected Desktop runtime path'}
            $tmp='wat-hidden-'+[guid]::NewGuid().ToString('N')
            Rename-Item -LiteralPath $dir.FullName -NewName $tmp
            $moved[(Join-Path $desktopRoot $tmp)]=$dir.Name
        }
        if($CheckPrivateRuntime){
            # Private files must work with Desktop 10 unavailable, and remain in use
            # across a cold service start after shared Desktop becomes available.
            Invoke-InstallerCheck 'Offline' 'auto' 'lzx'
            New-Fixture
            Confirm-PrivateRuntime
            Stop-Service WinAutoTask
            Write-Host "PASS $Arch Offline selected a private runtime with no shared Desktop 10"
        } else {
            Test-SharedRuntimeSetup $desktopRoot
        }
    } finally {
        foreach($path in $moved.Keys){
            # A new installation may have populated that version itself. Never overwrite it.
            if(!(Test-Path -LiteralPath (Join-Path $desktopRoot $moved[$path]))){
                Rename-Item -LiteralPath $path -NewName $moved[$path]
            }
        }
    }
    if($CheckPrivateRuntime){
        if(!$moved.Count -or !(Get-ChildItem -LiteralPath $desktopRoot -Directory -Filter '10.0.*')){
            throw 'Cannot verify a shared runtime change'
        }
        Start-Service WinAutoTask
        (Get-Service WinAutoTask).WaitForStatus('Running',[timespan]::FromSeconds(45))
        Confirm-PrivateRuntime
        Unregister-TestInstallation
        Write-Host "PASS $Arch private CLR and paused schedules retained after restoring Desktop 10 and restarting service"
    }
}

function Test-SharedRuntimeSetup([string]$desktopRoot) {
    Invoke-InstallerCheck 'Setup'
    $trace=Get-Content -LiteralPath (Join-Path $env:RUNNER_TEMP 'installer-Setup.log') -Raw
    if($trace -notmatch 'Runtime download approved' -or $trace -notmatch 'Runtime signature check result: 0' -or
       !(Get-ChildItem -LiteralPath $desktopRoot -Directory -Filter '10.0.*')){
        throw 'Missing approval, signature check, or installed .NET Desktop 10'
    }
    if($trace -match 'Attempting one repair'){
        if($trace -notmatch 'Runtime repair returned (0|1641|3010)\b' -or
           [regex]::Matches($trace,'Runtime signature check result: 0').Count -lt 2){
            throw 'Repair did not complete with a second verified signature'
        }
        Write-Host "PASS $Arch missing files restored by the verified runtime repair"
    }
    New-Fixture
    Confirm-Fixture
    Write-Host "PASS $Arch approved runtime download, signature, installation, detection and launch"
    Unregister-TestInstallation -WithoutRuntime
    Write-Host "PASS $Arch built-in removal without .NET, service and tasks removed, data retained"
}

# State and LastTaskResult come from separate scheduler reads. The task may
# complete between them. Read the result last and wait out SCHED_S_TASK_RUNNING
# even when the state already says Ready. Never start a second installer.
function Wait-BatchResult([string]$TaskName) {
    $elapsed=[Diagnostics.Stopwatch]::StartNew()
    while($elapsed.Elapsed -lt [TimeSpan]::FromMinutes(3)){
        Start-Sleep -Seconds 1
        if((Get-ScheduledTask -TaskName $TaskName).State -ne 'Ready'){continue}
        $info=Get-ScheduledTaskInfo -TaskName $TaskName
        if($info.LastRunTime.Year -lt 2020 -or $info.LastTaskResult -eq 0x41301){continue}
        return $info
    }
    throw 'Batch task timed out'
}

# S4U supplies a non-interactive batch token. It cannot use the operator pipe.
function Test-BatchReinstall {
    $user=[Security.Principal.WindowsIdentity]::GetCurrent().Name
    $task='WatBatchCheck-'+[guid]::NewGuid().ToString('N')
    $file=(Resolve-Path (Join-Path $Release "WinAutoTask-Setup-$Arch.exe")).Path
    $log=Join-Path $env:RUNNER_TEMP 'batch-setup.log'
    $action=New-ScheduledTaskAction -Execute $file -Argument ('/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP- /Operator=none /LOG="'+$log+'"')
    $account=New-ScheduledTaskPrincipal -UserId $user -LogonType S4U -RunLevel Highest
    $null=Register-ScheduledTask -TaskName $task -Action $action -Principal $account
    try {
        Start-ScheduledTask -TaskName $task
        $info=Wait-BatchResult $task
        if($info.LastTaskResult -ne 0 -or !(Test-Path -LiteralPath $log) -or
          !(Select-String -LiteralPath $log -Pattern 'Result: app=installed service=running automation=paused')){
            throw "Non-interactive install failed: $($info.LastTaskResult)"
        }
        if(!(Select-String -LiteralPath (Join-Path $env:ProgramData 'WinAutoTask\setup.log') -SimpleMatch 'Engine check passed: route=local-system')){
            throw 'Expected a successful local-system check'
        }
        if((Get-ScheduledTask -TaskPath '\WinAutoTask\'|Where-Object TaskName -like 'SetupCheck-*') -or
            (Get-ChildItem -LiteralPath (Join-Path $env:ProgramData 'WinAutoTask') -Filter 'setup-check-*.txt')){
            throw 'Temporary state probe left behind'
        }
        Write-Host "PASS $Arch batch reinstall, service running and paused, temporary probe removed"
    } catch {
        if(Test-Path -LiteralPath $log){Get-Content -LiteralPath $log -Tail 25}
        Get-Content -LiteralPath (Join-Path $env:ProgramData 'WinAutoTask\setup.log') -Tail 20
        throw
    } finally {
        Unregister-ScheduledTask -TaskName $task -Confirm:$false
    }
}
