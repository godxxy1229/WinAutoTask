#Requires -RunAsAdministrator
# Only invoked after a disposable runner has passed the clean-install gate.
$ErrorActionPreference='Stop'
if($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted'){throw 'Hosted runner required.'}
$name='Wat'+[guid]::NewGuid().ToString('N').Substring(0,12)
$password=ConvertTo-SecureString ('Aa1!'+[guid]::NewGuid().ToString('N')) -AsPlainText -Force
$account=New-LocalUser -Name $name -Password $password
try {
    $group='WinAutoTask Operators'
    $users=Get-LocalGroup -SID 'S-1-5-32-545'
    if($account.SID -notin (Get-LocalGroupMember -Group $users).SID){Add-LocalGroupMember -Group $users -Member $account}
    $root=New-Item -ItemType Directory -Path (Join-Path $env:ProgramFiles $name)
    $signals=New-Item -ItemType Directory -Path (Join-Path $root.FullName 'signals')
    $acl=Get-Acl -LiteralPath $signals.FullName
    $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($account.SID,'Modify','ContainerInherit,ObjectInherit','None','Allow'))
    Set-Acl -LiteralPath $signals.FullName -AclObject $acl
    $probe=Join-Path $root.FullName 'probe.ps1'
    # Keep the same unprivileged process alive while the parent adds and removes
    # the direct membership. The user's logon token must stay unchanged.
    @'
$ErrorActionPreference='Stop'
try {
    $identity=[Security.Principal.WindowsIdentity]::GetCurrent()
    $principal=[Security.Principal.WindowsPrincipal]::new($identity)
    $group=[Security.Principal.NTAccount]::new($env:COMPUTERNAME,'WinAutoTask Operators').Translate([Security.Principal.SecurityIdentifier])
    if($principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)){throw 'Expected a standard user'}
    foreach($stage in 'before','granted','revoked'){
        $until=[DateTime]::UtcNow.AddSeconds(35)
        do{
            if($principal.IsInRole($group)){throw 'Unexpected group in old token'}
            $status=& "$env:ProgramFiles\WinAutoTask\WinAutoTask.Service.exe" --check
            $expected=($stage -eq 'granted')
            if(!$LASTEXITCODE -and $status -match "connected=true operator=$expected paused=True"){break}
            if([DateTime]::UtcNow -gt $until){throw "No transition at $stage, $status"}
            Start-Sleep -Milliseconds 350
        }while($true)
        Set-Content -LiteralPath (Join-Path $PSScriptRoot "signals\$stage") -Value $stage
    }
    exit 0
}catch{Set-Content -LiteralPath (Join-Path $PSScriptRoot 'signals\failed') -Value $_.Exception.Message;exit 1}
'@ | Set-Content -LiteralPath $probe -Encoding utf8
    $cred=[Management.Automation.PSCredential]::new("$env:COMPUTERNAME\$name",$password)
    $p=Start-Process -FilePath (Join-Path $PSHOME 'pwsh.exe') -ArgumentList ('-NoProfile -NonInteractive -File "'+$probe+'"') -WorkingDirectory $root.FullName -WindowStyle Hidden -Credential $cred -PassThru
    foreach($stage in 'before','granted','revoked'){
        $limit=[DateTime]::UtcNow.AddSeconds(55)
        while(!(Test-Path -LiteralPath (Join-Path $signals.FullName $stage))){
            if($p.HasExited -or [DateTime]::UtcNow -gt $limit){
                $failure=Join-Path $signals.FullName 'failed'
                if(Test-Path $failure){Write-Warning (Get-Content -LiteralPath $failure -Raw)}
                throw "Standard-user probe failed at $stage ($($p.ExitCode))"
            }
            Start-Sleep -Milliseconds 250
        }
        Write-Host "PASS same standard user session $stage"
        if($stage -eq 'before'){Add-LocalGroupMember -Group $group -Member $account}
        if($stage -eq 'granted'){Remove-LocalGroupMember -Group $group -Member $account}
    }
    if(!$p.WaitForExit(15000) -or $p.ExitCode -ne 0){throw 'Standard-user process failed'}
}finally{
    Remove-LocalUser -SID $account.SID
    $password.Dispose()
}
