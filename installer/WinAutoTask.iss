; WinAutoTask machine-wide installer (Inno Setup 6.4 or later).
; Compile with:
;   ISCC /DAppSource=<absolute app folder> /DOutputRoot=<absolute output folder> /DVariant=Lite|Offline
;        /DRuntimeUrl=<official .NET 10 Desktop Runtime x64 URL> /DRuntimeHash=<sha256> /DAppVersion=0.2.0-beta.2 WinAutoTask.iss
; RuntimeUrl and RuntimeHash are required only for the Lite variant.

#if Ver < EncodeVer(6, 4, 0)
  #error Inno Setup 6.4 or later is required.
#endif
#ifndef AppSource
  #error Define AppSource as the absolute folder that contains the published application.
#endif
#ifndef OutputRoot
  #error Define OutputRoot as the absolute installer output folder.
#endif
#ifndef Variant
  #define Variant "Lite"
#endif
#ifndef AppVersion
  #define AppVersion "0.2.0-beta.2"
#endif
#if Variant == "Lite"
  #ifndef RuntimeUrl
    #error The Lite variant requires RuntimeUrl.
  #endif
  #ifndef RuntimeHash
    #error The Lite variant requires RuntimeHash.
  #endif
  #if Len(RuntimeHash) != 64
    #error RuntimeHash must be a SHA-256 value with 64 hexadecimal characters.
  #endif
  #if Pos("https://", RuntimeUrl) != 1
    #error RuntimeUrl must use https.
  #endif
  #define OutputName "WinAutoTask-Setup-x64"
#elif Variant == "Offline"
  #define OutputName "WinAutoTask-Offline-x64"
#else
  #error Variant must be Lite or Offline.
#endif
#define RequiredFile(str Name) FileExists(AddBackslash(AppSource) + Name)
#if !RequiredFile("WinAutoTask.Setup.exe") || !RequiredFile("WinAutoTask.Service.exe") || !RequiredFile("WinAutoTask.Agent.exe") || !RequiredFile("WinAutoTask.Desktop.exe")
  #error AppSource must contain WinAutoTask.Setup.exe, WinAutoTask.Service.exe, WinAutoTask.Agent.exe and WinAutoTask.Desktop.exe.
#endif
#define LicensePath AddBackslash(SourcePath) + "..\LICENSE"
#if !FileExists(LicensePath)
  #error The repository LICENSE file is required.
#endif
#if !FileExists(CompilerPath + "Languages\Korean.isl")
  #error The compiler must include Languages\Korean.isl.
#endif
#define DashPos Pos("-", AppVersion)
#if DashPos > 0
  #define NumericVersion Copy(AppVersion, 1, DashPos - 1)
#else
  #define NumericVersion AppVersion
#endif

