# Requires a disposable GitHub-hosted Windows VM. Never run on an end user's machine.
#Requires -RunAsAdministrator
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Release,[ValidateSet('Setup','Offline')][string]$First='Offline',
    [string]$Previous,[ValidateSet('0.2.0-beta.1','0.2.0-beta.2','0.2.0-beta.3','0.2.0-beta.4','0.2.0-beta.5','0.2.0-beta.8','0.2.0-beta.11','0.2.0-beta.14','0.2.0-beta.17')][string]$PreviousVersion,
    [ValidateSet('x64','arm64')][string]$Arch='x64',
    [switch]$CompareStorage,[switch]$CheckRuntime,[switch]$AutoUpgrade,[switch]$PreviousRunning,
    # Passed to the previous Offline installer as /Storage, then confirmed on the installed files.
    [ValidateSet('lzx','xpress4k','none')][string]$PreviousStorage,
    # Upgrade without /Storage and expect the previous private runtime and mode to stay.
    [switch]$DefaultUpgrade)
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
if($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted'){throw 'Disposable GitHub-hosted Windows runner required.'}
if($DefaultUpgrade -and ($AutoUpgrade -or $First -ne 'Offline' -or !$Previous -or !$PreviousStorage)){throw 'DefaultUpgrade needs -First Offline, -Previous and -PreviousStorage, without -AutoUpgrade.'}
$folder=Join-Path $env:ProgramFiles WinAutoTask
$data=Join-Path $env:ProgramData 'WinAutoTask\Data'
if((Test-Path $folder) -or (Test-Path $data) -or (Get-Service -Name WinAutoTask -ErrorAction SilentlyContinue)){throw 'Expected clean VM'}
if ($env:RUNNER_ARCH -ne $Arch -or [Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString() -ne $Arch) {throw 'Expected native installer runner'}
$required=@("WinAutoTask-Setup-$Arch.exe","WinAutoTask-Offline-$Arch.exe")
foreach($line in Get-Content -LiteralPath (Join-Path $Release 'SHA256SUMS')){
    $hash,$name=$line -split '  ',2
    if($name -notin $required -or
        (Get-FileHash -LiteralPath (Join-Path $Release $name)).Hash -ne $hash){throw 'Release file mismatch'}
    $required=@($required | Where-Object {$_ -ne $name})
}
if($required.Count){throw 'Incomplete release manifest'}

. "$PSScriptRoot\ScheduleFixture.ps1" -Installed
function Invoke-InstallerCheck([string]$Flavor,[string]$Storage='lzx',[string]$Expected=$Storage) {
    $legacy=$Flavor -eq 'previous'
    $file=if($legacy){(Resolve-Path -LiteralPath $Previous).Path}
        else{(Resolve-Path -LiteralPath (Join-Path $Release "WinAutoTask-$Flavor-$Arch.exe")).Path}
    $version=if($legacy){$PreviousVersion}else{'0.2.0-beta.20'}
    if((Get-Item $file).VersionInfo.ProductVersion.Trim() -ne $version){throw "Wrong installer version, expected $version"}
    $log=Join-Path $env:RUNNER_TEMP "installer-$Flavor.log"
    Write-Host "Starting $Flavor installation"
    $options='/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP- /LOG="'+$log+'"'
    if($CheckRuntime -and $Flavor -eq 'Setup'){$options+=' /DownloadRuntime=yes'}
    # 'default' passes no option. Every other value is explicit, including auto.
    if(!$legacy -and $Flavor -eq 'Offline' -and $Storage -ne 'default'){$options+=" /Storage=$Storage"}
    if($legacy -and $PreviousStorage){$options+=" /Storage=$PreviousStorage"}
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
    if($legacy){
        if($PreviousStorage){Test-InstalledStorage $folder $PreviousStorage}
        Write-Host "PASS installed prior version $version"
        return
    }
    & "$PSScriptRoot\Check-Native.ps1" -Folder $folder -Arch $Arch
    if($Flavor -eq 'Setup'){$Expected='shared'}
    Test-InstalledStorage $folder $Expected
    $results=@(Select-String -LiteralPath $log -Pattern ' Result: app=.*')
    if($results.Count -ne 1 -or $results[0].Line -notmatch ' Result: app=installed service=running automation=paused before=[a-z]+ cause=none'){
        throw "Expected one installed and paused result: $(@($results|ForEach-Object {$_.Line}) -join ' | ')"
    }
    $status=& (Join-Path $folder 'WinAutoTask.Service.exe') --check
    if ($LASTEXITCODE -or $status -notmatch 'connected=true operator=True paused=True .*mode=Normal') {throw "Installed service IPC check failed: $status"}
    if ($status -notmatch 'build=\d+ sqlite=3\.\d+\.\d+'){throw "Missing native platform versions: $status"}
    Write-Host "PASS $Flavor installed paused, service confirmed $status"
}
function Unregister-TestInstallation([switch]$WithoutRuntime) {
    $uninstall=Get-ChildItem -LiteralPath $folder -Filter 'unins*.exe' | Select-Object -First 1
    $options='/VERYSILENT /SUPPRESSMSGBOXES /NORESTART'
    $extra=@{}
    if($WithoutRuntime){
        # Limit host discovery only for the uninstaller and its helper. Keep the live service and SDK intact.
        $empty=New-Item -Path (Join-Path $env:RUNNER_TEMP ('empty-'+[guid]::NewGuid().ToString('N'))) -ItemType Directory
        $extra.Environment=@{DOTNET_ROOT=$empty.FullName;DOTNET_ROOT_X64=$empty.FullName;DOTNET_ROOT_ARM64=$empty.FullName;DOTNET_DISABLE_GUI_ERRORS='1'}
        $trace=Join-Path $env:RUNNER_TEMP 'runtime-uninstall.log'
        $options+=' /LOG="'+$trace+'"'
    }
    $p=Start-Process -FilePath $uninstall.FullName -ArgumentList $options -WindowStyle Hidden -PassThru @extra
    if(!$p.WaitForExit(120000) -or $p.ExitCode -ne 0){throw "Uninstall failed $($p.ExitCode)"}
    if($WithoutRuntime -and (!(Select-String -LiteralPath $trace -SimpleMatch 'WinAutoTask built-in removal finished') -or
       !(Test-Path (Join-Path $data 'paused')) -or
       (Get-ScheduledTask | Where-Object TaskPath -eq '\WinAutoTask\'))){
        Get-Content -LiteralPath $trace -Tail 40
        throw 'Expected built-in removal with no scheduled tasks and paused data preserved'
    }
    Start-Sleep -Seconds 3
    if((Get-Service WinAutoTask -ErrorAction SilentlyContinue) -or (Test-Path (Join-Path $folder 'WinAutoTask.Service.exe')) -or !(Test-Path (Join-Path $data 'state.db'))){throw 'Uninstall did not preserve only data'}
}
. "$PSScriptRoot\Check-Storage.ps1"
function Get-TransitionSnapshot {
    $root=Join-Path $env:ProgramData 'WinAutoTask\Backup'
    $copies=@(Get-ChildItem -LiteralPath $root -Directory -Filter 'previous-*')
    if($copies.Count -ne 1 -or $copies[0].Name -notlike "previous-$PreviousVersion-*"){
        throw "Expected one rollback data copy for $PreviousVersion"
    }
    $saved=Join-Path $copies[0].FullName 'Data'
    if(!(Test-Path -LiteralPath (Join-Path $saved 'paused')) -or (Test-Path -LiteralPath (Join-Path $saved 'measure'))){
        throw 'The rollback data must open paused and exclude measurement logs'
    }
    $db=Get-Item -LiteralPath (Join-Path $saved 'state.db')
    if(!$db.Length){throw 'Rollback database is empty'}
    return $copies[0].Name + '/' + (Get-FileHash -LiteralPath $db.FullName).Hash
}
if($CheckRuntime){
    . "$PSScriptRoot\Check-Prerequisite.ps1"
    Test-RuntimeInstallation
    return
}
if($CompareStorage){
    Invoke-StorageComparison
    Unregister-TestInstallation
    return
}
if ($Previous) {
    Invoke-InstallerCheck 'previous'
    New-Fixture
    $prior = 'paused'
    if($PreviousVersion -eq '0.2.0-beta.17' -and $PreviousRunning){
        # A real active profile with only the disabled synthetic notification.
        $state=(Invoke-ScheduleRequest @{Op='Read'}).View.Data
        $null=Invoke-ScheduleRequest @{Op='Resume'; Version=$state.Version}
        if((Invoke-ScheduleRequest @{Op='Read'}).View.Data.Paused){throw 'Expected active previous version'}
        $prior='running'
    }
    if($DefaultUpgrade){ Invoke-InstallerCheck 'Offline' 'default' $PreviousStorage }
    elseif($AutoUpgrade){ Invoke-InstallerCheck 'Offline' 'auto' 'shared' }
    else{ Invoke-InstallerCheck $First }
    Confirm-Fixture
    if($PreviousVersion -eq '0.2.0-beta.17'){
        $view=(Invoke-ScheduleRequest @{Op='Read'}).View
        if($view.BeforeInstall -ne $prior){throw "Missing previous automation state: expected $prior"}
        Write-Host "PASS update summary $prior -> paused"
    }
    if($PreviousVersion -in '0.2.0-beta.14','0.2.0-beta.17' -and $First -eq 'Setup'){
        . "$PSScriptRoot\Check-Prerequisite.ps1"
        Test-BatchReinstall
        Confirm-Fixture
    }
    if($PreviousVersion -in '0.2.0-beta.11','0.2.0-beta.14','0.2.0-beta.17'){
        $original=Get-TransitionSnapshot
        Invoke-InstallerCheck $First
        Confirm-Fixture
        if((Get-TransitionSnapshot) -ne $original){throw 'Reinstall rotated the last compatible rollback copy'}
        Write-Host "PASS reinstall preserves a single unchanged $PreviousVersion rollback copy"
    }
    if($DefaultUpgrade){ Test-StoragePolicy $PreviousStorage }
    Test-OperationsFixture -Create
    Write-Output "PASS cross-version upgrade $PreviousVersion to beta.20 ($First)"
    Unregister-TestInstallation
    return
}
Invoke-InstallerCheck $First
New-Fixture
& "$PSScriptRoot\Check-OperatorSession.ps1"
Test-OperationsFixture -Create
$svc=Get-CimInstance Win32_Service -Filter "Name='WinAutoTask'"
$p=Get-Process -Id $svc.ProcessId
if ($p.Path -ne (Join-Path $folder 'WinAutoTask.Service.exe')){throw 'Unexpected image'}
$p.Kill()
Start-Sleep -Seconds 12
$recovered=Get-CimInstance Win32_Service -Filter "Name='WinAutoTask'"
if($recovered.State -ne 'Running' -or $svc.ProcessId -eq $recovered.ProcessId){throw 'SCM recovery failed'}
Write-Host 'PASS abrupt service termination and recovery'
Test-OperationsFixture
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
Test-OperationsFixture
if(!(Test-Path $sentinel)){throw 'Upgrade lost user data'}
Unregister-TestInstallation
Invoke-InstallerCheck $First
Confirm-Fixture
Test-OperationsFixture
if(!(Test-Path $sentinel)){throw 'Reinstall lost user data'}
if($First -eq 'Setup'){
    $check=& (Join-Path $folder 'WinAutoTask.Service.exe') --check --strict
    if($LASTEXITCODE -ne 4 -or $check -notmatch '^state=paused mode=Normal '){throw "Unexpected strict state: $check"}
    Write-Host "PASS planned pause reported, $check"
    & "$PSScriptRoot\Measure-Idle.ps1" -Minutes 3 -Restart -Smoke -Profile paused -Output (Join-Path $env:RUNNER_TEMP 'wat-idle')
    if($LASTEXITCODE){throw 'Idle measurement failed'}
    Confirm-Fixture
    Test-OperationsFixture
}
Unregister-TestInstallation
Write-Output 'PASS upgrade, preserved data, uninstall and reinstall'
