# Dot-sourced by Check-Installer.ps1. Changes to installed runtimes are confined to a dedicated disposable VM.
if($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or
   $env:RUNNER_OS -ne 'Windows'){throw 'Only disposable hosted Windows runners are supported'}

function Test-RuntimeInstallation {
    if(!$CheckRuntime -or $First -ne 'Setup' -or (Get-Service WinAutoTask -ErrorAction SilentlyContinue)){throw 'Expected a fresh VM'}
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
    } finally {
        foreach($path in $moved.Keys){
            # A new installation may have populated that version itself. Never overwrite it.
            if(!(Test-Path -LiteralPath (Join-Path $desktopRoot $moved[$path]))){
                Rename-Item -LiteralPath $path -NewName $moved[$path]
            }
        }
    }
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
