# Requires a disposable GitHub-hosted Windows VM. Never run on an end user's machine.
#Requires -RunAsAdministrator
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Release,[ValidateSet('Setup','Offline')][string]$First='Offline',
    [string]$Previous,[ValidateSet('0.2.0-beta.1','0.2.0-beta.2','0.2.0-beta.3','0.2.0-beta.4')][string]$PreviousVersion,
    [switch]$CompareStorage,[switch]$AutoUpgrade)
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
if($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted'){throw 'Disposable GitHub-hosted Windows runner required.'}
$folder=Join-Path $env:ProgramFiles WinAutoTask
$data=Join-Path $env:ProgramData 'WinAutoTask\Data'
if((Test-Path $folder) -or (Test-Path $data) -or (Get-Service -Name WinAutoTask -ErrorAction SilentlyContinue)){throw 'Expected clean VM'}
foreach($line in Get-Content -LiteralPath (Join-Path $Release 'SHA256SUMS')){
    $hash,$name=$line -split '  ',2
    if($name -notin 'WinAutoTask-Setup-x64.exe','WinAutoTask-Offline-x64.exe' -or
        (Get-FileHash -LiteralPath (Join-Path $Release $name)).Hash -ne $hash){throw 'Release file mismatch'}
}

# Real service IPC, synthetic fixture only. No Resume request is ever sent.
function Invoke-ScheduleRequest([hashtable]$Request) {
    $pipe=[IO.Pipes.NamedPipeClientStream]::new('.','WinAutoTask.Control.v1',
        [IO.Pipes.PipeAccessRights]::ReadWrite -bor [IO.Pipes.PipeAccessRights]::Synchronize,
        [IO.Pipes.PipeOptions]::Asynchronous,[Security.Principal.TokenImpersonationLevel]::Identification,
        [IO.HandleInheritability]::None)
    try {
        $pipe.Connect(7000)
        $requestBytes=[Text.Encoding]::UTF8.GetBytes(($Request|ConvertTo-Json -Depth 8 -Compress))
        $pipe.Write([BitConverter]::GetBytes($requestBytes.Length),0,4)
        $pipe.Write($requestBytes,0,$requestBytes.Length)
        $length=[byte[]]::new(4)
        $pipe.ReadExactly($length,0,4)
        $size=[BitConverter]::ToInt32($length,0)
        if($size -lt 1 -or $size -gt 1MB){throw 'Invalid response size'}
        $body=[byte[]]::new($size)
        $pipe.ReadExactly($body,0,$size)
        $result=[Text.Encoding]::UTF8.GetString($body)|ConvertFrom-Json
        if($result.Error){throw "IPC $($Request.Op) failed: $($result.Error)"}
        return $result
    }finally{$pipe.Dispose()}
}
$fixtureId=[guid]::NewGuid().ToString()
function Confirm-Fixture {
    $state=(Invoke-ScheduleRequest @{Op='Read'}).View.Data
    if(!$state.Paused -or $null -ne $state.Until -or $state.Rules.Count -ne 1 -or
       $state.Rules[0].Id -ne $fixtureId -or $state.Rules[0].Name -ne 'Upgrade fixture' -or
       $state.Rules[0].Enabled -or $state.Rules[0].Action -ne 'Notice' -or
       $state.Rules[0].Value -ne 'Synthetic' -or $state.Settings.StartWait -ne 17 -or
       !$state.Settings.DoubleClick -or !$state.Settings.EarlyNotice -or $state.Settings.IgnoreKana){
        throw 'Upgrade lost schedules, settings or pause state'
    }
    Write-Host 'PASS preserved schedule ID, action, settings, disabled state and indefinite pause'
}
function New-Fixture {
    $state=(Invoke-ScheduleRequest @{Op='Read'}).View.Data
    if(!$state.Paused -or $state.Rules.Count -ne 0){throw 'Expected clean paused state'}
    $null=Invoke-ScheduleRequest @{Op='Save';Version=$state.Version;
        Settings=@{StartWait=17;DoubleClick=$true;EarlyNotice=$true;IgnoreKana=$false}
        Rules=@(@{Id=$fixtureId;Name='Upgrade fixture';Action='Notice';Enabled=$false;Value='Synthetic'})}
    Confirm-Fixture
}
function Invoke-InstallerCheck([string]$Flavor,[string]$Storage='lzx',[string]$Expected=$Storage) {
    $legacy=$Flavor -eq 'previous'
    $file=if($legacy){(Resolve-Path -LiteralPath $Previous).Path}
        else{(Resolve-Path -LiteralPath (Join-Path $Release "WinAutoTask-$Flavor-x64.exe")).Path}
    $version=if($legacy){$PreviousVersion}else{'0.2.0-beta.5'}
    if((Get-Item $file).VersionInfo.ProductVersion.Trim() -ne $version){throw "Wrong installer version, expected $version"}
    $log=Join-Path $env:RUNNER_TEMP "installer-$Flavor.log"
    Write-Host "Starting $Flavor installation"
    $options='/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP- /LOG="'+$log+'"'
    if(!$legacy -and $Flavor -eq 'Offline' -and $Storage -ne 'auto'){$options+=" /Storage=$Storage"}
    $p=Start-Process -FilePath $file -ArgumentList $options -WindowStyle Hidden -PassThru
    if(!$p.WaitForExit(150000) -or $p.ExitCode -ne 0) {
        if(Test-Path $log){Get-Content -LiteralPath $log -Tail 45}
        $setupLog=Join-Path $env:ProgramData 'WinAutoTask\setup.log'
        if(Test-Path $setupLog){Get-Content $setupLog -Tail 20}
        throw "Installer $Flavor failed $($p.ExitCode)"
    }
    (Get-Service -Name WinAutoTask).WaitForStatus('Running',[timespan]::FromSeconds(45))
    Start-Sleep -Seconds 4
    if(!(Test-Path (Join-Path $data 'paused')) -or !(Test-Path (Join-Path $data 'state.db'))){throw 'Missing paused state or database'}
    if((Get-ScheduledTask -TaskPath '\WinAutoTask\' -TaskName Agent).Settings.ExecutionTimeLimit -ne 'PT0S'){throw 'Agent runtime limit'}
    $health=Get-ScheduledTask -TaskPath '\WinAutoTask\' -TaskName Health
    if($health.State -notin 'Ready','Running'){throw "Unexpected health check state: $($health.State)"}
    if((Get-Item (Join-Path $folder 'WinAutoTask.Service.dll')).VersionInfo.ProductVersion.Split('+')[0].Trim() -ne $version){throw "Wrong installed version, expected $version"}
    if($legacy){Write-Host "PASS installed prior version $version";return}
    if($Flavor -eq 'Setup'){$Expected='shared'}
    Test-InstalledStorage $folder $Expected
    $status=& (Join-Path $folder 'WinAutoTask.Service.exe') --check
    if ($LASTEXITCODE -or $status -notmatch 'connected=true operator=True paused=True .*mode=Normal') {throw "Installed service IPC check failed: $status"}
    Write-Host "PASS $Flavor installed paused, service confirmed $status"
}
function Unregister-TestInstallation {
    $uninstall=Get-ChildItem -LiteralPath $folder -Filter 'unins*.exe' | Select-Object -First 1
    $p=Start-Process -FilePath $uninstall.FullName -ArgumentList '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART' -WindowStyle Hidden -PassThru
    if(!$p.WaitForExit(120000) -or $p.ExitCode -ne 0){throw "Uninstall failed $($p.ExitCode)"}
    Start-Sleep -Seconds 3
    if((Get-Service WinAutoTask -ErrorAction SilentlyContinue) -or (Test-Path (Join-Path $folder 'WinAutoTask.Service.exe')) -or !(Test-Path (Join-Path $data 'state.db'))){throw 'Uninstall did not preserve only data'}
}
. "$PSScriptRoot\Check-Storage.ps1"
if($CompareStorage){
    Invoke-StorageComparison
    Unregister-TestInstallation
    return
}
if ($Previous) {
    Invoke-InstallerCheck 'previous'
    New-Fixture
    if($AutoUpgrade){ Invoke-InstallerCheck 'Offline' 'auto' 'shared' }
    else{ Invoke-InstallerCheck $First }
    Confirm-Fixture
    Write-Output "PASS cross-version upgrade $PreviousVersion to beta.5 ($First)"
    Unregister-TestInstallation
    return
}
Invoke-InstallerCheck $First
New-Fixture
& "$PSScriptRoot\Check-OperatorSession.ps1"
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
Confirm-Fixture
if(!(Test-Path $sentinel)){throw 'Upgrade lost user data'}
Unregister-TestInstallation
Invoke-InstallerCheck $First
Confirm-Fixture
if(!(Test-Path $sentinel)){throw 'Reinstall lost user data'}
Unregister-TestInstallation
Write-Output 'PASS upgrade, preserved data, uninstall and reinstall'