[Setup]
AppId={{21742378-825D-41F1-BAB4-B2B24F490D83}
AppName=WinAutoTask
AppVersion={#AppVersion}
AppVerName=WinAutoTask {#AppVersion}
AppPublisher=WinAutoTask contributors
VersionInfoVersion={#NumericVersion}
VersionInfoProductTextVersion={#AppVersion}
VersionInfoDescription=WinAutoTask Setup
DefaultDirName={commonpf64}\WinAutoTask
DisableDirPage=yes
UsePreviousAppDir=no
DisableProgramGroupPage=yes
AlwaysShowDirOnReadyPage=yes
ArchitecturesAllowed=x64os
ArchitecturesInstallIn64BitMode=x64os
MinVersion=10.0.17763
PrivilegesRequired=admin
OutputDir={#OutputRoot}
OutputBaseFilename={#OutputName}
LicenseFile={#LicensePath}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
ShowLanguageDialog=auto
LanguageDetectionMethod=uilanguage
CloseApplications=yes
RestartApplications=no
SetupLogging=yes
SetupMutex=WinAutoTaskSetup,Global\WinAutoTaskSetup
UninstallDisplayName=WinAutoTask
UninstallDisplayIcon={app}\WinAutoTask.Desktop.exe

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"
Name: "korean"; MessagesFile: "compiler:Languages\Korean.isl"

[CustomMessages]
english.OperatorLabel=Operator account
korean.OperatorLabel=운영자 계정
english.StartTray=Start the WinAutoTask tray app
korean.StartTray=WinAutoTask 트레이 시작
english.RollbackFailed=Installation and automatic rollback failed. Check the service, tasks and backup before retrying.%n%n%1
korean.RollbackFailed=설치와 자동 복원에 실패했습니다. 다시 시도하기 전에 서비스, 작업 및 백업을 확인하세요.%n%n%1
english.HelperMissing=The setup helper could not start. Check the installation files and .NET 10 Desktop Runtime (x64), or repair with the Offline installer.
korean.HelperMissing=설치 도우미를 시작하지 못했습니다. 설치 파일과 .NET 10 데스크톱 런타임(x64)을 확인하거나 오프라인 설치 파일로 복구하세요.
english.HelperReview=Setup stopped because an existing file, folder, service or scheduled task needs administrator review. Nothing was changed outside WinAutoTask. Details: %1
korean.HelperReview=기존 파일, 폴더, 서비스 또는 예약 작업을 관리자가 확인해야 하므로 설치를 중단했습니다. WinAutoTask 외의 항목은 변경하지 않았습니다. 자세한 내용: %1
english.HelperElevation=This setup must run as an administrator on 64-bit Windows.
korean.HelperElevation=이 설치 프로그램은 64비트 Windows에서 관리자 권한으로 실행해야 합니다.
english.HelperFailed=A WinAutoTask setup step failed (code %1). Details: %2
korean.HelperFailed=WinAutoTask 설치 단계가 실패했습니다(코드 %1). 자세한 내용: %2
english.RuntimeMissing=WinAutoTask needs the .NET 10 Desktop Runtime (x64).%n%nDownload the official runtime from Microsoft, verify it and install it now?
korean.RuntimeMissing=WinAutoTask를 실행하려면 .NET 10 데스크톱 런타임(x64)이 필요합니다.%n%nMicrosoft 공식 런타임을 지금 내려받아 확인한 뒤 설치할까요?
english.RuntimeDeclined=The .NET 10 Desktop Runtime (x64) is required. Install it or use WinAutoTask-Offline-x64.exe, then run setup again. For an unattended download, add /DownloadRuntime=yes.
korean.RuntimeDeclined=.NET 10 데스크톱 런타임(x64)이 필요합니다. 런타임을 설치하거나 WinAutoTask-Offline-x64.exe를 사용한 뒤 설치를 다시 실행하세요. 무인 설치에서 내려받으려면 /DownloadRuntime=yes를 추가하세요.
english.RuntimeDownloadFailed=The .NET runtime could not be downloaded or its SHA-256 check failed: %1
korean.RuntimeDownloadFailed=.NET 런타임을 내려받지 못했거나 SHA-256 확인에 실패했습니다: %1
english.RuntimeUntrusted=The downloaded .NET runtime installer does not have a valid Microsoft signature, so it was not started.
korean.RuntimeUntrusted=내려받은 .NET 런타임 설치 파일에 올바른 Microsoft 서명이 없어 실행하지 않았습니다.
english.RuntimeInstallFailed=The .NET runtime installer did not finish successfully (code %1).
korean.RuntimeInstallFailed=.NET 런타임 설치가 정상적으로 끝나지 않았습니다(코드 %1).
english.InvalidOperator=The /Operator value is not valid.
korean.InvalidOperator=/Operator 값이 올바르지 않습니다.
english.InstallRolledBack=Installation failed and the previous state was restored. Automation stays paused.%n%n%1
korean.InstallRolledBack=설치에 실패하여 이전 상태로 되돌렸습니다. 자동화는 일시 중지 상태로 유지됩니다.%n%n%1
english.UninstallFailed=WinAutoTask could not be unregistered, so nothing was removed.%n%n%1
korean.UninstallFailed=WinAutoTask 등록을 해제하지 못해 아무것도 제거하지 않았습니다.%n%n%1
english.FinishedPaused=WinAutoTask was installed with automation paused. Sign out and sign in again to start the tray agent and apply operator membership. Settings and history are kept in %1.
korean.FinishedPaused=WinAutoTask가 자동화 일시 중지 상태로 설치되었습니다. 트레이 에이전트를 시작하고 운영자 권한을 적용하려면 로그아웃한 뒤 다시 로그인하세요. 설정과 기록은 %1에 보관됩니다.
english.ShortcutComment=Open WinAutoTask
korean.ShortcutComment=WinAutoTask 열기

[Files]
Source: "{#AppSource}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{commonprograms}\WinAutoTask"; Filename: "{app}\WinAutoTask.Desktop.exe"; Parameters: "--live"; WorkingDir: "{app}"; Comment: "{cm:ShortcutComment}"

[Run]
Filename: "{app}\WinAutoTask.Agent.exe"; Description: "{cm:StartTray}"; Flags: nowait postinstall runasoriginaluser skipifsilent; Check: SetupSucceeded

[Code]
const
  HelperName = 'WinAutoTask.Setup.exe';
  ExitInstallFailed = 20;

var
  TempHelper: String;
  Prepared, Installed, RolledBack: Boolean;
  FailureExitCode: Integer;
  FailureMessage: String;

function SetupSucceeded: Boolean;
begin
  Result := Installed;
end;

function DataFolder: String;
begin
  Result := ExpandConstant('{commonappdata}\WinAutoTask');
end;

function SetupLogPath: String;
begin
  Result := AddBackslash(DataFolder) + 'setup.log';
end;

function RunHelper(const Exe, Args: String; var Code: Integer): Boolean;
begin
  Result := False;
  Code := -1;
  Log('WinAutoTask helper: ' + Args);
  if not FileExists(Exe) then
  begin
    Log('WinAutoTask helper is missing: ' + Exe);
    Exit;
  end;
  if not ExecAndLogOutput(Exe, Args, ExtractFileDir(Exe), SW_HIDE, ewWaitUntilTerminated, Code, nil) then
  begin
    Log('WinAutoTask helper could not start: ' + SysErrorMessage(Code));
    Code := -1;
    Exit;
  end;
  Log(Format('WinAutoTask helper finished with code %d', [Code]));
  Result := Code = 0;
end;

function HelperFailureText(Code: Integer): String;
begin
  if Code < 0 then
    Result := CustomMessage('HelperMissing')
  else if Code = 2 then
    Result := FmtMessage(CustomMessage('HelperReview'), [SetupLogPath])
  else if Code = 4 then
    Result := CustomMessage('HelperElevation')
  else
    Result := FmtMessage(CustomMessage('HelperFailed'), [IntToStr(Code), SetupLogPath]);
end;

function OperatorArgument(var Args: String): Boolean;
var
  Value: String;
begin
  Value := Trim(ExpandConstant('{param:Operator|}'));
  Result := Pos('"', Value) = 0;
  if Value = '' then
    Args := ' --operator-current'
  else if CompareText(Value, 'none') = 0 then
    Args := ' --no-operator'
  else
    Args := ' --operator ' + AddQuotes(Value);
end;

#if Variant == "Lite"
function HasFramework(const Root, Name: String): Boolean;
var
  FindRec: TFindRec;
begin
  Result := False;
  if FindFirst(AddBackslash(Root) + 'shared\' + Name + '\10.*', FindRec) then
  begin
    try
      repeat
        if (FindRec.Attributes and FILE_ATTRIBUTE_DIRECTORY) <> 0 then
        begin
          Result := True;
          Break;
        end;
      until not FindNext(FindRec);
    finally
      FindClose(FindRec);
    end;
  end;
end;

function RuntimeRootPresent(const Root: String): Boolean;
begin
  Result := (Root <> '') and HasFramework(Root, 'Microsoft.NETCore.App') and HasFramework(Root, 'Microsoft.WindowsDesktop.App');
end;

function DesktopRuntimePresent: Boolean;
var
  Location: String;
begin
  Result := RuntimeRootPresent(ExpandConstant('{commonpf64}\dotnet'));
  if not Result and RegQueryStringValue(HKLM32, 'SOFTWARE\dotnet\Setup\InstalledVersions\x64', 'InstallLocation', Location) then
    Result := RuntimeRootPresent(Location);
end;

{ Authenticode check with the built-in Windows PowerShell signature cmdlet. The file path is the
  fixed temporary download location and the signer must be Microsoft Corporation. }
function HasMicrosoftSignature(const FileName: String): Boolean;
var
  Quoted, Command: String;
  Code: Integer;
begin
  Quoted := FileName;
  StringChangeEx(Quoted, '''', '''''', True);
  Command := '$s = Get-AuthenticodeSignature -LiteralPath ''' + Quoted + '''; ' +
    'if ($s.Status -eq ''Valid'' -and $s.SignerCertificate.Subject -match ''(^|, )O=Microsoft Corporation(,|$)'') { exit 0 } else { exit 1 }';
  Result := ExecAndLogOutput(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
    '-NoLogo -NoProfile -NonInteractive -Command "' + Command + '"', '', SW_HIDE, ewWaitUntilTerminated, Code, nil) and (Code = 0);
  Log(Format('Runtime signature check result: %d', [Code]));
end;

function EnsureDesktopRuntime: String;
var
  Approved: Boolean;
  Installer: String;
  Code: Integer;
begin
  Result := '';
  if DesktopRuntimePresent then
    Exit;
  if WizardSilent then
    Approved := CompareText(ExpandConstant('{param:DownloadRuntime|no}'), 'yes') = 0
  else
    Approved := MsgBox(CustomMessage('RuntimeMissing'), mbConfirmation, MB_YESNO) = IDYES;
  if not Approved then
  begin
    Result := CustomMessage('RuntimeDeclined');
    Exit;
  end;
  try
    DownloadTemporaryFile('{#RuntimeUrl}', 'windowsdesktop-runtime-win-x64.exe', '{#LowerCase(RuntimeHash)}', nil);
  except
    Result := FmtMessage(CustomMessage('RuntimeDownloadFailed'), [GetExceptionMessage]);
    Exit;
  end;
  Installer := ExpandConstant('{tmp}\windowsdesktop-runtime-win-x64.exe');
  if not HasMicrosoftSignature(Installer) then
  begin
    Result := CustomMessage('RuntimeUntrusted');
    Exit;
  end;
  if not Exec(Installer, '/install /quiet /norestart', '', SW_SHOW, ewWaitUntilTerminated, Code) or
     ((Code <> 0) and (Code <> 3010) and (Code <> 1641)) or not DesktopRuntimePresent then
    Result := FmtMessage(CustomMessage('RuntimeInstallFailed'), [IntToStr(Code)]);
end;
#endif

function FindTempHelper: String;
begin
  { ExtractTemporaryFiles keeps the unexpanded destination folder name under the temporary folder. }
  Result := ExpandConstant('{tmp}\') + '{app}\' + HelperName;
  if not FileExists(Result) then
    Result := ExpandConstant('{tmp}\') + HelperName;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Code: Integer;
  Args: String;
begin
  Result := '';
  if not OperatorArgument(Args) then
  begin
    Result := CustomMessage('InvalidOperator');
    Exit;
  end;
#if Variant == "Lite"
  Result := EnsureDesktopRuntime;
  if Result <> '' then
    Exit;
#endif
  try
    ExtractTemporaryFiles('{app}\*');
  except
    Result := FmtMessage(CustomMessage('HelperFailed'), ['extract', GetExceptionMessage]);
    Exit;
  end;
  TempHelper := FindTempHelper;
  if not RunHelper(TempHelper, 'prepare' + Args, Code) then
  begin
    Result := HelperFailureText(Code);
    Exit;
  end;
  Prepared := True;
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  Code, RollbackCode: Integer;
  Args: String;
begin
  if CurStep <> ssPostInstall then
    Exit;
  OperatorArgument(Args);
  if RunHelper(ExpandConstant('{app}\') + HelperName, 'install' + Args, Code) then
  begin
    Installed := True;
    Exit;
  end;
  RolledBack := RunHelper(TempHelper, 'rollback', RollbackCode);
  FailureExitCode := ExitInstallFailed;
  if RolledBack then
    FailureMessage := FmtMessage(CustomMessage('InstallRolledBack'), [HelperFailureText(Code)])
  else
  begin
    FailureExitCode := ExitInstallFailed + 1;
    FailureMessage := FmtMessage(CustomMessage('RollbackFailed'), [HelperFailureText(RollbackCode)]);
  end;
  SuppressibleMsgBox(FailureMessage, mbCriticalError, MB_OK, IDOK);
end;

procedure CurPageChanged(CurPageID: Integer);
var
  Account: String;
begin
  if CurPageID = wpReady then
  begin
    Account := Trim(ExpandConstant('{param:Operator|}'));
    if Account = '' then
      Account := GetUserNameString;
    WizardForm.ReadyMemo.Lines.Add(CustomMessage('OperatorLabel') + '  ' + Account);
  end;
  if CurPageID <> wpFinished then
    Exit;
  if Installed then
    WizardForm.FinishedLabel.Caption := WizardForm.FinishedLabel.Caption + #13#10#13#10 + FmtMessage(CustomMessage('FinishedPaused'), [DataFolder])
  else if FailureExitCode <> 0 then
    WizardForm.FinishedLabel.Caption := FailureMessage;
end;

function GetCustomSetupExitCode: Integer;
begin
  Result := FailureExitCode;
end;

procedure DeinitializeSetup;
var
  Code: Integer;
begin
  { Restores the backup when setup was cancelled or failed after the existing installation was prepared. }
  if Prepared and not Installed and (FailureExitCode = 0) then
    RunHelper(TempHelper, 'rollback', Code);
end;

function InitializeUninstall: Boolean;
var
  Code: Integer;
begin
  Result := RunHelper(ExpandConstant('{app}\') + HelperName, 'check --uninstall', Code);
  if not Result then
    SuppressibleMsgBox(FmtMessage(CustomMessage('UninstallFailed'), [HelperFailureText(Code)]), mbCriticalError, MB_OK, IDOK);
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Code: Integer;
begin
  if CurUninstallStep <> usUninstall then
    Exit;
  if not RunHelper(ExpandConstant('{app}\') + HelperName, 'uninstall', Code) then
    RaiseException(FmtMessage(CustomMessage('UninstallFailed'), [HelperFailureText(Code)]));
end;
