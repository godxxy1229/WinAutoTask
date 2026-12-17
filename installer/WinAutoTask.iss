; WinAutoTask machine-wide installer (Inno Setup 6.4 or later).
; Compile with:
;   ISCC /DAppSource=<absolute app folder> /DOutputRoot=<absolute output folder> /DVariant=Lite|Offline
;        /DRuntimeUrl=<official .NET 10 Desktop Runtime x64 URL> /DRuntimeHash=<sha256> /DAppVersion=0.2.0-beta.5 WinAutoTask.iss
; RuntimeUrl and RuntimeHash are required only for the Lite variant.
; Offline also requires /DSharedSource=<Lite app folder> /DMinSharedPatch=<bundled patch>.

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
  #define AppVersion "0.2.0-beta.5"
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
  #ifndef SharedSource
    #error The Offline variant requires SharedSource.
  #endif
  #ifndef MinSharedPatch
    #error The Offline variant requires MinSharedPatch.
  #endif
  #if !FileExists(AddBackslash(SharedSource) + "WinAutoTask.Setup.exe") || FileExists(AddBackslash(SharedSource) + "coreclr.dll")
    #error SharedSource must contain the framework-dependent app.
  #endif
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
#if Variant == "Offline"
english.StorageTitle=Installation storage
korean.StorageTitle=저장 공간
english.StorageIntro=Automatic reuses .NET 10 Desktop Runtime if at least as recent as the bundled version.
korean.StorageIntro=자동 선택은 설치된 .NET 10 데스크톱 런타임이 포함된 버전 이상일 때만 사용합니다.
english.StorageHint=Manual choices include a runtime. Compression requires NTFS. Allow space for temporary files, the new app and an uncompressed backup during upgrades.
korean.StorageHint=직접 선택 시 런타임을 포함합니다. 압축은 NTFS에서 지원합니다. 업데이트 시 임시 파일과 새 앱, 압축이 풀린 백업을 저장할 공간이 필요합니다.
english.StorageAutoShared=Automatic (recommended)  ·  Use existing runtime
korean.StorageAutoShared=자동 (권장)  ·  설치된 런타임 사용
english.StorageAutoLzx=Automatic (recommended)  ·  Include runtime with LZX
korean.StorageAutoLzx=자동 (권장)  ·  런타임 포함 및 LZX 압축
english.StorageLzx=LZX  ·  Smallest installed size
korean.StorageLzx=LZX  ·  저장 공간 우선
english.StorageXpress=XPRESS4K  ·  Faster decompression
korean.StorageXpress=XPRESS4K  ·  압축 해제 속도 우선
english.StorageNone=Include runtime without compression
korean.StorageNone=런타임 포함, 압축 안 함
english.StorageInvalid=Choose /Storage=auto, lzx, xpress4k or none.
korean.StorageInvalid=/Storage 값으로 auto, lzx, xpress4k, none 중 하나를 지정하세요.
english.StorageProgress=Compressing and verifying program files…
korean.StorageProgress=프로그램 파일 압축 및 검증 중…
english.ServiceProgress=Registering and starting the service…
korean.ServiceProgress=서비스 등록 및 시작 중…
#endif
english.OperatorLabel=Operator account
korean.OperatorLabel=운영자 계정
english.OpenApp=Open WinAutoTask
korean.OpenApp=WinAutoTask 열기
english.OperatorTitle=Who will manage schedules?
korean.OperatorTitle=누가 예약을 관리하나요?
english.OperatorIntro=The selected Windows account can manage schedules on this PC immediately.
korean.OperatorIntro=선택한 Windows 계정은 설치 직후 이 PC의 예약을 관리할 수 있습니다.
english.OperatorHint=Check the signed-in account below. To choose another user, enter PC\name or DOMAIN\name. Only choose a trusted user. Operators can run programs and schedule shutdowns. Existing operators keep their access.
korean.OperatorHint=아래 계정이 예약을 관리할 사용자인지 확인하세요. 다른 사용자는 PC이름\계정 또는 도메인\계정으로 입력하세요. 프로그램 실행과 PC 종료를 예약할 수 있으므로 신뢰하는 사용자만 지정하세요. 기존 운영자 권한은 유지됩니다.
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
#if Variant == "Lite"
english.RuntimeTitle=Preparing .NET 10 Desktop Runtime (x64)
korean.RuntimeTitle=.NET 10 데스크톱 런타임(x64) 준비
english.RuntimeDownload=Downloading the runtime from Microsoft and checking the file.
korean.RuntimeDownload=Microsoft에서 런타임을 내려받고 파일을 확인합니다.
english.RuntimeCanceled=Download canceled. Select Install to try again.
korean.RuntimeCanceled=다운로드를 취소했습니다. 다시 시도하려면 설치를 누르세요.
english.RuntimeNext=WinAutoTask setup will continue automatically.
korean.RuntimeNext=이 단계가 끝나면 WinAutoTask 설치가 자동으로 이어집니다.
english.RuntimeChecking=Verifying the Microsoft signature…
korean.RuntimeChecking=Microsoft 디지털 서명을 확인하는 중입니다…
english.RuntimeInstalling=Installing .NET 10 Desktop Runtime (x64)…
korean.RuntimeInstalling=.NET 10 데스크톱 런타임(x64)을 설치하는 중입니다…
english.RuntimeWait=This may take a few minutes. Please keep this window open.
korean.RuntimeWait=몇 분 정도 걸릴 수 있습니다. 이 창을 닫지 말고 기다려 주세요.
english.RuntimeConfirming=Checking that the runtime is ready…
korean.RuntimeConfirming=런타임 설치 결과를 확인하는 중입니다…
#endif
english.RuntimeDeclined=The .NET 10 Desktop Runtime (x64) is required. Install it or use WinAutoTask-Offline-x64.exe, then run setup again. For an unattended download, add /DownloadRuntime=yes.
korean.RuntimeDeclined=.NET 10 데스크톱 런타임(x64)이 필요합니다. 런타임을 설치하거나 WinAutoTask-Offline-x64.exe를 사용한 뒤 설치를 다시 실행하세요. 무인 설치에서 내려받으려면 /DownloadRuntime=yes를 추가하세요.
english.RuntimeDownloadFailed=The .NET runtime could not be downloaded or its SHA-256 check failed: %1
korean.RuntimeDownloadFailed=.NET 런타임을 내려받지 못했거나 SHA-256 확인에 실패했습니다: %1
english.RuntimeUntrusted=The downloaded .NET runtime installer does not have a valid Microsoft signature, so it was not started.
korean.RuntimeUntrusted=내려받은 .NET 런타임 설치 파일에 올바른 Microsoft 서명이 없어 실행하지 않았습니다.
english.RuntimeInstallFailed=The .NET runtime installer did not finish successfully (code %1).
korean.RuntimeInstallFailed=.NET 런타임 설치가 정상적으로 끝나지 않았습니다(코드 %1).
english.InvalidOperator=Enter a valid operator account, such as PC\name or DOMAIN\name.
korean.InvalidOperator=운영자 계정을 PC이름\계정 또는 도메인\계정 형식으로 확인하세요.
english.InstallRolledBack=Installation failed and the previous state was restored. Automation stays paused.%n%n%1
korean.InstallRolledBack=설치에 실패하여 이전 상태로 되돌렸습니다. 자동화는 일시 중지 상태로 유지됩니다.%n%n%1
english.UninstallFailed=WinAutoTask could not be unregistered, so nothing was removed.%n%n%1
korean.UninstallFailed=WinAutoTask 등록을 해제하지 못해 아무것도 제거하지 않았습니다.%n%n%1
english.FinishedPaused=Open WinAutoTask to create or review schedules. Automation stays paused until you select Resume automation. Settings and history are kept in %1.
korean.FinishedPaused=WinAutoTask를 열고 예약을 만들거나 확인하세요. 직접 ‘자동화 재개’를 누를 때까지 일시 중지됩니다. 설정과 기록은 %1에 보관됩니다.
english.ShortcutComment=Open WinAutoTask
korean.ShortcutComment=WinAutoTask 열기

