[CmdletBinding()]
param([string]$Compiler = (Join-Path $env:LOCALAPPDATA 'WinAutoTaskBuild\Inno6\ISCC.exe'))
$ErrorActionPreference = 'Stop'
# Compile the actual fallback wait loop with a fake clock, SCM and process list.
# No external declarations, payload, elevation, service access or installation.
$root = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$source = Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $root 'installer/WinAutoTask.iss')
function Select-RemovalCode([string]$Start, [string]$End) {
    $a = $source.IndexOf($Start, [StringComparison]::Ordinal)
    $b = $source.IndexOf($End, $a, [StringComparison]::Ordinal)
    $source.Substring($a, $b - $a)
}
$fixture = @'
[Setup]
AppName=Removal wait checks
AppVersion=1
PrivilegesRequired=lowest
CreateAppDir=no
Uninstallable=no
CloseApplications=no
RestartApplications=no
[Code]
type TServiceState = record
  CurrentState, ProcessId: DWORD;
end;
var
  Elapsed, GoneAt, Requests: Integer;
  MissingSelf: Boolean;

function StopTicks: Int64;
begin Result := Elapsed; end;
procedure Advance(Ms: Integer);
begin Elapsed := Elapsed + Ms; end;
function ServiceState(Service: UINT_PTR): TServiceState;
begin
  Result.ProcessId := 0;
  if Elapsed = 0 then Result.CurrentState := 2
  else if Requests > 0 then Result.CurrentState := 1
  else begin Result.CurrentState := 4; Result.ProcessId := 65578; end;
end;
function ControlService(Service: UINT_PTR; Control: DWORD; var State: TServiceState): BOOL;
begin
  Requests := Requests + 1;
  Advance(87000);
  Result := True;
end;
function OpenProcess(Access: DWORD; Inherit: BOOL; Id: DWORD): UINT_PTR;
begin
  if (Access <> $100000) or (Id <> 65578) then RaiseException('unexpected process request');
  Result := 0;
end;
function RemovalProcessId: DWORD;
begin Result := 17; end;
function EnumProcessIds(var Buffer: String; Size: DWORD; var Written: DWORD): BOOL;
begin
  Result := True;
  if Size = 8192 then begin Written := Size; Exit; end;
  if MissingSelf then Buffer[1] := #18 else Buffer[1] := #17;
  Buffer[2] := #0;
  Buffer[3] := #42;
  Buffer[4] := #1;
  if Elapsed < GoneAt then Written := 8 else Written := 4;
end;
function WaitForSingleObject(Handle: UINT_PTR; Ms: DWORD): DWORD;
begin Result := 258; end;
procedure CloseHandle(Handle: UINT_PTR);
begin RaiseException('no handle'); end;
'@
$fixture += [Environment]::NewLine + (Select-RemovalCode 'function HelperNeedsRuntime(' 'function ProgramPath(')
$fixture += (Select-RemovalCode 'function ServiceProcessPresent(' 'procedure ChangeOwnService(').Replace('DLLGetLastError', '5').Replace('Sleep(', 'Advance(')
$fixture += @'
procedure Check(ExitAt, Expected: Integer; Incomplete, Failure: Boolean);
var Failed: Boolean;
begin
  Elapsed := 0;
  Requests := 0;
  GoneAt := ExitAt;
  MissingSelf := Incomplete;
  Failed := False;
  try StopRunningService(1); except Failed := True; end;
  if (Failed <> Failure) or (Elapsed <> Expected) or (Requests <> 1) then
    RaiseException('Incorrect exit check at ' + IntToStr(Elapsed));
end;
function InitializeSetup: Boolean;
begin
  Result := False;
  if not HelperNeedsRuntime(-2147450749) or HelperNeedsRuntime(5) then RaiseException('runtime gate');
  Check(88750, 88750, False, False);
  Check(90500, 90000, False, True);
  Check(87500, 87500, True, True);
  Log('PASS removal wait');
end;
'@
$out = Join-Path $root ('artifacts/removal-check-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $out | Out-Null
$scriptPath = Join-Path $out 'removal.iss'
Set-Content -LiteralPath $scriptPath -Encoding utf8BOM -Value $fixture
& $Compiler '/Q' "/O$out" '/Fremoval' $scriptPath
if ($LASTEXITCODE) { throw 'Removal fixture compilation failed' }
$log = Join-Path $out 'removal.log'
$process = Start-Process -FilePath (Join-Path $out 'removal.exe') -WindowStyle Hidden -PassThru -ArgumentList @(
    '/VERYSILENT', '/SP-', '/SUPPRESSMSGBOXES', '/NORESTART', ('/LOG="' + $log + '"'))
try {
    if (!$process.WaitForExit(30000)) { $process.Kill(); throw 'Removal fixture timed out' }
    if (!(Select-String -LiteralPath $log -SimpleMatch 'PASS removal wait' -Quiet)) { throw "Removal check failed. See $log" }
    Write-Output 'PASS removal wait'
} finally { $process.Dispose() }
