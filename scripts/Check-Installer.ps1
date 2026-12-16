# Requires a disposable GitHub-hosted Windows VM. Never run on an end user's machine.
#Requires -RunAsAdministrator
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Release,[ValidateSet('Setup','Offline')][string]$First='Offline')
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
if($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted'){throw 'Disposable GitHub-hosted Windows runner required.'}
$folder=Join-Path $env:ProgramFiles WinAutoTask
$data=Join-Path $env:ProgramData 'WinAutoTask\Data'
if((Test-Path $folder) -or (Test-Path $data) -or (Get-Service -Name WinAutoTask -ErrorAction SilentlyContinue)){throw 'Expected clean VM'}
function Invoke-InstallerCheck([string]$Flavor) {
    $file=(Resolve-Path -LiteralPath (Join-Path $Release "WinAutoTask-$Flavor-x64.exe")).Path
    $log=Join-Path $env:RUNNER_TEMP "installer-$Flavor.log"
    $p=Start-Process -FilePath $file -ArgumentList ('/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP- /LOG="'+$log+'"') -WindowStyle Hidden -PassThru -Wait
    if($p.ExitCode -ne 0) {
        Get-Content -LiteralPath $log -Tail 35
        $setupLog=Join-Path $env:ProgramData 'WinAutoTask\setup.log'
        if(Test-Path $setupLog){Get-Content $setupLog -Tail 20}
        throw "Installer $Flavor failed $($p.ExitCode)"
    }
    (Get-Service -Name WinAutoTask).WaitForStatus('Running',[timespan]::FromSeconds(45))
    Start-Sleep -Seconds 4
    if(!(Test-Path (Join-Path $data 'paused')) -or !(Test-Path (Join-Path $data 'state.db'))){throw 'Missing paused state or database'}
    if((Get-ScheduledTask -TaskPath '\WinAutoTask\' -TaskName Agent).Settings.ExecutionTimeLimit -ne 'PT0S'){throw 'Agent runtime limit'}
    Get-ScheduledTask -TaskPath '\WinAutoTask\' -TaskName Health | Select-Object TaskName,State
    Write-Host "PASS $Flavor installed paused"
}
function Unregister-TestInstallation {
    $uninstall=Get-ChildItem -LiteralPath $folder -Filter 'unins*.exe' | Select-Object -First 1
    $p=Start-Process -FilePath $uninstall.FullName -ArgumentList '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART' -WindowStyle Hidden -PassThru -Wait
    if($p.ExitCode -ne 0){throw "Uninstall failed $($p.ExitCode)"}
    Start-Sleep -Seconds 3
    if((Get-Service WinAutoTask -ErrorAction SilentlyContinue) -or (Test-Path (Join-Path $folder 'WinAutoTask.Service.exe')) -or !(Test-Path (Join-Path $data 'state.db'))){throw 'Uninstall did not preserve only data'}
}
Invoke-InstallerCheck $First
$svc=Get-CimInstance Win32_Service -Filter "Name='WinAutoTask'"
$p=Get-Process -Id $svc.ProcessId
if ($p.Path -ne (Join-Path $folder 'WinAutoTask.Service.exe')){throw 'Unexpected image'}
$p.Kill()
Start-Sleep -Seconds 12
$recovered=Get-CimInstance Win32_Service -Filter "Name='WinAutoTask'"
if($recovered.State -ne 'Running' -or $svc.ProcessId -eq $recovered.ProcessId){throw 'SCM recovery failed'}
Write-Host 'PASS abrupt service termination and recovery'
Stop-Service WinAutoTask
Start-ScheduledTask -TaskName Health -TaskPath '\WinAutoTask\'
Start-Sleep -Seconds 5
if((Get-Service WinAutoTask).Status -ne 'Stopped'){throw 'Intentional stop was overridden'}
Start-Service WinAutoTask
$sentinel=Join-Path $data 'preservation-test'
Set-Content -LiteralPath $sentinel -Value 'keep'
$second=if($First -eq 'Offline'){'Setup'}else{'Offline'}
Invoke-InstallerCheck $second
if(!(Test-Path $sentinel)){throw 'Upgrade lost user data'}
Unregister-TestInstallation
Invoke-InstallerCheck $First
if(!(Test-Path $sentinel)){throw 'Reinstall lost user data'}
Unregister-TestInstallation
Write-Output 'PASS upgrade, preserved data, uninstall and reinstall'