[Files]
#if Variant == "Offline"
; Separate destination tokens keep ExtractTemporaryFiles('{app}\*') unambiguous.
Source: "{#AppSource}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs; Check: InstallBundle
Source: "{#SharedSource}\*"; DestDir: "{code:SharedDir}"; Flags: ignoreversion recursesubdirs createallsubdirs; Check: InstallShared
#else
Source: "{#AppSource}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
#endif

[Icons]
Name: "{commonprograms}\WinAutoTask"; Filename: "{app}\WinAutoTask.Desktop.exe"; Parameters: "--live"; WorkingDir: "{app}"; Comment: "{cm:ShortcutComment}"

[Run]
Filename: "{app}\WinAutoTask.Desktop.exe"; Parameters: "--live"; Description: "{cm:OpenApp}"; Flags: nowait postinstall runasoriginaluser skipifsilent; Check: SetupSucceeded

[Code]
const
  HelperName = 'WinAutoTask.Setup.exe';
  ExitInstallFailed = 20;
#if Variant == "Lite"
  RuntimeName = 'windowsdesktop-runtime-win-x64.exe';
#endif

var
  TempHelper: String;
  Prepared, Installed, RolledBack: Boolean;
  FailureExitCode: Integer;
  FailureMessage: String;
  OperatorPage: TInputQueryWizardPage;
