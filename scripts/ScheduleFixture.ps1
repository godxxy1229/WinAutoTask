# Shared by the isolated version migration test and the GitHub installer check.
# Only the installer check on a disposable runner may talk to an installed service.
# Synthetic schedules stay disabled. Only hosted installer tests exercise resume and timed pause.
[CmdletBinding(DefaultParameterSetName='Sandbox')]
param(
    [Parameter(Mandatory,ParameterSetName='Sandbox')][guid]$Sandbox,
    [Parameter(Mandatory,ParameterSetName='Installed')][switch]$Installed
)
if ($Installed -and $env:GITHUB_ACTIONS -eq 'true' -and $env:RUNNER_ENVIRONMENT -eq 'github-hosted') {
    $fixturePipe = 'WinAutoTask.Control.v1'
} elseif ($PSCmdlet.ParameterSetName -eq 'Sandbox' -and $Sandbox -ne [guid]::Empty) {
    $fixturePipe = 'WinAutoTask.Sandbox.v1.' + [Security.Principal.WindowsIdentity]::GetCurrent().User.Value + $Sandbox.ToString('N')
} else { throw 'Expected an isolated sandbox or a disposable GitHub Windows runner.' }

function Invoke-ScheduleRequest([hashtable]$Request) {
    if($Request.Op -in 'Resume','Pause'){
        if($fixturePipe -ne 'WinAutoTask.Control.v1' -or $env:GITHUB_ACTIONS -ne 'true' -or
           $env:RUNNER_ENVIRONMENT -ne 'github-hosted'){throw 'Hosted installer fixture only'}
        Confirm-Fixture
    } elseif($Request.Op -notin 'Read','Save','Backup','Settings','Replace','Restore'){throw 'Fixture operation not allowed'}
    $pipe=[IO.Pipes.NamedPipeClientStream]::new('.',$fixturePipe,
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
function Test-OperationsFixture([switch]$Create) {
    $view=(Invoke-ScheduleRequest @{Op='Read'}).View
    if(!$view.Data.Paused -or $null -ne $view.Data.Until){throw 'Expected an indefinite pause before fixture check'}
    if($Create){
        $rule=@{Id=$fixtureId;Name='Upgrade fixture';Action='Notice';Enabled=$false;Value='Synthetic'
            Dates='2027-01-01,2027-12-25'; SkipUntil='2028-01-01T00:00:00Z'}
        $null=Invoke-ScheduleRequest @{Op='Replace'; Version=$view.Data.Version; Rules=@($rule)}
        $version=(Invoke-ScheduleRequest @{Op='Read'}).View.Data.Version
        $null=Invoke-ScheduleRequest @{Op='Settings';Version=$version;RecoverMonitor=$true}
        $view=(Invoke-ScheduleRequest @{Op='Read'}).View
    }
    if(!$view.Data.Paused -or $null -ne $view.Data.Until -or !$view.Data.RecoverMonitor -or $view.Data.Rules.Count -ne 1 -or
        $view.Data.Rules[0].Id -ne $fixtureId -or $view.Data.Rules[0].Enabled -or
        $view.Data.Rules[0].Dates -ne '2027-01-01,2027-12-25' -or $null -eq $view.Data.Rules[0].SkipUntil -or
        $view.Edits.Count -lt 1 -or $view.Diagnostics.Backups.Count -ne 1){
        throw 'Lost pause, schedule dates, skip, local policy, edit record or backup'
    }
    Write-Host 'PASS verified replacement, one backup, calendar settings, opt-in and indefinite pause'
}
