# CI build dependency. Install Inno Setup for this user only after signature and hash verification.
$ErrorActionPreference='Stop'
$root=Join-Path $env:LOCALAPPDATA 'WinAutoTaskBuild'
New-Item -ItemType Directory -Path $root -Force | Out-Null
$binary=Join-Path $root 'innosetup-6.7.4.exe'
$compiler=Join-Path $root 'Inno6'
Invoke-WebRequest -Uri 'https://github.com/jrsoftware/issrc/releases/download/is-6_7_4/innosetup-6.7.4.exe' -OutFile $binary
if((Get-FileHash $binary).Hash -ne 'A549929319F9120716677C685535CA4671E4B937B5FDC87E2585F32D8EB30E8C' -or (Get-AuthenticodeSignature $binary).Status -ne 'Valid'){throw 'Compiler integrity check failed'}
$proc=Start-Process -WindowStyle Hidden -FilePath $binary -ArgumentList ('/CURRENTUSER /VERYSILENT /NORESTART /SUPPRESSMSGBOXES /NOICONS /TASKS="" /DIR="'+$compiler+'"') -Wait -PassThru
if($proc.ExitCode -ne 0 -or !(Test-Path -LiteralPath (Join-Path $compiler 'ISCC.exe'))){throw 'Compiler unavailable'}