#if Variant == "Offline"
  StoragePage: TInputOptionWizardPage;
  Storage: String;
  Extracting: Boolean;
#endif
#if Variant == "Lite"
  RuntimeDownloadPage: TDownloadWizardPage;
  RuntimeProgress: TOutputMarqueeProgressWizardPage;
#endif

{ The setup process may run under a different account after UAC. Suggest the
  user of this Windows session, then pass only the account the admin reviewed. }
function WTSQuerySessionInformation(Server: THandle; Session: DWORD; Info: Integer;
  var Buffer: UINT_PTR; var Bytes: DWORD): BOOL;
  external 'WTSQuerySessionInformationW@{sys}\wtsapi32.dll stdcall setuponly';
procedure WTSFreeMemory(Buffer: UINT_PTR);
  external 'WTSFreeMemory@{sys}\wtsapi32.dll stdcall setuponly';
function CopyWideString(Destination: String; Source: UINT_PTR; Capacity: Integer): UINT_PTR;
  external 'lstrcpynW@kernel32.dll stdcall setuponly';

function SessionText(Info: Integer): String;
var
  Buffer: UINT_PTR;
  Bytes: DWORD;
  Text: String;
  N: Integer;
begin
  Result := '';
  if not WTSQuerySessionInformation(0, $FFFFFFFF, Info, Buffer, Bytes) then Exit;
  try
    if (Buffer = 0) or (Bytes < 2) or (Bytes > 1024) or ((Bytes mod 2) <> 0) then Exit;
    SetLength(Text, Bytes div 2);
    if CopyWideString(Text, Buffer, Length(Text)) = 0 then Exit;
    N := Pos(#0, Text);
    if N > 0 then Result := Copy(Text, 1, N - 1)
    else Result := Text;
  finally
    WTSFreeMemory(Buffer);
  end;
end;

function LookupAccountName(SystemName: UINT_PTR; Account, Sid: String; var SidBytes: DWORD;
  Domain: String; var DomainChars, Kind: DWORD): BOOL;
  external 'LookupAccountNameW@advapi32.dll stdcall setuponly';

function IsUserAccount(Account: String): Boolean;
var
  Sid, Domain: String;
  SidBytes, DomainChars, Kind: DWORD;
begin
  { Only individual user accounts are offered in the interactive wizard.
    Setup also resolves the account before touching the previous installation. }
  SetLength(Sid, 64);
  SidBytes := 2 * Length(Sid);
  SetLength(Domain, 512);
  DomainChars := Length(Domain);
  Kind := 0;
  Result := LookupAccountName(0, Account, Sid, SidBytes, Domain, DomainChars, Kind);
  if Result then Result := Kind = 1; { SidTypeUser }
end;

function DesktopRuntimePresent: Boolean; forward;

#if Variant == "Offline"
function SharedDir(Param: String): String;
begin
  Result := ExpandConstant('{app}');
end;

function InstallShared: Boolean;
begin
  Result := not Extracting and (Storage = 'shared');
end;

function InstallBundle: Boolean;
begin
  Result := not InstallShared;
end;

function StorageMode: String;
begin
  Result := Lowercase(ExpandConstant('{param:Storage|auto}'));
  if StoragePage <> nil then
    case StoragePage.SelectedValueIndex of
      0: Result := 'auto';
      1: Result := 'lzx';
      2: Result := 'xpress4k';
      3: Result := 'none';
    end;
  if Result = 'auto' then
  begin
    if DesktopRuntimePresent then Result := 'shared' else Result := 'lzx';
  end
  else if (Result <> 'lzx') and (Result <> 'xpress4k') and (Result <> 'none') then
    Result := '';
end;

function StorageDescription: String;
begin
  if Storage = 'shared' then Result := CustomMessage('StorageAutoShared')
  else if Storage = 'none' then Result := CustomMessage('StorageNone')
  else if Storage = 'xpress4k' then Result := CustomMessage('StorageXpress')
  else Result := CustomMessage('StorageLzx');
end;

function InitializeSetup: Boolean;
begin
  Result := StorageMode <> '';
  if not Result then SuppressibleMsgBox(CustomMessage('StorageInvalid'), mbError, MB_OK, IDOK);
end;
#endif

procedure InitializeWizard;
var
  UserName, Domain: String;
begin
#if Variant == "Lite"
  { An interactive installation can also specify /Operator. }
  if not WizardSilent then
  begin
    RuntimeDownloadPage := CreateDownloadPage(CustomMessage('RuntimeTitle'), CustomMessage('RuntimeDownload'), nil);
    RuntimeDownloadPage.ShowBaseNameInsteadOfUrl := True;
    RuntimeProgress := CreateOutputMarqueeProgressPage(CustomMessage('RuntimeTitle'), CustomMessage('RuntimeNext'));
  end;
#endif
#if Variant == "Offline"
  if not WizardSilent and (ExpandConstant('{param:Storage|}') = '') then
  begin
    StoragePage := CreateInputOptionPage(wpLicense, CustomMessage('StorageTitle'),
      CustomMessage('StorageIntro'), CustomMessage('StorageHint'), True, False);
    if DesktopRuntimePresent then StoragePage.Add(CustomMessage('StorageAutoShared'))
    else StoragePage.Add(CustomMessage('StorageAutoLzx'));
    StoragePage.Add(CustomMessage('StorageLzx'));
    StoragePage.Add(CustomMessage('StorageXpress'));
    StoragePage.Add(CustomMessage('StorageNone'));
    StoragePage.SelectedValueIndex := 0;
  end;
  Storage := StorageMode;
#endif
  if WizardSilent or (Trim(ExpandConstant('{param:Operator|}')) <> '') then
    Exit;
  OperatorPage := CreateInputQueryPage(wpLicense, CustomMessage('OperatorTitle'),
    CustomMessage('OperatorIntro'), CustomMessage('OperatorHint'));
  OperatorPage.Add(CustomMessage('OperatorLabel'), False);
  UserName := SessionText(5); { WTSUserName }
  Domain := SessionText(7);   { WTSDomainName }
  if (UserName <> '') and (Domain <> '') then
    OperatorPage.Values[0] := Domain + '\' + UserName;
end;

function ChosenAccount: String;
begin
  Result := Trim(ExpandConstant('{param:Operator|}'));
  if OperatorPage <> nil then
    Result := Trim(OperatorPage.Values[0]);
end;

function NextButtonClick(CurPageID: Integer): Boolean;
begin
  Result := True;
  if OperatorPage = nil then Exit;
  if CurPageID <> OperatorPage.ID then Exit;
  Result := (Pos('\', ChosenAccount) > 1) and (Pos('\', ChosenAccount) < Length(ChosenAccount))
    and (Pos('"', ChosenAccount) = 0) and (Length(ChosenAccount) <= 256);
  if Result then Result := IsUserAccount(ChosenAccount);
  if not Result then
    MsgBox(CustomMessage('InvalidOperator'), mbError, MB_OK);
end;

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
  Log('Running WinAutoTask setup helper');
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
  Value := ChosenAccount;
  Result := Pos('"', Value) = 0;
  if Value = '' then
    Args := ' --operator-current'
  else if (OperatorPage = nil) and (CompareText(Value, 'none') = 0) then
    Args := ' --no-operator'
  else
    Args := ' --operator ' + AddQuotes(Value);
end;

function HasFramework(const Root, Name, LibraryName: String): Boolean;
var
  FindRec: TFindRec;
begin
  Result := False;
  if FindFirst(AddBackslash(Root) + Name + '\10.0.*', FindRec) then
  begin
    try
      repeat
        if ((FindRec.Attributes and FILE_ATTRIBUTE_DIRECTORY) <> 0) and
#if Variant == "Offline"
          (StrToIntDef(Copy(FindRec.Name, 6, 32), -1) >= {#MinSharedPatch}) and
#else
          (StrToIntDef(Copy(FindRec.Name, 6, 32), -1) >= 0) and
#endif
          FileExists(AddBackslash(Root) + Name + '\' + FindRec.Name + '\' + LibraryName) then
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
  Result := (Root <> '') and HasFramework(Root, 'host\fxr', 'hostfxr.dll')
    and HasFramework(Root, 'shared\Microsoft.NETCore.App', 'coreclr.dll')
    and HasFramework(Root, 'shared\Microsoft.WindowsDesktop.App', 'PresentationFramework.dll');
end;

function DesktopRuntimePresent: Boolean;
var
  Location: String;
begin
  if not RegQueryStringValue(HKLM32, 'SOFTWARE\dotnet\Setup\InstalledVersions\x64', 'InstallLocation', Location)
    or (Location = '') then Location := ExpandConstant('{commonpf64}\dotnet');
  Result := RuntimeRootPresent(Location);
end;

#if Variant == "Lite"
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
    if WizardSilent then
      DownloadTemporaryFile('{#RuntimeUrl}', RuntimeName, '{#LowerCase(RuntimeHash)}', nil)
    else
    begin
      RuntimeDownloadPage.Clear;
      RuntimeDownloadPage.Add('{#RuntimeUrl}', RuntimeName, '{#LowerCase(RuntimeHash)}');
      RuntimeDownloadPage.Show;
      try
        RuntimeDownloadPage.Download;
      finally
        RuntimeDownloadPage.Hide;
      end;
    end;
  except
    Result := FmtMessage(CustomMessage('RuntimeDownloadFailed'), [GetExceptionMessage]);
    if not WizardSilent then
      if RuntimeDownloadPage.AbortedByUser then Result := CustomMessage('RuntimeCanceled');
    Exit;
  end;
  Installer := ExpandConstant('{tmp}\') + RuntimeName;
  { The runtime's quiet installer does not report a reliable completion percentage. }
  if not WizardSilent then
  begin
    RuntimeProgress.SetText(CustomMessage('RuntimeChecking'), '');
    RuntimeProgress.Show;
  end;
  try
    if not HasMicrosoftSignature(Installer) then
    begin
      Result := CustomMessage('RuntimeUntrusted');
      Exit;
    end;
    if not WizardSilent then
    begin
      RuntimeProgress.SetText(CustomMessage('RuntimeInstalling'), CustomMessage('RuntimeWait'));
      RuntimeProgress.Animate;
    end;
    if not Exec(Installer, '/install /quiet /norestart', '', SW_SHOW, ewWaitUntilTerminated, Code) or
       ((Code <> 0) and (Code <> 3010) and (Code <> 1641)) then
    begin
      Result := FmtMessage(CustomMessage('RuntimeInstallFailed'), [IntToStr(Code)]);
      Exit;
    end;
    if not WizardSilent then
    begin
      RuntimeProgress.SetText(CustomMessage('RuntimeConfirming'), '');
      RuntimeProgress.Animate;
    end;
    if not DesktopRuntimePresent then
      Result := FmtMessage(CustomMessage('RuntimeInstallFailed'), [IntToStr(Code)]);
  finally
    if not WizardSilent then RuntimeProgress.Hide;
  end;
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
#if Variant == "Offline"
  Storage := StorageMode;
  if Storage = '' then
  begin
    Result := CustomMessage('StorageInvalid');
    Exit;
  end;
  Log('WinAutoTask storage: ' + Storage);
  Extracting := True;
  try
#endif
  try
    ExtractTemporaryFiles('{app}\*');
  except
    Result := FmtMessage(CustomMessage('HelperFailed'), ['extract', GetExceptionMessage]);
    Exit;
  end;
#if Variant == "Offline"
  finally
    Extracting := False;
  end;
#endif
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
  Code, RollbackCode, TrayCode: Integer;
  Args: String;
begin
  if CurStep <> ssPostInstall then
    Exit;
  OperatorArgument(Args);
  Code := 0;
#if Variant == "Offline"
  if (Storage = 'lzx') or (Storage = 'xpress4k') then
  begin
    WizardForm.StatusLabel.Caption := CustomMessage('StorageProgress');
    RunHelper(TempHelper, 'compact ' + Storage, Code);
  end;
  if Code = 0 then WizardForm.StatusLabel.Caption := CustomMessage('ServiceProgress');
#endif
  if (Code = 0) and RunHelper(ExpandConstant('{app}\') + HelperName, 'install' + Args, Code) then
  begin
    Installed := True;
    { Ordinary [Run] entries execute before ssPostInstall. Start the session
      agent only after the service is ready and the installer has committed. }
    if not WizardSilent then
    begin
      if not ExecAsOriginalUser(ExpandConstant('{app}\WinAutoTask.Agent.exe'), '',
        ExpandConstant('{app}'), SW_SHOWNORMAL, ewNoWait, TrayCode) then
        Log('Tray launch deferred to Home or the health task. Code ' + IntToStr(TrayCode));
    end;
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
    Account := ChosenAccount;
    if Account = '' then
      Account := GetUserNameString;
    WizardForm.ReadyMemo.Lines.Add(CustomMessage('OperatorLabel') + '  ' + Account);
#if Variant == "Offline"
    Storage := StorageMode;
    WizardForm.ReadyMemo.Lines.Add(CustomMessage('StorageTitle') + '  ' + StorageDescription);
#endif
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
