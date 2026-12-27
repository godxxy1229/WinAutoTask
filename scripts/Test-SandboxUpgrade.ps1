#Requires -Version 7.4
# Database compatibility only. No installer, installed service, live data, device
# or login session is used. Both versions are local builds of WinAutoTask.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PreviousApp,
    [string]$CurrentApp='artifacts\beta32\x64\Offline\app',
    [ValidateSet('0.2.0-beta.5','0.2.0-beta.8','0.2.0-beta.26','0.2.0-beta.29')][string]$PreviousVersion='0.2.0-beta.8'
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$profileId = [guid]::NewGuid()
. "$PSScriptRoot\ScheduleFixture.ps1" -Sandbox $profileId

function Invoke-TestEngine([string]$App,[string]$Version,[scriptblock]$Verify) {
    $exe = Get-Item -LiteralPath (Join-Path $App 'WinAutoTask.Service.exe')
    $dll = Get-Item -LiteralPath (Join-Path $App 'WinAutoTask.Service.dll')
    if ($dll.VersionInfo.ProductVersion.Split('+')[0] -ne $Version) { throw "Expected $Version" }
    $process = Start-Process -FilePath $exe.FullName -ArgumentList '--sandbox' -WindowStyle Hidden -PassThru -Environment @{
        WAT_TEST_PROFILE=$profileId.ToString('N')
        TEMP=$tempRoot.FullName
        TMP=$tempRoot.FullName
    }
    try {
        $view = (Invoke-ScheduleRequest @{Op='Read'}).View
        if (!$view.Demo -or !$view.CanEdit -or !$view.Data.Paused -or $null -ne $view.Data.Until) {
            throw 'Expected isolated, paused, editable demo engine'
        }
        & $Verify
    } finally {
        try {
            if (!$process.WaitForExit(25000) -or $process.ExitCode) { throw "Sandbox $Version did not exit cleanly" }
        } finally { $process.Dispose() }
    }
}
function Restore-TestSnapshot {
    $snapshot = (Invoke-ScheduleRequest @{Op='Read'}).View
    if ($snapshot.Diagnostics.Backups.Count -ne 1) { throw 'Expected exactly one backup' }
    $null = Invoke-ScheduleRequest @{Op='Restore'; Version=$snapshot.Data.Version; BackupName=$snapshot.Diagnostics.Backups[0]}
    Confirm-Fixture
    $restored = (Invoke-ScheduleRequest @{Op='Read'}).View.Data
    # The wire format omits default values so earlier settings remain readable.
    if (($restored.PSObject.Properties['RecoverMonitor'] -and $restored.RecoverMonitor) -or
        $restored.Rules[0].PSObject.Properties['Dates']) { throw 'Restore retained newer options' }
}

$artifacts = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\artifacts')).Path
$name = 'upgrade-test-' + $profileId.ToString('N')
$tempRoot = New-Item -ItemType Directory -Path (Join-Path $artifacts $name)
try {
    Invoke-TestEngine $PreviousApp $PreviousVersion {
        New-Fixture
        $null = Invoke-ScheduleRequest @{Op='Backup'}
    }
    Invoke-TestEngine $CurrentApp '0.2.0-beta.32' {
        Confirm-Fixture
        Restore-TestSnapshot
        Write-Output "PASS $PreviousVersion profile opened and snapshot restored on beta.32"
        Test-OperationsFixture -Create
    }
    Invoke-TestEngine $CurrentApp '0.2.0-beta.32' {
        Test-OperationsFixture
        Restore-TestSnapshot
        Write-Output 'PASS beta.32 restart, migration and pre-replacement restore'
    }
} finally {
    $path = (Resolve-Path -LiteralPath $tempRoot.FullName).Path
    if ([IO.Path]::GetDirectoryName($path) -eq $artifacts -and [IO.Path]::GetFileName($path) -eq $name -and
        !(Get-Item -LiteralPath $path).Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) {
        Remove-Item -LiteralPath $path -Recurse -Force
    }
}
