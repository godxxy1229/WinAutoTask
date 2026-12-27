; WinAutoTask machine-wide installer (Inno Setup 6.4 or later).
; Compile with:
;   ISCC /DAppSource=<absolute app folder> /DOutputRoot=<absolute output folder> /DVariant=Lite|Offline
;        /DRuntimeUrl=<official .NET 10 Desktop Runtime URL> /DTargetArch=<x64|arm64> /DRuntimeHash=<sha256> /DAppVersion=0.2.0-beta.32 WinAutoTask.iss
; RuntimeUrl and RuntimeHash are required only for the Lite variant.
; Offline also requires /DSharedSource=<Lite app folder> /DMinSharedPatch=<bundled patch>.
; The interactive runtime check reads only local folders and the registry. Setup downloads nothing
; unless the Lite variant lacks .NET 10 and the user, or /DownloadRuntime=yes when silent, allows it.

#if Ver < EncodeVer(6, 4, 0)
  #error Inno Setup 6.4 or later is required.
#endif
#ifndef TargetArch
  #error Pass /DTargetArch=x64 or /DTargetArch=arm64
#endif
#if TargetArch == "arm64"
  #define AllowedOS "arm64"
#elif TargetArch == "x64"
  #define AllowedOS "x64os"
#else
  #error Unrecognized target architecture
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
  #define AppVersion "0.2.0-beta.32"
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
  ; Display only. Falls back to the major version if the URL has an unexpected shape.
  #define RuntimeTail Copy(RuntimeUrl, Pos("windowsdesktop-runtime-", RuntimeUrl) + 23)
  #if Pos("windowsdesktop-runtime-10.0.", RuntimeUrl) > 0 && Pos("-win-" + TargetArch, RuntimeTail) > 6
    #define RuntimeVersion Copy(RuntimeTail, 1, Pos("-win-" + TargetArch, RuntimeTail) - 1)
  #else
    #define RuntimeVersion "10"
  #endif
  #define RuntimeHostTail Copy(RuntimeUrl, 9)
  #if Pos("/", RuntimeHostTail) > 1
    #define RuntimeHost Copy(RuntimeHostTail, 1, Pos("/", RuntimeHostTail) - 1)
  #else
    #define RuntimeHost RuntimeHostTail
  #endif
  #define OutputName "WinAutoTask-Setup-" + TargetArch
#elif Variant == "Offline"
  #ifndef SharedSource
    #error The Offline variant requires SharedSource.
  #endif
  #ifndef MinSharedPatch
    #error The Offline variant requires MinSharedPatch.
  #endif
  #if Int(MinSharedPatch, -1) < 0
    #error MinSharedPatch must be the patch number of the bundled .NET 10 runtime.
  #endif
  #if !FileExists(AddBackslash(SharedSource) + "WinAutoTask.Setup.exe") || FileExists(AddBackslash(SharedSource) + "coreclr.dll")
    #error SharedSource must contain the framework-dependent app.
  #endif
  #define OutputName "WinAutoTask-Offline-" + TargetArch
#else
  #error Variant must be Lite or Offline.
#endif
#define RequiredFile(str Name) FileExists(AddBackslash(AppSource) + Name)
#if !RequiredFile("WinAutoTask.Setup.exe") || !RequiredFile("WinAutoTask.Service.exe") || !RequiredFile("WinAutoTask.Agent.exe") || !RequiredFile("WinAutoTask.Desktop.exe")
  #error AppSource must contain WinAutoTask.Setup.exe, WinAutoTask.Service.exe, WinAutoTask.Agent.exe and WinAutoTask.Desktop.exe.
#endif
; The wizard describes these layouts, so make sure each payload matches its description.
#if Variant == "Offline"
  #if !RequiredFile("coreclr.dll") || !RequiredFile("PresentationFramework.dll")
    #error The Offline AppSource must contain the bundled .NET Desktop Runtime.
  #endif
  #define SharedFile(str Name) FileExists(AddBackslash(SharedSource) + Name)
  #if !SharedFile("WinAutoTask.Service.exe") || !SharedFile("WinAutoTask.Agent.exe") || !SharedFile("WinAutoTask.Desktop.exe")
    #error SharedSource must contain WinAutoTask.Service.exe, WinAutoTask.Agent.exe and WinAutoTask.Desktop.exe.
  #endif
#elif RequiredFile("coreclr.dll")
  #error The Lite AppSource must not contain a bundled .NET runtime.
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
ArchitecturesAllowed={#AllowedOS}
ArchitecturesInstallIn64BitMode={#AllowedOS}
#if TargetArch == "arm64"
MinVersion=10.0.22000
#else
MinVersion=10.0.17763
#endif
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
; Runtime check page, shared by both variants. Values follow a short label so the page reads
; as "Installed", "Uses", "Adds", "Keeps", "Download" and "Note".
english.RtTitle=Runtime check
korean.RtTitle=런타임 확인
english.RtWhy=WinAutoTask is built on .NET 10, so it needs the .NET 10 Desktop Runtime ({#TargetArch}).
korean.RtWhy=WinAutoTask는 .NET 10 기반이므로 .NET 10 데스크톱 런타임({#TargetArch})이 필요합니다.
english.RtCheckAgain=Check again
korean.RtCheckAgain=다시 확인
english.RtKeyInstalled=Installed
korean.RtKeyInstalled=설치됨
english.RtKeyUses=Uses
korean.RtKeyUses=사용
english.RtKeyAdds=Adds
korean.RtKeyAdds=추가
english.RtKeyKeeps=Keeps
korean.RtKeyKeeps=유지
english.RtKeyDownload=Download
korean.RtKeyDownload=다운로드
english.RtKeyNote=Note
korean.RtKeyNote=참고
english.RtFound=.NET Desktop Runtime %1 ({#TargetArch})
korean.RtFound=.NET 데스크톱 런타임 %1 ({#TargetArch})
english.RtNoneFound=No .NET Desktop Runtime ({#TargetArch})
korean.RtNoneFound=.NET 데스크톱 런타임({#TargetArch}) 없음
english.RtAppShared=%1 using installed .NET
korean.RtAppShared=%1, 설치된 .NET 사용
english.RtAppBundled=%1 with its own %2
korean.RtAppBundled=%1, 전용 %2 포함
english.RtUsesInstalled=Installed .NET %1
korean.RtUsesInstalled=설치된 .NET %1
english.RtAddsAppOnly=WinAutoTask program files only
korean.RtAddsAppOnly=WinAutoTask 프로그램 파일만
english.RtKeepsAll=All installed .NET versions, unchanged
korean.RtKeepsAll=설치된 모든 .NET 버전 (변경 없음)
english.RtNoteOtherMajor=%1 cannot run WinAutoTask.
korean.RtNoteOtherMajor=%1 버전으로는 WinAutoTask를 실행할 수 없습니다.
english.RtNoteIncomplete=Installed .NET 10 is missing required files.
korean.RtNoteIncomplete=설치된 .NET 10에 필요한 파일이 없습니다.
english.RtNoteRemovesOwn=The previous version's own .NET copy in the WinAutoTask folder is removed.
korean.RtNoteRemovesOwn=WinAutoTask 폴더에 있던 이전 버전의 전용 .NET 사본은 제거됩니다.
english.RtNoteSpace=The update briefly needs extra space for temporary files and an uncompressed backup.
korean.RtNoteSpace=업데이트 중에는 임시 파일과 압축하지 않은 백업을 위한 여유 공간이 잠시 필요합니다.
english.ReadyRuntime=.NET runtime
korean.ReadyRuntime=.NET 런타임
english.ReadyShared=Use installed .NET %1
korean.ReadyShared=설치된 .NET %1 사용
english.ReadyKeeps=Installed .NET versions stay as they are
korean.ReadyKeeps=설치된 .NET 버전은 그대로 유지
english.ReadyToShared=Changes from WinAutoTask's own .NET to the installed .NET.%nMicrosoft Update or your administrator keeps that .NET up to date.
korean.ReadyToShared=WinAutoTask 전용 .NET에서 설치된 .NET으로 바뀝니다.%n이후 .NET 업데이트는 Microsoft Update 또는 관리자가 관리합니다.
#if Variant == "Lite"
english.RtDownloadNone=None
korean.RtDownloadNone=없음
english.RtAddsDownload=.NET 10 Desktop Runtime %1 ({#TargetArch}) for all users. It stays if WinAutoTask is removed.
korean.RtAddsDownload=모든 사용자용 .NET 10 데스크톱 런타임 %1 ({#TargetArch}). WinAutoTask를 제거해도 남습니다.
english.RtDownloadFrom=From %1 only after you allow it. Setup checks the SHA-256 hash and Microsoft signature.
korean.RtDownloadFrom=허용한 경우에만 %1에서 내려받고 SHA-256 해시와 Microsoft 서명을 확인합니다.
english.RtApprove=Download .NET %1 from Microsoft to install or repair it
korean.RtApprove=Microsoft에서 .NET %1 버전을 내려받아 설치 또는 복구
english.RtApproveHint=Allow the download to continue, or use WinAutoTask-Offline-{#TargetArch}.exe.
korean.RtApproveHint=계속하려면 다운로드를 허용하거나 WinAutoTask-Offline-{#TargetArch}.exe를 사용하세요.
english.RtNoteNewerPatch=Microsoft has released a newer patch, .NET %1.
korean.RtNoteNewerPatch=Microsoft에서 더 최신 패치인 .NET %1 버전을 배포했습니다.
english.ReadyDownload=Download .NET %1 from Microsoft and install it for all users
korean.ReadyDownload=Microsoft에서 .NET %1 버전을 내려받아 모든 사용자용으로 설치
#endif
#if Variant == "Offline"
english.RtKeyStorage=Storage
korean.RtKeyStorage=저장 방식
english.StorageAutoShared=Automatic (recommended)  ·  Use installed .NET %1
korean.StorageAutoShared=자동 (권장)  ·  설치된 .NET %1 사용
english.StorageAutoLzx=Automatic (recommended)  ·  Bundled .NET with LZX
korean.StorageAutoLzx=자동 (권장)  ·  .NET 포함, LZX 압축
english.StorageLzx=Bundled .NET with LZX  ·  Smallest size
korean.StorageLzx=.NET 포함, LZX 압축  ·  크기 우선
english.StorageXpress=Bundled .NET with XPRESS4K  ·  Faster decompression
korean.StorageXpress=.NET 포함, XPRESS4K 압축  ·  압축 해제 속도 우선
english.StorageNone=Bundled .NET without compression
korean.StorageNone=.NET 포함, 압축 안 함
english.RtAddsBundled=.NET %1 in the WinAutoTask folder, %2. Only WinAutoTask uses it.
korean.RtAddsBundled=WinAutoTask 폴더에 .NET %1 (%2). WinAutoTask만 사용합니다.
english.RtLzx=compressed with LZX
korean.RtLzx=LZX 압축
english.RtXpress=compressed with XPRESS4K
korean.RtXpress=XPRESS4K 압축
english.RtDownloadOffline=None. This installer works without an internet connection.
korean.RtDownloadOffline=없음. 인터넷 연결 없이 설치합니다.
english.RtNoteOlder=Installed .NET %1 is older than the bundled %2, so Automatic uses the bundled copy.
korean.RtNoteOlder=설치된 .NET %1 버전이 포함된 %2 버전보다 오래되어 자동 선택은 포함된 런타임을 사용합니다.
english.RtNoteNotUsed=Installed .NET %1 stays but is not used with this option.
korean.RtNoteNotUsed=설치된 .NET %1 버전은 그대로 두고 이 방식에서는 사용하지 않습니다.
english.RtNoteNtfs=Compression applies only on NTFS drives.
korean.RtNoteNtfs=압축은 NTFS 드라이브에서만 적용됩니다.
english.RtNoteFixed=The /Storage option set this choice.
korean.RtNoteFixed=/Storage 옵션으로 지정한 방식입니다.
english.RtNoteKept=Same storage as the current installation.
korean.RtNoteKept=현재 설치와 같은 저장 방식입니다.
english.ReadyToOwn=Changes from the installed .NET to WinAutoTask's own copy.%nThat copy is updated only when WinAutoTask is updated.
korean.ReadyToOwn=설치된 .NET에서 WinAutoTask 전용 .NET으로 바뀝니다.%n전용 .NET은 WinAutoTask를 업데이트할 때만 함께 업데이트됩니다.
english.ReadyBundled=.NET %1 in the WinAutoTask folder, %2
korean.ReadyBundled=WinAutoTask 폴더에 .NET %1 (%2)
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
english.HelperMissing=The setup helper could not start. Check the installation files and .NET 10 Desktop Runtime ({#TargetArch}), or repair with the Offline installer.
korean.HelperMissing=설치 도우미를 시작하지 못했습니다. 설치 파일과 .NET 10 데스크톱 런타임({#TargetArch})을 확인하거나 오프라인 설치 파일로 복구하세요.
english.HelperReview=Setup stopped because an existing file, folder, service or scheduled task needs administrator review. Nothing was changed outside WinAutoTask. See %1 for details.
korean.HelperReview=기존 파일, 폴더, 서비스 또는 예약 작업을 관리자가 확인해야 하므로 설치를 중단했습니다. WinAutoTask 외의 항목은 변경하지 않았습니다. 자세한 내용은 %1에서 확인하세요.
english.HelperElevation=This setup must run as an administrator on 64-bit Windows.
korean.HelperElevation=이 설치 프로그램은 64비트 Windows에서 관리자 권한으로 실행해야 합니다.
english.HelperFailed=A WinAutoTask setup step failed (code %1). See %2 for details.
korean.HelperFailed=WinAutoTask 설치 단계가 실패했습니다(코드 %1). 자세한 내용은 %2에서 확인하세요.
english.DowngradeBlocked=WinAutoTask %1 is already installed. This installer contains the older version %2, so nothing was changed.%n%nAn older version may not be able to read your current schedules. Use an installer for %1 or later.
korean.DowngradeBlocked=WinAutoTask %1 버전이 이미 설치되어 있습니다. 이 설치 파일은 더 오래된 %2 버전이므로 아무것도 변경하지 않았습니다.%n%n이전 버전에서는 현재 예약을 읽지 못할 수 있습니다. %1 버전 이상의 설치 파일을 사용하세요.
english.ExtractFailed=Setup could not unpack its own files, so WinAutoTask was not changed. Download the installer again and retry.%n%n%1
korean.ExtractFailed=설치 파일의 내용을 풀지 못해 WinAutoTask를 변경하지 않았습니다. 설치 파일을 다시 받아 실행하세요.%n%n%1
#if Variant == "Lite"
english.RuntimeMissing=WinAutoTask needs the .NET 10 Desktop Runtime ({#TargetArch}), and it was not found.%n%nDownload it from Microsoft, verify it and install or repair it for all users now?
korean.RuntimeMissing=WinAutoTask 실행에 필요한 .NET 10 데스크톱 런타임({#TargetArch})을 찾지 못했습니다.%n%nMicrosoft에서 내려받아 확인한 뒤 모든 사용자용으로 설치하거나 복구할까요?
english.RuntimeTitle=Preparing .NET 10 Desktop Runtime ({#TargetArch})
korean.RuntimeTitle=.NET 10 데스크톱 런타임({#TargetArch}) 준비
english.RuntimeDownload=Downloading the runtime from Microsoft and checking the file.
korean.RuntimeDownload=Microsoft에서 런타임을 내려받고 파일을 확인합니다.
english.RuntimeCanceled=Download canceled. Select Install to try again.
korean.RuntimeCanceled=다운로드를 취소했습니다. 다시 시도하려면 설치를 누르세요.
english.RuntimeNext=WinAutoTask setup will continue automatically.
korean.RuntimeNext=이 단계가 끝나면 WinAutoTask 설치가 자동으로 이어집니다.
english.RuntimeChecking=Verifying the Microsoft signature…
korean.RuntimeChecking=Microsoft 디지털 서명을 확인하는 중입니다…
english.RuntimeInstalling=Installing .NET 10 Desktop Runtime ({#TargetArch})…
korean.RuntimeInstalling=.NET 10 데스크톱 런타임({#TargetArch})을 설치하는 중입니다…
english.RuntimeWait=This may take a few minutes. Please keep this window open.
korean.RuntimeWait=몇 분 정도 걸릴 수 있습니다. 이 창을 닫지 말고 기다려 주세요.
english.RuntimeRepairing=Restoring missing .NET 10 Desktop Runtime files…
korean.RuntimeRepairing=누락된 .NET 10 데스크톱 런타임 파일을 복구하는 중입니다…
english.RuntimeNotReady=.NET 10 Desktop Runtime ({#TargetArch}) is still unavailable. Repair the runtime in Windows or use WinAutoTask-Offline-{#TargetArch}.exe.
korean.RuntimeNotReady=.NET 10 데스크톱 런타임({#TargetArch})을 사용할 수 없습니다. Windows에서 런타임을 복구하거나 WinAutoTask-Offline-{#TargetArch}.exe를 사용하세요.
english.RuntimeConfirming=Checking that the runtime is ready…
korean.RuntimeConfirming=런타임 설치 결과를 확인하는 중입니다…
english.RuntimeDeclined=The .NET 10 Desktop Runtime ({#TargetArch}) is required. Install it or use WinAutoTask-Offline-{#TargetArch}.exe, then run setup again. For an unattended download, add /DownloadRuntime=yes.
korean.RuntimeDeclined=.NET 10 데스크톱 런타임({#TargetArch})이 필요합니다. 런타임을 설치하거나 WinAutoTask-Offline-{#TargetArch}.exe를 사용한 뒤 설치를 다시 실행하세요. 무인 설치에서 내려받으려면 /DownloadRuntime=yes를 추가하세요.
english.RuntimeDownloadFailed=The .NET runtime could not be downloaded or did not pass the SHA-256 check.%n%n%1
korean.RuntimeDownloadFailed=.NET 런타임을 내려받지 못했거나 SHA-256 확인을 통과하지 못했습니다.%n%n%1
english.RuntimeUntrusted=The downloaded .NET runtime installer does not have a valid Microsoft signature, so it was not started.
korean.RuntimeUntrusted=내려받은 .NET 런타임 설치 파일에 올바른 Microsoft 서명이 없어 실행하지 않았습니다.
english.RuntimeInstallFailed=The .NET runtime installer did not finish successfully (code %1).
korean.RuntimeInstallFailed=.NET 런타임 설치가 정상적으로 끝나지 않았습니다(코드 %1).
#endif
english.InvalidOperator=Enter a valid operator account, such as PC\name or DOMAIN\name.
korean.InvalidOperator=운영자 계정을 PC이름\계정 또는 도메인\계정 형식으로 확인하세요.
english.InstallRolledBack=Installation failed and the previous state was restored. Automation stays paused.%n%n%1
korean.InstallRolledBack=설치에 실패하여 이전 상태로 되돌렸습니다. 자동화는 일시 중지 상태로 유지됩니다.%n%n%1
english.OutcomePaused=Previous version in place · Automation paused · Operator review needed%n%nCheck the schedules, then select Resume automation. A timed pause no longer ends by itself.
korean.OutcomePaused=이전 버전 복구 완료 · 자동화 일시 중지 · 운영자 확인 필요%n%n예약을 확인한 뒤 ‘자동화 재개’를 누르세요. 시간을 정한 일시 중지도 자동으로 풀리지 않습니다.
english.OutcomeUnchanged=The previous version and its automation state were not changed.
korean.OutcomeUnchanged=이전 버전과 자동화 상태는 바뀌지 않았습니다.
english.OutcomeStopped=The previous version is in place, but its service is not running, so no schedules run.%n%nStart the WinAutoTask service or run setup again.
korean.OutcomeStopped=이전 버전은 그대로 있지만 서비스가 실행되지 않아 예약이 동작하지 않습니다.%n%nWinAutoTask 서비스를 시작하거나 설치를 다시 실행하세요.
english.StopReview=The WinAutoTask service was running before setup. Ask an administrator to check whether the stop was intentional and review the startup type. Start only if needed. Resume automation separately.
korean.StopReview=설치 전 실행 중이던 WinAutoTask 서비스가 중지되었습니다. 관리자가 중지 의도와 시작 유형을 확인한 뒤 필요할 때만 서비스를 시작하세요. 자동화는 별도로 재개하세요.
english.StopPreserved=Setup kept the WinAutoTask service stopped or disabled as before.
korean.StopPreserved=WinAutoTask 서비스의 기존 중지 상태 또는 사용 안 함 설정을 유지했습니다.
english.OutcomeUnverified=Setup could not confirm the previous version or its automation state. Check the service and schedules before relying on them.
korean.OutcomeUnverified=이전 버전이나 자동화 상태를 확인하지 못했습니다. 사용하기 전에 서비스와 예약을 확인하세요.
english.UninstallFailed=WinAutoTask could not be unregistered, so nothing was removed.%n%n%1
korean.UninstallFailed=WinAutoTask 등록을 해제하지 못해 아무것도 제거하지 않았습니다.%n%n%1
english.BuiltInConfirm=The .NET 10 Desktop Runtime ({#TargetArch}) is missing, so WinAutoTask's own uninstaller step cannot start.%n%nRemove WinAutoTask with built-in Windows functions instead? Settings, history and backups are kept.%n%nTo repair WinAutoTask, select No and run WinAutoTask-Offline-{#TargetArch}.exe.
korean.BuiltInConfirm=.NET 10 데스크톱 런타임({#TargetArch})이 없어 WinAutoTask의 제거 도우미를 시작할 수 없습니다.%n%nWindows 기본 기능으로 WinAutoTask를 제거할까요? 설정, 기록 및 백업은 보관됩니다.%n%n복구해서 계속 사용하려면 ‘아니요’를 누르고 WinAutoTask-Offline-{#TargetArch}.exe를 실행하세요.
english.BuiltInReview=An administrator needs to review the existing service, scheduled tasks or program folder.%n%n%1
korean.BuiltInReview=기존 서비스, 예약 작업 또는 프로그램 폴더를 관리자가 확인해야 합니다.%n%n%1
english.BuiltInStopped=Removal stopped before any program file was deleted. The service may be stopped. Run the uninstaller again, or repair with WinAutoTask-Offline-{#TargetArch}.exe.%n%n%1
korean.BuiltInStopped=프로그램 파일을 삭제하기 전에 제거를 중단했습니다. 서비스가 중지되어 있을 수 있습니다. 제거를 다시 실행하거나 WinAutoTask-Offline-{#TargetArch}.exe로 복구하세요.%n%n%1
english.RtNoCompression=uncompressed
korean.RtNoCompression=압축 안 함
english.FinishedShared=Shared .NET 10 Desktop Runtime
korean.FinishedShared=공용 .NET 10 Desktop Runtime
english.FinishedPrivate=Private .NET 10 · Core and desktop files %1
korean.FinishedPrivate=앱 전용 .NET 10 · 주요 런타임 파일 %1
english.FinishedPartial=use different compression modes
korean.FinishedPartial=압축 상태 다름
english.FinishedUnknown=compression unverified
korean.FinishedUnknown=압축 확인 불가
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
  UninstallKey = 'SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{21742378-825D-41F1-BAB4-B2B24F490D83}_is1';
  AppNone = 0;
  AppShared = 1;
  AppBundled = 2;
#if Variant == "Lite"
  RuntimeName = 'windowsdesktop-runtime-win-{#TargetArch}.exe';
  TargetRuntime = '{#RuntimeVersion}';
  RuntimeHost = '{#RuntimeHost}';
#else
  BundledRuntime = '10.0.{#MinSharedPatch}';
  BundledPatch = {#MinSharedPatch};
#endif

var
  TempHelper: String;
  HelperResult, InstalledRuntime: String;
  HelperStop: String;
  Prepared, Installed, RolledBack: Boolean;
  FailureExitCode: Integer;
  FailureMessage: String;
  OperatorPage: TInputQueryWizardPage;
  { Runtime check page. It exists only in interactive setup, so silent runs keep these nil. }
  RuntimePage: TWizardPage;
  RtCheckButton: TNewButton;
  RtInstalledKey, RtInstalledValue, RtAppValue, RtUsesKey, RtUsesValue, RtAddsKey, RtAddsValue,
    RtKeepsKey, RtKeepsValue, RtDownloadKey, RtDownloadValue, RtNoteKey, RtNoteValue: TNewStaticText;
  RtKeyWidth: Integer;
  { Result of the last local scan. RtUsable follows the variant rule in DesktopRuntimePresent. }
  RtVersions: TArrayOfString;
  RtTenPatch, RtCurrent: Integer;
  RtUsable: Boolean;
  RtCurrentName, RtCurrentOwn: String;
  { Storage mode of the current private runtime. Empty for a new installation or the installed .NET. }
  RtKept: String;
#if Variant == "Offline"
  StorageKey: TNewStaticText;
  StorageCombo: TNewComboBox;
  Storage, ReviewedStorage: String;
  Extracting: Boolean;
#endif
#if Variant == "Lite"
  RtApproveBox: TNewCheckBox;
  RtApproveHint: TNewStaticText;
  RuntimeApproved: Boolean;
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

{ Runtime detection reads local folders and the registry only. It never installs, repairs or
  removes a runtime. A location that is not on a local drive letter is ignored so the check
  cannot open a network connection. }
function RuntimeRoot: String;
var
  Location: String;
begin
  Result := ExpandConstant('{commonpf64}\dotnet');
  if not RegQueryStringValue(HKLM32, 'SOFTWARE\dotnet\Setup\InstalledVersions\{#TargetArch}', 'InstallLocation', Location) then
    Exit;
  if Location = '' then
    Exit;
  if Copy(Location, 2, 2) = ':\' then
    Result := Location
  else
    Log('Ignored a .NET location outside local drives');
end;

function LatestPatch(const Root, Name, LibraryName: String): Integer;
var
  FindRec: TFindRec;
  Patch: Integer;
begin
  Result := -1;
  if FindFirst(AddBackslash(Root) + Name + '\10.0.*', FindRec) then
  begin
    try
      repeat
        Patch := StrToIntDef(Copy(FindRec.Name, 6, 32), -1);
        if ((FindRec.Attributes and FILE_ATTRIBUTE_DIRECTORY) <> 0) and
          (Patch > Result) and (FindRec.Name = '10.0.' + IntToStr(Patch)) and
          FileExists(AddBackslash(Root) + Name + '\' + FindRec.Name + '\' + LibraryName) then
          Result := Patch;
      until not FindNext(FindRec);
    finally
      FindClose(FindRec);
    end;
  end;
end;

{ An x64 desktop runtime can coexist with Arm64. Check the native host as well
  as the architecture-specific registry location before selecting shared mode. }
function NativeHost(const Path: String): Boolean;
var
  Image: AnsiString;
  Offset, Machine: Integer;
  Size: Int64;
begin
  Result := False;
  if not FileSize64(Path, Size) then Exit;
  if (Size < 70) or (Size > 8388608) then Exit;
  if not LoadStringFromFile(Path, Image) then Exit;
  if Length(Image) < 70 then Exit;
  if (Ord(Image[1]) <> 77) or (Ord(Image[2]) <> 90) or (Ord(Image[64]) <> 0) then Exit;
  Offset := Ord(Image[61]) + 256 * Ord(Image[62]) + 65536 * Ord(Image[63]);
  if (Offset < 64) or (Offset > Length(Image) - 6) then Exit;
  if (Ord(Image[Offset+1]) <> 80) or (Ord(Image[Offset+2]) <> 69) or
     (Ord(Image[Offset+3]) <> 0) or (Ord(Image[Offset+4]) <> 0) then Exit;
  Machine := Ord(Image[Offset+5]) + 256 * Ord(Image[Offset+6]);
#if TargetArch == "arm64"
  Result := Machine = $AA64;
#else
  Result := Machine = $8664;
#endif
end;

function RuntimeRootPresent(const Root: String): Boolean;
var
  Desktop, Core, Host: Integer;
  DesktopDir, CoreDir: String;
begin
  Result := False;
  if Root = '' then Exit;
  Desktop := LatestPatch(Root, 'shared\Microsoft.WindowsDesktop.App', 'PresentationFramework.dll');
  Core := LatestPatch(Root, 'shared\Microsoft.NETCore.App', 'coreclr.dll');
  Host := LatestPatch(Root, 'host\fxr', 'hostfxr.dll');
  { WindowsDesktop requires its matching .NETCore.App patch or a newer patch.
    Do not select shared mode after an interrupted runtime removal or update. }
  if (Desktop < 0) or (Core < Desktop) or (Host < 0) then Exit;
  if not NativeHost(AddBackslash(Root) + 'host\fxr\10.0.' + IntToStr(Host) + '\hostfxr.dll') then Exit;
#if Variant == "Offline"
  if (Desktop < BundledPatch) or (Host < BundledPatch) then Exit;
#endif
  DesktopDir := AddBackslash(Root) + 'shared\Microsoft.WindowsDesktop.App\10.0.' + IntToStr(Desktop) + '\';
  CoreDir := AddBackslash(Root) + 'shared\Microsoft.NETCore.App\10.0.' + IntToStr(Core) + '\';
  Result := FileExists(DesktopDir + 'Microsoft.WindowsDesktop.App.runtimeconfig.json') and
    FileExists(DesktopDir + 'Microsoft.WindowsDesktop.App.deps.json') and
    FileExists(DesktopDir + 'System.Windows.Forms.dll') and FileExists(DesktopDir + 'PresentationCore.dll') and
    FileExists(DesktopDir + 'WindowsBase.dll') and FileExists(CoreDir + 'hostpolicy.dll') and
    FileExists(CoreDir + 'System.Private.CoreLib.dll') and FileExists(CoreDir + 'Microsoft.NETCore.App.deps.json');
end;

{ Lite accepts any .NET 10 patch. Offline reuses one only if it is at least the bundled patch. }
function DesktopRuntimePresent: Boolean;
begin
  Result := RuntimeRootPresent(RuntimeRoot);
end;

{ Sort key for display, so 8.0.11 comes before 10.0.2. }
function VersionKey(Value: String): String;
var
  I, N: Integer;
  Part: String;
begin
  Result := '';
  for I := 1 to 3 do
  begin
    N := 0;
    while N < Length(Value) do
    begin
      if (Value[N + 1] < '0') or (Value[N + 1] > '9') then Break;
      N := N + 1;
    end;
    Part := Copy(Value, 1, N);
    Delete(Value, 1, N);
    while Length(Part) < 10 do Part := '0' + Part;
    Result := Result + Part;
    if Copy(Value, 1, 1) <> '.' then Break;
    Delete(Value, 1, 1);
  end;
  Result := Result + '|' + Value;
end;

procedure SortVersions(var List: TArrayOfString);
var
  I, J: Integer;
  Item: String;
begin
  for I := 1 to GetArrayLength(List) - 1 do
  begin
    Item := List[I];
    J := I - 1;
    while J >= 0 do
    begin
      if VersionKey(List[J]) <= VersionKey(Item) then Break;
      List[J + 1] := List[J];
      J := J - 1;
    end;
    List[J + 1] := Item;
  end;
end;

{ Storage mode of one installed program file. An unknown answer uses the default private mode,
  and the helper still verifies every file and skips compression where it is unavailable. }
type
  TWofFileInfo = record
    Algorithm: DWORD;
    Flags: DWORD;
  end;

function WofIsExternalFile(Path: String; var Compressed: BOOL; var Provider: DWORD;
  var Info: TWofFileInfo; var Bytes: DWORD): Integer;
  external 'WofIsExternalFile@{sys}\wofutil.dll stdcall delayload setuponly';

function ObservedStorage(const Path: String): String;
var
  Compressed: BOOL;
  Provider, Bytes: DWORD;
  Info: TWofFileInfo;
begin
  Result := 'unknown';
  if not FileExists(Path) then Exit;
  Compressed := False;
  Provider := 0;
  Info.Algorithm := 1;
  Info.Flags := 0;
  Bytes := 8;
  try
    if WofIsExternalFile(Path, Compressed, Provider, Info, Bytes) <> 0 then Exit;
  except
    Exit;
  end;
  if not Compressed then
    Result := 'none'
  else if (Provider = 2) and (Bytes >= 4) then
  begin
    if Info.Algorithm = 1 then Result := 'lzx'
    else if Info.Algorithm = 0 then Result := 'xpress4k';
  end;
end;

{ Use a default only for the next install choice, never as evidence of actual compression. }
function FileStorage(const Path: String): String;
begin
  Result := ObservedStorage(Path);
  if Result = 'unknown' then Result := 'lzx';
end;

function PairStorage(const Core, Desktop: String): String;
begin
  if (Core = 'unknown') or (Desktop = 'unknown') then Result := 'unknown'
  else if Core <> Desktop then Result := 'mixed'
  else Result := Core;
end;

{ Reads the mode that the setup helper recorded beside an uncompressed backup. }
function RecordedStorage(const FileName: String): String;
var
  Note: AnsiString;
begin
  Result := 'none';
  if not LoadStringFromFile(FileName, Note) then Exit;
  Result := Lowercase(Trim(String(Note)));
  if (Result <> 'lzx') and (Result <> 'xpress4k') then Result := 'none';
end;

function AppFolder: String;
begin
  Result := ExpandConstant('{commonpf64}\WinAutoTask');
end;

{ An interrupted update leaves the previous version only in its pending backup. Returns the
  installed folder normally, and an empty string if the interrupted setup was a first install. }
function PreviousAppFolder: String;
var
  Pending: AnsiString;
  Name, Backup: String;
  I: Integer;
begin
  Result := AppFolder;
  Backup := ExpandConstant('{commonappdata}\WinAutoTask\Backup\');
  if not LoadStringFromFile(Backup + 'pending', Pending) then Exit;
  Name := Trim(String(Pending));
  if (Length(Name) < 16) or (Length(Name) > 24) then Exit;
  for I := 1 to Length(Name) do
    if Pos(Name[I], '0123456789TZ-') = 0 then Exit;
  if not DirExists(Backup + Name) then Exit;
  Result := '';
  if DirExists(Backup + Name + '\App') then
    Result := Backup + Name + '\App';
end;

{ Version of the program files in a folder, or an empty string. The uninstall entry is not used here,
  because an update that was rolled back leaves its newer version there. }
function AppVersionIn(const Dir: String): String;
var
  Json: AnsiString;
  Text: String;
  P: Integer;
begin
  Result := '';
  if not LoadStringFromFile(AddBackslash(Dir) + 'WinAutoTask.Service.deps.json', Json) then Exit;
  Text := String(Json);
  P := Pos('"WinAutoTask.Service/', Text);
  if P = 0 then Exit;
  Text := Copy(Text, P + 21, 65);
  Result := Copy(Text, 1, Pos('"', Text) - 1);
end;

{ Takes the text before the next dot. }
function NextPart(var Rest: String): String;
var
  P: Integer;
begin
  P := Pos('.', Rest);
  if P = 0 then P := Length(Rest) + 1;
  Result := Copy(Rest, 1, P - 1);
  Delete(Rest, 1, P);
end;

{ 1 for a number, 2 for a word and 0 for text that a semantic version cannot contain. }
function PartKind(const Part: String): Integer;
var
  I: Integer;
begin
  Result := 0;
  if Part = '' then Exit;
  Result := 1;
  for I := 1 to Length(Part) do
    if Pos(Part[I], '0123456789') = 0 then
    begin
      Result := 2;
      if Pos(Lowercase(Part[I]), 'abcdefghijklmnopqrstuvwxyz-') = 0 then
      begin
        Result := 0;
        Exit;
      end;
    end;
  if (Result = 1) and (Length(Part) > 1) and (Part[1] = '0') then Result := 0;
end;

function SplitRelease(const Value: String; var Core, Labels: String): Boolean;
var
  P, I: Integer;
  Rest: String;
begin
  Core := Value;
  Labels := '';
  P := Pos('-', Value);
  if P > 0 then
  begin
    Core := Copy(Value, 1, P - 1);
    Labels := Copy(Value, P + 1, Length(Value));
  end;
  Result := (P = 0) or (Labels <> '');
  Rest := Core;
  for I := 1 to 3 do
    if PartKind(NextPart(Rest)) <> 1 then Result := False;
  if Rest <> '' then Result := False;
  Rest := Labels;
  while Rest <> '' do
    if PartKind(NextPart(Rest)) = 0 then Result := False;
end;

{ Numbers come before words, and the longer of two numbers is larger. }
function CompareParts(A, B: String): Integer;
var
  Left, Right: String;
begin
  Result := 0;
  while (Result = 0) and ((A <> '') or (B <> '')) do
  begin
    Left := NextPart(A);
    Right := NextPart(B);
    Result := PartKind(Left) - PartKind(Right);
    if (Result = 0) and (PartKind(Left) = 1) then Result := Length(Left) - Length(Right);
    if Result = 0 then Result := CompareStr(Left, Right);
  end;
end;

{ Semantic version order, so beta.9 comes before beta.10 and a beta before its release. Matches
  SetupVersion in the setup helper. Returns 0 when either version is not recognized. }
function CompareReleases(const A, B: String): Integer;
var
  CoreA, CoreB, LabelsA, LabelsB: String;
begin
  Result := 0;
  if not SplitRelease(A, CoreA, LabelsA) or not SplitRelease(B, CoreB, LabelsB) then Exit;
  Result := CompareParts(CoreA, CoreB);
  if (Result <> 0) or (LabelsA = LabelsB) then Exit;
  if LabelsA = '' then Result := 1
  else if LabelsB = '' then Result := -1
  else Result := CompareParts(LabelsA, LabelsB);
end;

{ Why this installer may not replace the installed version, or an empty string. An unknown version
  is not blocked. The setup helper repeats the check before it changes anything. }
function DowngradeText: String;
var
  Current: String;
begin
  Result := '';
  if PreviousAppFolder = '' then Exit;
  Current := AppVersionIn(PreviousAppFolder);
  if CompareReleases(Current, '{#AppVersion}') <= 0 then Exit;
  Log('Blocked a downgrade from ' + Current + ' to {#AppVersion}');
  Result := FmtMessage(CustomMessage('DowngradeBlocked'), [Current, '{#AppVersion}']);
end;

{ Reads the runtime version recorded by the previous self-contained build, if any. }
function BundledVersionIn(const Dir: String): String;
var
  Json: AnsiString;
  Text: String;
  P, I: Integer;
begin
  Result := '';
  if not LoadStringFromFile(AddBackslash(Dir) + 'WinAutoTask.Service.runtimeconfig.json', Json) then Exit;
  Text := String(Json);
  P := Pos('"Microsoft.NETCore.App"', Text);
  if P = 0 then Exit;
  Text := Copy(Text, P, 300);
  P := Pos('"version"', Text);
  if P = 0 then Exit;
  Text := Copy(Text, P + 9, 40);
  P := Pos('"', Text);
  if P = 0 then Exit;
  I := P + 1;
  while I <= Length(Text) do
  begin
    if ((Text[I] < '0') or (Text[I] > '9')) and (Text[I] <> '.') then Break;
    I := I + 1;
  end;
  if (I > P + 1) and (Copy(Text, I, 1) = '"') then
    Result := Copy(Text, P + 1, I - P - 1);
end;

procedure ScanCurrentApp;
var
  Version, Folder: String;
begin
  RtCurrent := AppNone;
  RtCurrentName := 'WinAutoTask';
  RtCurrentOwn := '';
  RtKept := '';
  Folder := PreviousAppFolder;
  if Folder = '' then Exit;
  if not FileExists(AddBackslash(Folder) + 'WinAutoTask.Service.exe') then Exit;
  if RegQueryStringValue(HKLM64, UninstallKey, 'DisplayVersion', Version) then
    if (Version <> '') and (Length(Version) <= 40) then
      RtCurrentName := 'WinAutoTask ' + Version;
  if FileExists(AddBackslash(Folder) + 'coreclr.dll') then
  begin
    RtCurrent := AppBundled;
    RtCurrentOwn := BundledVersionIn(Folder);
    if CompareText(Folder, AppFolder) = 0 then
      RtKept := FileStorage(AddBackslash(Folder) + 'System.Private.CoreLib.dll')
    else
      RtKept := RecordedStorage(AddBackslash(ExtractFileDir(Folder)) + 'storage');
  end
  else
    RtCurrent := AppShared;
end;

{ Lists every native Desktop Runtime for display, including other major versions such as 8. }
procedure ScanRuntimes;
var
  Root, Dir, List: String;
  FindRec: TFindRec;
  Count, Patch, I: Integer;
begin
  Root := RuntimeRoot;
  Dir := AddBackslash(Root) + 'shared\Microsoft.WindowsDesktop.App\';
  SetArrayLength(RtVersions, 0);
  RtTenPatch := -1;
  Count := 0;
  if FindFirst(Dir + '*', FindRec) then
  begin
    try
      repeat
        if ((FindRec.Attributes and FILE_ATTRIBUTE_DIRECTORY) <> 0) and (Count < 64) and
          (Copy(FindRec.Name, 1, 1) >= '0') and (Copy(FindRec.Name, 1, 1) <= '9') and
          FileExists(Dir + FindRec.Name + '\PresentationFramework.dll') then
        begin
          SetArrayLength(RtVersions, Count + 1);
          RtVersions[Count] := FindRec.Name;
          Count := Count + 1;
          if Copy(FindRec.Name, 1, 5) = '10.0.' then
          begin
            Patch := StrToIntDef(Copy(FindRec.Name, 6, 32), -1);
            if Patch > RtTenPatch then RtTenPatch := Patch;
          end;
        end;
      until not FindNext(FindRec);
    finally
      FindClose(FindRec);
    end;
  end;
  SortVersions(RtVersions);
  RtUsable := RuntimeRootPresent(Root);
  ScanCurrentApp;
  List := '';
  for I := 0 to Count - 1 do
    List := List + ' ' + RtVersions[I];
  if List = '' then List := ' none';
  Log('Desktop Runtime {#TargetArch} found:' + List + '. Usable: ' + IntToStr(Ord(RtUsable)) +
    '. Current app runtime: ' + IntToStr(RtCurrent));
end;

function TenText: String;
begin
  if RtTenPatch >= 0 then
    Result := '10.0.' + IntToStr(RtTenPatch)
  else
    Result := '10';
end;

function JoinVersions(OtherMajorsOnly: Boolean): String;
var
  I: Integer;
begin
  Result := '';
  for I := 0 to GetArrayLength(RtVersions) - 1 do
  begin
    if OtherMajorsOnly and (Copy(RtVersions[I], 1, 3) = '10.') then Continue;
    if Result <> '' then Result := Result + ', ';
    Result := Result + RtVersions[I];
  end;
end;

function InstalledText: String;
begin
  if GetArrayLength(RtVersions) = 0 then
    Result := CustomMessage('RtNoneFound')
  else
    Result := FmtMessage(CustomMessage('RtFound'), [JoinVersions(False)]);
end;

function CurrentAppText: String;
begin
  Result := '';
  if RtCurrent = AppShared then
    Result := FmtMessage(CustomMessage('RtAppShared'), [RtCurrentName])
  else if RtCurrent = AppBundled then
    Result := FmtMessage(CustomMessage('RtAppBundled'), [RtCurrentName, Trim('.NET ' + RtCurrentOwn)]);
end;

function AddNote(const Notes, Note: String): String;
begin
  if Notes = '' then
    Result := Note
  else
    Result := Notes + ' ' + Note;
end;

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

{ The wizard choice, or /Storage when the wizard is silent or the option was given. Without
  either, an update keeps the current private runtime and its mode. Everything else is automatic. }
function StorageChoice: String;
begin
  Result := Lowercase(ExpandConstant('{param:Storage|}'));
  if Result = '' then Result := RtKept;
  if Result = '' then Result := 'auto';
  if StorageCombo = nil then Exit;
  if not StorageCombo.Enabled then Exit;
  case StorageCombo.ItemIndex of
    0: Result := 'auto';
    1: Result := 'lzx';
    2: Result := 'xpress4k';
    3: Result := 'none';
  end;
end;

function ResolveStorage(const Choice: String; Usable: Boolean): String;
begin
  Result := Choice;
  if Result = 'auto' then
  begin
    if Usable then Result := 'shared' else Result := 'lzx';
  end
  else if (Result <> 'lzx') and (Result <> 'xpress4k') and (Result <> 'none') then
    Result := '';
end;

function StorageMode: String;
begin
  Result := ResolveStorage(StorageChoice, DesktopRuntimePresent);
end;

function CompressionText(const Mode: String): String;
begin
  if Mode = 'xpress4k' then
    Result := CustomMessage('RtXpress')
  else if Mode = 'none' then
    Result := CustomMessage('RtNoCompression')
  else
    Result := CustomMessage('RtLzx');
end;
#endif

{ Runs before the wizard, any download and any change to the installed version. }
function InitializeSetup: Boolean;
var
  Blocked: String;
begin
  Blocked := DowngradeText;
#if Variant == "Offline"
  if Blocked = '' then
  begin
    ScanCurrentApp;
    if StorageMode = '' then Blocked := CustomMessage('StorageInvalid');
  end;
#endif
  Result := Blocked = '';
  if not Result then SuppressibleMsgBox(Blocked, mbError, MB_OK, IDOK);
end;

{ Runtime check page. Each row is a short bold label followed by wrapped text. }
function RuntimeKey(const Name: String): TNewStaticText;
begin
  Result := TNewStaticText.Create(RuntimePage);
  Result.Parent := RuntimePage.Surface;
  Result.ShowAccelChar := False;
  Result.Font.Style := [fsBold];
  Result.Caption := CustomMessage(Name);
  if Result.Width + ScaleX(12) > RtKeyWidth then
    RtKeyWidth := Result.Width + ScaleX(12);
end;

function RuntimeValue: TNewStaticText;
begin
  Result := TNewStaticText.Create(RuntimePage);
  Result.Parent := RuntimePage.Surface;
  Result.ShowAccelChar := False;
  Result.AutoSize := False;
  Result.WordWrap := True;
  Result.Anchors := [akLeft, akTop, akRight];
end;

function PlaceRow(Key, Value: TNewStaticText; ALeft, AWidth, ATop, AGap: Integer): Integer;
begin
  Result := ATop;
  Value.Visible := Value.Caption <> '';
  if Key <> nil then Key.Visible := Value.Visible;
  if not Value.Visible then Exit;
  if Key <> nil then Key.Top := ATop;
  Value.Left := ALeft;
  Value.Top := ATop;
  Value.Width := AWidth;
  Value.AdjustHeight;
  Result := ATop + Value.Height + AGap;
end;

function LayoutRuntimePage(Gap, GroupGap: Integer): Integer;
var
  X, W, Narrow, Y: Integer;
begin
  X := RtKeyWidth;
  W := RuntimePage.SurfaceWidth - X;
  RtCheckButton.Left := RuntimePage.SurfaceWidth - RtCheckButton.Width;
  RtCheckButton.Top := 0;
  Narrow := RtCheckButton.Left - ScaleX(8) - X;
  Y := PlaceRow(RtInstalledKey, RtInstalledValue, X, Narrow, ScaleY(4), 0);
  Y := PlaceRow(nil, RtAppValue, X, Narrow, Y, 0);
  if Y < RtCheckButton.Height then Y := RtCheckButton.Height;
  Y := Y + GroupGap;
#if Variant == "Offline"
  StorageCombo.Left := X;
  StorageCombo.Top := Y;
  StorageCombo.Width := W;
  StorageKey.Top := Y + (StorageCombo.Height - StorageKey.Height) div 2;
  Y := Y + StorageCombo.Height + GroupGap;
#endif
  Y := PlaceRow(RtUsesKey, RtUsesValue, X, W, Y, Gap);
  Y := PlaceRow(RtAddsKey, RtAddsValue, X, W, Y, Gap);
  Y := PlaceRow(RtKeepsKey, RtKeepsValue, X, W, Y, Gap);
  Y := PlaceRow(RtDownloadKey, RtDownloadValue, X, W, Y, Gap);
#if Variant == "Lite"
  { The approval sits right under the download it approves. }
  RtApproveBox.Visible := not RtUsable;
  if RtApproveBox.Visible then
  begin
    RtApproveBox.Left := X;
    RtApproveBox.Top := Y;
    RtApproveBox.Width := W;
    Y := Y + RtApproveBox.Height + Gap;
  end;
  Y := PlaceRow(nil, RtApproveHint, X, W, Y, Gap);
#endif
  Result := PlaceRow(RtNoteKey, RtNoteValue, X, W, Y, 0);
end;

procedure RefreshRuntimePage;
var
  Notes, Others: String;
#if Variant == "Offline"
  Choice, Mode: String;
  Index: Integer;
#endif
begin
  if RuntimePage = nil then Exit;
  RtInstalledValue.Caption := InstalledText;
  RtAppValue.Caption := CurrentAppText;
  Others := JoinVersions(True);
  if Others <> '' then Others := '.NET ' + Others;
  Notes := '';
  RtUsesValue.Caption := '';
  if RtUsable then
    RtUsesValue.Caption := FmtMessage(CustomMessage('RtUsesInstalled'), [TenText]);
  RtKeepsValue.Caption := '';
  if GetArrayLength(RtVersions) > 0 then
    RtKeepsValue.Caption := CustomMessage('RtKeepsAll');
#if Variant == "Lite"
  RtDownloadValue.Caption := CustomMessage('RtDownloadNone');
  RtApproveHint.Caption := '';
  if RtUsable then
  begin
    RtAddsValue.Caption := CustomMessage('RtAddsAppOnly');
    if RtTenPatch < StrToIntDef(Copy(TargetRuntime, 6, 8), -1) then
      Notes := AddNote(Notes, FmtMessage(CustomMessage('RtNoteNewerPatch'), [TargetRuntime]));
  end
  else
  begin
    RtAddsValue.Caption := FmtMessage(CustomMessage('RtAddsDownload'), [TargetRuntime]);
    RtDownloadValue.Caption := FmtMessage(CustomMessage('RtDownloadFrom'), [RuntimeHost]);
    if not RtApproveBox.Checked then
      RtApproveHint.Caption := CustomMessage('RtApproveHint');
    if RtTenPatch >= 0 then
      Notes := AddNote(Notes, CustomMessage('RtNoteIncomplete'))
    else if Others <> '' then
      Notes := AddNote(Notes, FmtMessage(CustomMessage('RtNoteOtherMajor'), [Others]));
  end;
  if RtCurrent = AppBundled then
  begin
    Notes := AddNote(Notes, CustomMessage('RtNoteRemovesOwn'));
    Notes := AddNote(Notes, CustomMessage('RtNoteSpace'));
  end;
#else
  { Keep the automatic entry in step with the latest scan, then describe the live choice. }
  Index := StorageCombo.ItemIndex;
  if RtUsable then
    StorageCombo.Items.Strings[0] := FmtMessage(CustomMessage('StorageAutoShared'), [TenText])
  else
    StorageCombo.Items.Strings[0] := CustomMessage('StorageAutoLzx');
  StorageCombo.ItemIndex := Index;
  Choice := StorageChoice;
  Mode := ResolveStorage(Choice, RtUsable);
  RtDownloadValue.Caption := CustomMessage('RtDownloadOffline');
  if Mode = 'shared' then
  begin
    RtAddsValue.Caption := CustomMessage('RtAddsAppOnly');
    if RtCurrent = AppBundled then
      Notes := AddNote(Notes, CustomMessage('RtNoteRemovesOwn'));
  end
  else
  begin
    RtUsesValue.Caption := '';
    RtAddsValue.Caption := FmtMessage(CustomMessage('RtAddsBundled'), [BundledRuntime, CompressionText(Mode)]);
    if RtUsable then
      Notes := AddNote(Notes, FmtMessage(CustomMessage('RtNoteNotUsed'), [TenText]))
    else if RtTenPatch >= BundledPatch then
      Notes := AddNote(Notes, CustomMessage('RtNoteIncomplete'))
    else if (RtTenPatch >= 0) and (Choice = 'auto') then
      Notes := AddNote(Notes, FmtMessage(CustomMessage('RtNoteOlder'), [TenText, BundledRuntime]))
    else if (RtTenPatch < 0) and (Others <> '') then
      Notes := AddNote(Notes, FmtMessage(CustomMessage('RtNoteOtherMajor'), [Others]));
    if StorageCombo.Enabled and (Choice = RtKept) then
      Notes := AddNote(Notes, CustomMessage('RtNoteKept'))
    else if Mode <> 'none' then
      Notes := AddNote(Notes, CustomMessage('RtNoteNtfs'));
  end;
  if RtCurrent <> AppNone then
    Notes := AddNote(Notes, CustomMessage('RtNoteSpace'));
  if not StorageCombo.Enabled then
    Notes := AddNote(Notes, CustomMessage('RtNoteFixed'));
#endif
  RtNoteValue.Caption := Notes;
  if LayoutRuntimePage(ScaleY(6), ScaleY(12)) > RuntimePage.SurfaceHeight then
    if LayoutRuntimePage(ScaleY(2), ScaleY(6)) > RuntimePage.SurfaceHeight then
      Log('Runtime check text is taller than the page');
end;

procedure UpdateRuntimeNext;
begin
#if Variant == "Lite"
  { Next stays off until .NET 10 is present or the download is allowed. }
  if RuntimePage = nil then Exit;
  if WizardForm.CurPageID = RuntimePage.ID then
    WizardForm.NextButton.Enabled := RtUsable or RtApproveBox.Checked;
#endif
end;

{ Keyboard users land on the approval when Next is unavailable. }
procedure FocusRuntimeApproval;
begin
#if Variant == "Lite"
  if WizardForm.NextButton.Enabled then Exit;
  if RtApproveBox.Visible and RtApproveBox.CanFocus then
    WizardForm.ActiveControl := RtApproveBox;
#endif
end;

procedure RuntimeCheckAgainClick(Sender: TObject);
begin
  ScanRuntimes;
  RefreshRuntimePage;
  UpdateRuntimeNext;
end;

procedure RuntimeOptionChange(Sender: TObject);
begin
  RefreshRuntimePage;
  UpdateRuntimeNext;
end;

#if Variant == "Offline"
function StorageIndex(const Mode: String): Integer;
begin
  Result := 0;
  if Mode = 'lzx' then Result := 1
  else if Mode = 'xpress4k' then Result := 2
  else if Mode = 'none' then Result := 3;
end;
#endif

procedure CreateRuntimePage;
#if Variant == "Offline"
var
  Choice: String;
#endif
begin
  ScanCurrentApp;
  RuntimePage := CreateCustomPage(wpLicense, CustomMessage('RtTitle'), CustomMessage('RtWhy'));
  RtCheckButton := TNewButton.Create(RuntimePage);
  RtCheckButton.Parent := RuntimePage.Surface;
  RtCheckButton.Caption := CustomMessage('RtCheckAgain');
  RtCheckButton.Width := WizardForm.CalculateButtonWidth([RtCheckButton.Caption]);
  RtCheckButton.Height := ScaleY(23);
  RtCheckButton.Anchors := [akTop, akRight];
  RtCheckButton.OnClick := @RuntimeCheckAgainClick;
  RtKeyWidth := 0;
  RtInstalledKey := RuntimeKey('RtKeyInstalled');
  RtInstalledValue := RuntimeValue;
  RtAppValue := RuntimeValue;
#if Variant == "Offline"
  { The label is created right before the list so screen readers use it as the name. }
  StorageKey := RuntimeKey('RtKeyStorage');
  StorageCombo := TNewComboBox.Create(RuntimePage);
  StorageCombo.Parent := RuntimePage.Surface;
  StorageCombo.Style := csDropDownList;
  StorageCombo.Anchors := [akLeft, akTop, akRight];
  StorageCombo.Items.Add(CustomMessage('StorageAutoLzx'));
  StorageCombo.Items.Add(CustomMessage('StorageLzx'));
  StorageCombo.Items.Add(CustomMessage('StorageXpress'));
  StorageCombo.Items.Add(CustomMessage('StorageNone'));
  Choice := Lowercase(ExpandConstant('{param:Storage|}'));
  { An update starts on the current mode. The user can still pick another entry. }
  if Choice = '' then
    StorageCombo.ItemIndex := StorageIndex(RtKept)
  else
    StorageCombo.ItemIndex := StorageIndex(Choice);
  { An explicit /Storage stays in charge. The page still explains what it means. }
  StorageCombo.Enabled := Choice = '';
  StorageCombo.OnChange := @RuntimeOptionChange;
#endif
  RtUsesKey := RuntimeKey('RtKeyUses');
  RtUsesValue := RuntimeValue;
  RtAddsKey := RuntimeKey('RtKeyAdds');
  RtAddsValue := RuntimeValue;
  RtKeepsKey := RuntimeKey('RtKeyKeeps');
  RtKeepsValue := RuntimeValue;
  RtDownloadKey := RuntimeKey('RtKeyDownload');
  RtDownloadValue := RuntimeValue;
#if Variant == "Lite"
  RtApproveBox := TNewCheckBox.Create(RuntimePage);
  RtApproveBox.Parent := RuntimePage.Surface;
  RtApproveBox.Caption := FmtMessage(CustomMessage('RtApprove'), [TargetRuntime]);
  RtApproveBox.Height := ScaleY(17);
  RtApproveBox.Anchors := [akLeft, akTop, akRight];
  { Interactive installs require an explicit choice. /DownloadRuntime is for silent setup. }
  RtApproveBox.Checked := False;
  RtApproveBox.OnClick := @RuntimeOptionChange;
  RtApproveHint := RuntimeValue;
#endif
  RtNoteKey := RuntimeKey('RtKeyNote');
  RtNoteValue := RuntimeValue;
  if RtKeyWidth > RuntimePage.SurfaceWidth div 3 then
    RtKeyWidth := RuntimePage.SurfaceWidth div 3;
  ScanRuntimes;
  RefreshRuntimePage;
end;

procedure InitializeWizard;
var
  UserName, Domain: String;
  AfterID: Integer;
begin
#if Variant == "Lite"
  if not WizardSilent then
  begin
    RuntimeDownloadPage := CreateDownloadPage(CustomMessage('RuntimeTitle'), CustomMessage('RuntimeDownload'), nil);
    RuntimeDownloadPage.ShowBaseNameInsteadOfUrl := True;
    RuntimeProgress := CreateOutputMarqueeProgressPage(CustomMessage('RuntimeTitle'), CustomMessage('RuntimeNext'));
  end;
#endif
  if not WizardSilent then
    CreateRuntimePage;
#if Variant == "Offline"
  Storage := StorageMode;
#endif
  { An interactive installation can also specify /Operator. }
  if WizardSilent or (Trim(ExpandConstant('{param:Operator|}')) <> '') then
    Exit;
  AfterID := wpLicense;
  if RuntimePage <> nil then
    AfterID := RuntimePage.ID;
  OperatorPage := CreateInputQueryPage(AfterID, CustomMessage('OperatorTitle'),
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
  if RuntimePage <> nil then
    if CurPageID = RuntimePage.ID then
    begin
      { Check once more, in case .NET changed while the page was open. }
      ScanRuntimes;
      RefreshRuntimePage;
#if Variant == "Lite"
      Result := RtUsable or RtApproveBox.Checked;
      RuntimeApproved := Result and not RtUsable;
      UpdateRuntimeNext;
      FocusRuntimeApproval;
#endif
      Exit;
    end;
  if OperatorPage = nil then Exit;
  if CurPageID <> OperatorPage.ID then Exit;
  Result := (Pos('\', ChosenAccount) > 1) and (Pos('\', ChosenAccount) < Length(ChosenAccount))
    and (Pos('"', ChosenAccount) = 0) and (Length(ChosenAccount) <= 256);
  if Result then Result := IsUserAccount(ChosenAccount);
  if not Result then
    MsgBox(CustomMessage('InvalidOperator'), mbError, MB_OK);
end;

function BackButtonClick(CurPageID: Integer): Boolean;
begin
  Result := True;
  { The runtime page may have turned Next off. Leave it usable on the previous page. }
  if RuntimePage <> nil then
    if CurPageID = RuntimePage.ID then
      WizardForm.NextButton.Enabled := True;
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

{ Copies helper output to the setup log and remembers its single result line. }
procedure HelperOutput(const S: String; const Error, FirstLine: Boolean);
begin
  Log(S);
  if Pos(' Service stop: review.', S) > 0 then
    HelperStop := 'review'
  else if Pos(' Service stop: preserved.', S) > 0 then
    HelperStop := 'preserved';
  if Pos(' Result: app=', S) > 0 then
    HelperResult := S + ' ';
end;

function RunHelper(const Exe, Args: String; var Code: Integer): Boolean;
begin
  Result := False;
  Code := -1;
  HelperResult := '';
  HelperStop := '';
  Log('Running WinAutoTask setup helper');
  if not FileExists(Exe) then
  begin
    Log('WinAutoTask helper is missing: ' + Exe);
    Exit;
  end;
  if not ExecAndLogOutput(Exe, Args, ExtractFileDir(Exe), SW_HIDE, ewWaitUntilTerminated, Code, @HelperOutput) then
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
  Result := '';
  if Code = 5 then
    Result := DowngradeText;
  if Result <> '' then Exit;
  if Code < 0 then
    Result := CustomMessage('HelperMissing')
  else if Code = 2 then
    Result := FmtMessage(CustomMessage('HelperReview'), [SetupLogPath])
  else if Code = 4 then
    Result := CustomMessage('HelperElevation')
  else
    Result := FmtMessage(CustomMessage('HelperFailed'), [IntToStr(Code), SetupLogPath]);
end;

function ResultWord(const Name: String): String;
var
  P: Integer;
begin
  Result := '';
  P := Pos(' ' + Name + '=', HelperResult);
  if P = 0 then Exit;
  Result := Copy(HelperResult, P + Length(Name) + 2, 40);
  Result := Copy(Result, 1, Pos(' ', Result) - 1);
end;

function ServiceStopText: String;
begin
  Result := '';
  if ResultWord('service') <> 'stopped' then Exit;
  if HelperStop = 'review' then Result := CustomMessage('StopReview')
  else if HelperStop = 'preserved' then Result := CustomMessage('StopPreserved');
end;

{ What the last helper step left behind, in the user's language. Empty when no version was
  installed before, or when the helper reported nothing. }
function OutcomeText: String;
var
  App, Automation: String;
begin
  Result := '';
  if HelperResult = '' then Exit;
  App := ResultWord('app');
  Automation := ResultWord('automation');
  if (App = 'restored') or (App = 'unchanged') then
  begin
    Result := ServiceStopText;
    if Result <> '' then Exit;
    if Automation = 'none' then Exit;
    if ResultWord('service') = 'stopped' then
      Result := CustomMessage('OutcomeStopped')
    else if Automation = 'paused' then
      Result := CustomMessage('OutcomePaused')
    else if Automation = 'unchanged' then
      Result := CustomMessage('OutcomeUnchanged');
  end
  else if App = 'not-installed' then
    Exit;
  if Result = '' then
    Result := CustomMessage('OutcomeUnverified');
end;

function WithOutcome(const Reason: String): String;
begin
  Result := Reason;
  if OutcomeText <> '' then
    Result := Reason + #13#10#13#10 + OutcomeText;
end;

{ Only a change between WinAutoTask's own runtime and the installed one needs an explanation. }
function RuntimeChange(ToShared: Boolean): String;
begin
  Result := '';
  if ToShared and (RtCurrent = AppBundled) then
    Result := CustomMessage('ReadyToShared');
#if Variant == "Offline"
  if not ToShared and (RtCurrent = AppShared) then
    Result := CustomMessage('ReadyToOwn');
#endif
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
  { A caller such as PowerShell 7 may pass module paths incompatible with Windows PowerShell. }
  Command := '$ErrorActionPreference = ''Stop''; $env:PSModulePath = $PSHOME + ''\Modules''; ' +
    'Import-Module ($PSHOME + ''\Modules\Microsoft.PowerShell.Security\Microsoft.PowerShell.Security.psd1''); ' +
    '$s = Microsoft.PowerShell.Security\Get-AuthenticodeSignature -LiteralPath ''' + Quoted + '''; ' +
    'if ($s.Status -eq ''Valid'' -and $s.SignerCertificate.Subject -match ''(^|, )O=Microsoft Corporation(,|$)'') { exit 0 } else { exit 1 }';
  Result := ExecAndLogOutput(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
    '-NoLogo -NoProfile -NonInteractive -Command "' + Command + '"', '', SW_HIDE, ewWaitUntilTerminated, Code, nil) and (Code = 0);
  Log(Format('Runtime signature check result: %d', [Code]));
end;

{ Downloads only with approval. Interactive approval comes from the runtime page, or from a
  prompt if .NET disappeared after that page. Silent approval needs /DownloadRuntime=yes. }
function EnsureDesktopRuntime: String;
var
  Approved: Boolean;
  Installer: String;
  Code: Integer;
begin
  Result := '';
  if DesktopRuntimePresent then
  begin
    Log('Using the installed .NET 10 Desktop Runtime');
    Exit;
  end;
  if WizardSilent then
    Approved := CompareText(ExpandConstant('{param:DownloadRuntime|no}'), 'yes') = 0
  else if RuntimeApproved then
    Approved := True
  else
    Approved := MsgBox(CustomMessage('RuntimeMissing'), mbConfirmation, MB_YESNO) = IDYES;
  if not Approved then
  begin
    Log('Runtime download not approved');
    Result := CustomMessage('RuntimeDeclined');
    Exit;
  end;
  Log('Runtime download approved');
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
    if DesktopRuntimePresent then Exit;
    { The bundle may already be registered with missing files. Never repair on
      a restart request, an error, or without the original installation consent. }
    if Code = 0 then
    begin
      Log('Runtime install returned 0 but detection failed. Attempting one repair.');
      if not WizardSilent then
      begin
        RuntimeProgress.SetText(CustomMessage('RuntimeRepairing'), CustomMessage('RuntimeWait'));
        RuntimeProgress.Animate;
      end;
      if (CompareText(GetSHA256OfFile(Installer), '{#RuntimeHash}') <> 0) or not HasMicrosoftSignature(Installer) then
      begin
        Result := CustomMessage('RuntimeUntrusted');
        Exit;
      end;
      if not Exec(Installer, '/repair /quiet /norestart', '', SW_SHOW, ewWaitUntilTerminated, Code) or
         ((Code <> 0) and (Code <> 3010) and (Code <> 1641)) then
      begin
        Result := FmtMessage(CustomMessage('RuntimeInstallFailed'), [IntToStr(Code)]);
        Exit;
      end;
      Log(Format('Runtime repair returned %d', [Code]));
    end;
    if not DesktopRuntimePresent then Result := CustomMessage('RuntimeNotReady');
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
  ScanRuntimes;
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
  { Safe either way. Automatic falls back to the bundled runtime if .NET 10 went away. }
  if (ReviewedStorage <> '') and (ReviewedStorage <> Storage) then
    Log('Installed .NET changed after the Ready page. Storage was ' + ReviewedStorage);
  Log('WinAutoTask storage: ' + Storage);
  if RuntimeChange(Storage = 'shared') <> '' then
    Log('WinAutoTask runtime changes. Previous private storage: ' + RtKept + '. New storage: ' + Storage);
  Extracting := True;
  try
#else
  if RuntimeChange(True) <> '' then
    Log('WinAutoTask runtime changes. Previous private storage: ' + RtKept + '. New storage: shared');
#endif
  try
    ExtractTemporaryFiles('{app}\*');
  except
    Result := FmtMessage(CustomMessage('ExtractFailed'), [GetExceptionMessage]);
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
    Result := WithOutcome(HelperFailureText(Code));
    Exit;
  end;
  Prepared := True;
end;

function InstalledRuntimeText: String;
var
  Root, Mode, Description: String;
begin
  Root := AddBackslash(AppFolder);
  if not FileExists(Root + 'coreclr.dll') then
  begin
    Log('Runtime result: runtime=shared compression=na');
    Result := CustomMessage('FinishedShared');
    Exit;
  end;
  Mode := PairStorage(ObservedStorage(Root + 'System.Private.CoreLib.dll'),
                      ObservedStorage(Root + 'PresentationFramework.dll'));
  Log('Runtime result: runtime=private compression=' + Mode);
  if Mode = 'lzx' then Description := 'LZX'
  else if Mode = 'xpress4k' then Description := 'XPRESS4K'
  else if Mode = 'none' then Description := CustomMessage('RtNoCompression')
  else if Mode = 'mixed' then Description := CustomMessage('FinishedPartial')
  else Description := CustomMessage('FinishedUnknown');
  Result := FmtMessage(CustomMessage('FinishedPrivate'), [Description]);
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
    InstalledRuntime := InstalledRuntimeText;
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
  if RolledBack and (OutcomeText <> '') then
    FailureMessage := WithOutcome(HelperFailureText(Code))
  else if RolledBack then
    FailureMessage := FmtMessage(CustomMessage('InstallRolledBack'), [HelperFailureText(Code)])
  else
  begin
    FailureExitCode := ExitInstallFailed + 1;
    FailureMessage := FmtMessage(CustomMessage('RollbackFailed'), [WithOutcome(HelperFailureText(RollbackCode))]);
  end;
  SuppressibleMsgBox(FailureMessage, mbCriticalError, MB_OK, IDOK);
end;

{ Rebuilt each time the Ready page opens, so it always matches the latest choices and scan. }
function UpdateReadyMemo(Space, NewLine, MemoUserInfoInfo, MemoDirInfo, MemoTypeInfo,
  MemoComponentsInfo, MemoGroupInfo, MemoTasksInfo: String): String;
var
  Account, Plan, Change: String;
begin
  Account := ChosenAccount;
  if Account = '' then
    Account := GetUserNameString;
  ScanRuntimes;
#if Variant == "Lite"
  if RtUsable then
    Plan := FmtMessage(CustomMessage('ReadyShared'), [TenText])
  else
    Plan := FmtMessage(CustomMessage('ReadyDownload'), [TargetRuntime]);
  Change := RuntimeChange(True);
#else
  Storage := ResolveStorage(StorageChoice, RtUsable);
  ReviewedStorage := Storage;
  Change := RuntimeChange(Storage = 'shared');
  if Storage = 'shared' then
    Plan := FmtMessage(CustomMessage('ReadyShared'), [TenText])
  else
    Plan := FmtMessage(CustomMessage('ReadyBundled'), [BundledRuntime, CompressionText(Storage)]);
#endif
  Result := '';
  if MemoDirInfo <> '' then
    Result := MemoDirInfo + NewLine + NewLine;
  Result := Result + CustomMessage('OperatorLabel') + NewLine + Space + Account + NewLine + NewLine +
    CustomMessage('ReadyRuntime') + NewLine + Space + Plan + NewLine + Space + CustomMessage('ReadyKeeps');
  if Change <> '' then
  begin
    StringChangeEx(Change, #13#10, NewLine + Space, True);
    Result := Result + NewLine + Space + Change;
  end;
end;

procedure CurPageChanged(CurPageID: Integer);
var
  Guidance: String;
begin
  if RuntimePage <> nil then
    if CurPageID = RuntimePage.ID then
    begin
      ScanRuntimes;
      RefreshRuntimePage;
      UpdateRuntimeNext;
      FocusRuntimeApproval;
    end;
  if CurPageID <> wpFinished then
    Exit;
  if Installed then
  begin
    Guidance := ServiceStopText;
    if Guidance = '' then Guidance := FmtMessage(CustomMessage('FinishedPaused'), [DataFolder]);
    WizardForm.FinishedLabel.Caption := InstalledRuntime + #13#10#13#10 + Guidance;
  end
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
  Text: String;
begin
  { Restores the backup when setup was cancelled or failed after the existing installation was prepared. }
  if Prepared and not Installed and (FailureExitCode = 0) then
  begin
    if RunHelper(TempHelper, 'rollback', Code) then
      Text := OutcomeText
    else
      Text := FmtMessage(CustomMessage('RollbackFailed'), [WithOutcome(HelperFailureText(Code))]);
    { Unattended setup reads the result line in the setup log instead. }
    if (Text <> '') and not WizardSilent then
      MsgBox(Text, mbInformation, MB_OK);
  end;
end;

{ Removal without .NET. After .NET 10 was removed, the setup helper of the shared layout cannot start,
  which would leave the service and tasks impossible to uninstall. This path uses only Windows APIs.
  It makes the helper's ownership checks first and stops before any file is removed if one fails. }
type
  TServiceState = record
    ServiceType: DWORD;
    CurrentState: DWORD;
    ControlsAccepted: DWORD;
    Win32ExitCode: DWORD;
    SpecificExitCode: DWORD;
    CheckPoint: DWORD;
    WaitHint: DWORD;
    ProcessId: DWORD;
    Flags: DWORD;
  end;

const
  ServiceName = 'WinAutoTask';
  ServiceKey = 'SYSTEM\CurrentControlSet\Services\WinAutoTask';
  TaskCheck = 0;
  TaskStop = 1;
  TaskDelete = 2;

var
  BuiltInRemoval: Boolean;

function OpenSCManager(Machine, Database: UINT_PTR; Access: DWORD): UINT_PTR;
  external 'OpenSCManagerW@advapi32.dll stdcall uninstallonly';
function OpenService(Manager: UINT_PTR; Name: String; Access: DWORD): UINT_PTR;
  external 'OpenServiceW@advapi32.dll stdcall uninstallonly';
function QueryServiceStatusEx(Service: UINT_PTR; Level: Integer; var State: TServiceState; Size: DWORD; var Needed: DWORD): BOOL;
  external 'QueryServiceStatusEx@advapi32.dll stdcall uninstallonly';
function ControlService(Service: UINT_PTR; Control: DWORD; var State: TServiceState): BOOL;
  external 'ControlService@advapi32.dll stdcall uninstallonly';
function DeleteService(Service: UINT_PTR): BOOL;
  external 'DeleteService@advapi32.dll stdcall uninstallonly';
function CloseServiceHandle(Handle: UINT_PTR): BOOL;
  external 'CloseServiceHandle@advapi32.dll stdcall uninstallonly';
function OpenProcess(Access: DWORD; Inherit: BOOL; Id: DWORD): UINT_PTR;
  external 'OpenProcess@kernel32.dll stdcall uninstallonly';
function EnumProcessIds(Buffer: String; Size: DWORD; var Written: DWORD): BOOL;
  external 'K32EnumProcesses@kernel32.dll stdcall uninstallonly';
function RemovalProcessId: DWORD;
  external 'GetCurrentProcessId@kernel32.dll stdcall uninstallonly';
function StopTicks: Int64;
  external 'GetTickCount64@kernel32.dll stdcall uninstallonly';
function WaitForSingleObject(Handle: UINT_PTR; Milliseconds: DWORD): DWORD;
  external 'WaitForSingleObject@kernel32.dll stdcall uninstallonly';
function CloseHandle(Handle: UINT_PTR): BOOL;
  external 'CloseHandle@kernel32.dll stdcall uninstallonly';
function GetFileAttributes(Path: String): DWORD;
  external 'GetFileAttributesW@kernel32.dll stdcall uninstallonly';

{ The .NET host failed before any helper code ran. The helper's own refusals are small positive codes
  and never lead here. The range is 0x80008081 to 0x800080A7. }
function HelperNeedsRuntime(Code: Integer): Boolean;
begin
  Result := (Code >= -2147450751) and (Code <= -2147450713);
end;

function ProgramPath(const Name: String): String;
begin
  Result := ExpandConstant('{app}\WinAutoTask.') + Name + '.exe';
end;

function SameFile(const A, B: String): Boolean;
begin
  Result := (A <> '') and (CompareText(ExpandFileName(A), ExpandFileName(B)) = 0);
end;

{ The executable of a service command line, with or without quotes and arguments. }
function CommandProgram(Command: String): String;
var
  P: Integer;
begin
  Result := '';
  Command := Trim(Command);
  if Copy(Command, 1, 1) = '"' then
  begin
    Delete(Command, 1, 1);
    P := Pos('"', Command);
    if P > 1 then Result := Copy(Command, 1, P - 1);
    Exit;
  end;
  P := Pos('.exe', Lowercase(Command));
  if P > 0 then Result := Copy(Command, 1, P + 3);
end;

{ Checks the path and its parents, like the setup helper. }
function LinkedPath(Path: String): Boolean;
var
  Attributes: DWORD;
begin
  Result := False;
  while Length(Path) > 3 do
  begin
    Attributes := GetFileAttributes(Path);
    if (Attributes <> $FFFFFFFF) and ((Attributes and $400) <> 0) then Result := True;
    Path := ExtractFileDir(Path);
  end;
end;

function LinkInside(const Dir: String): Boolean;
var
  FindRec: TFindRec;
begin
  Result := False;
  if not FindFirst(AddBackslash(Dir) + '*', FindRec) then Exit;
  try
    repeat
      if (FindRec.Name <> '.') and (FindRec.Name <> '..') then
      begin
        if (FindRec.Attributes and $400) <> 0 then
          Result := True
        else if (FindRec.Attributes and FILE_ATTRIBUTE_DIRECTORY) <> 0 then
          Result := LinkInside(AddBackslash(Dir) + FindRec.Name);
      end;
    until Result or not FindNext(FindRec);
  finally
    FindClose(FindRec);
  end;
end;

{ True when a service with our name exists. Raises an error when it runs another program. }
function OwnService: Boolean;
var
  Command: String;
begin
  Result := RegKeyExists(HKLM, ServiceKey);
  if not Result then Exit;
  if not RegQueryStringValue(HKLM, ServiceKey, 'ImagePath', Command) then Command := '';
  if not SameFile(CommandProgram(Command), ProgramPath('Service')) then
    RaiseException('Service WinAutoTask is registered for another program.');
end;

function ChildFolder(Parent: Variant; const Name: String; var Child: Variant): Boolean;
var
  Folders, Item: Variant;
  I, Count: Integer;
begin
  Result := False;
  Folders := Parent.GetFolders(0);
  Count := Folders.Count;
  for I := 1 to Count do
  begin
    Item := Folders.Item(I);
    if CompareText(Item.Name, Name) = 0 then
    begin
      Child := Item;
      Result := True;
      Exit;
    end;
  end;
end;

function TaskProgram(Task: Variant): String;
var
  Actions, Action: Variant;
begin
  Result := '';
  try
    Actions := Task.Definition.Actions;
    if Actions.Count = 0 then Exit;
    Action := Actions.Item(1);
    Result := Action.Path;
  except
    { Not a program action, so it is not one of ours. }
    Result := '';
  end;
end;

function TaskAuthor(Task: Variant): String;
begin
  try
    Result := Task.Definition.RegistrationInfo.Author;
  except
    Result := '';
  end;
end;

procedure StopOrDelete(Folder, Task: Variant; const Name: String; Step: Integer);
begin
  if Step = TaskCheck then Exit;
  { The health task would start the service again. }
  if (Step = TaskStop) and (CompareText(Name, 'Health') = 0) then Task.Enabled := False;
  if Task.State = 4 then Task.Stop(0);
  if Step = TaskDelete then Folder.DeleteTask(Name, 0);
end;

{ Visits only our own tasks. Raises an error when a task with one of our names runs another program. }
procedure VisitTasks(Step: Integer);
var
  Scheduler, Root, Folder, Schedules, Tasks, Task: Variant;
  I, Count: Integer;
  Name, Expected: String;
begin
  Scheduler := CreateOleObject('Schedule.Service');
  Scheduler.Connect;
  Root := Scheduler.GetFolder('\');
  if not ChildFolder(Root, 'WinAutoTask', Folder) then Exit;
  if (Step = TaskDelete) and ChildFolder(Folder, 'Schedules', Schedules) then
  begin
    Tasks := Schedules.GetTasks(1);
    Count := Tasks.Count;
    for I := Count downto 1 do
    begin
      Task := Tasks.Item(I);
      Name := Task.Name;
      if (TaskAuthor(Task) = 'WinAutoTask.Managed.v1') and SameFile(TaskProgram(Task), ProgramPath('Service')) then
        StopOrDelete(Schedules, Task, Name, Step);
    end;
    if (Schedules.GetTasks(1).Count = 0) and (Schedules.GetFolders(0).Count = 0) then
      Folder.DeleteFolder('Schedules', 0);
  end;
  Tasks := Folder.GetTasks(1);
  Count := Tasks.Count;
  for I := Count downto 1 do
  begin
    Task := Tasks.Item(I);
    Name := Task.Name;
    Expected := '';
    if CompareText(Name, 'Agent') = 0 then Expected := ProgramPath('Agent');
    if CompareText(Name, 'Health') = 0 then Expected := ProgramPath('Service');
    if Expected <> '' then
    begin
      if not SameFile(TaskProgram(Task), Expected) then
        RaiseException('Scheduled task ' + Name + ' belongs to another program.');
      StopOrDelete(Folder, Task, Name, Step);
    end
    { A state check that an interrupted setup left behind. }
    else if (Pos('SetupCheck-', Name) = 1) and (TaskAuthor(Task) = 'WinAutoTask.Setup.v1') then
      StopOrDelete(Folder, Task, Name, Step);
  end;
  if Step = TaskDelete then
    if (Folder.GetTasks(1).Count = 0) and (Folder.GetFolders(0).Count = 0) then
      Root.DeleteFolder('WinAutoTask', 0);
end;

{ Read-only. Raises an error unless everything belongs to this installation. }
procedure RequireOwnInstallation;
var
  Dir: String;
  Registered: Boolean;
begin
  Dir := ExpandConstant('{app}');
  if not SameFile(Dir, ExpandConstant('{commonpf64}\WinAutoTask')) then
    RaiseException('Unexpected program folder: ' + Dir);
  if LinkedPath(Dir) or LinkInside(Dir) then
    RaiseException('Unexpected link in the program folder.');
  Registered := OwnService;
  VisitTasks(TaskCheck);
  if Registered then Log('WinAutoTask service and tasks belong to this installation')
  else Log('WinAutoTask service is not registered');
end;

function ServiceState(Service: UINT_PTR): TServiceState;
var
  Needed: DWORD;
begin
  if not QueryServiceStatusEx(Service, 0, Result, 36, Needed) then
    RaiseException('Service state: ' + SysErrorMessage(DLLGetLastError));
end;

{ A batch administrator may lack SYNCHRONIZE on a SYSTEM process. Check IDs only.
  A reused ID delays removal. Never open it with more rights or terminate it. }
function ServiceProcessPresent(Id: DWORD): Boolean;
var
  Buffer: String;
  Size, Written, OwnId: DWORD;
  I: Integer;
  SeenSelf: Boolean;
begin
  Size := 4096;
  repeat
    if Size >= 1048576 then RaiseException('Cannot verify service process exit.');
    Size := Size * 2;
    { Native DWORDs in a writable buffer of UTF-16 code units. }
    SetLength(Buffer, Size div 2);
    if not EnumProcessIds(Buffer, Size, Written) then
      RaiseException('Process list: ' + SysErrorMessage(DLLGetLastError));
  until Written < Size;
  if (Written mod 4) <> 0 then RaiseException('Incomplete process list.');
  OwnId := RemovalProcessId;
  SeenSelf := False;
  Result := False;
  I := 1;
  while I < Written div 2 do
  begin
    if (Ord(Buffer[I]) = (OwnId and $FFFF)) and (Ord(Buffer[I+1]) = (OwnId shr 16)) then SeenSelf := True;
    if (Ord(Buffer[I]) = (Id and $FFFF)) and (Ord(Buffer[I+1]) = (Id shr 16)) then Result := True;
    I := I + 2;
  end;
  if not SeenSelf then RaiseException('Cannot verify service process exit.');
end;

function StopRemaining(Deadline: Int64; Limit: Integer): Integer;
var
  Left: Int64;
begin
  Left := Deadline - StopTicks;
  if Left <= 0 then Result := 0
  else if Left > Limit then Result := Limit
  else Result := Left;
end;

{ Match the helper's single 90-second budget for SCM stop and actual process exit. }
procedure StopRunningService(Service: UINT_PTR);
var
  State, Ignored: TServiceState;
  Process: UINT_PTR;
  WaitForPid: DWORD;
  Deadline: Int64;
  Delay, Error: Integer;
  Requested: Boolean;
begin
  Deadline := StopTicks + 90000;
  State := ServiceState(Service);
  if State.CurrentState = 1 then Exit;
  Process := 0;
  WaitForPid := 0;
  Requested := False;
  try
    while State.CurrentState <> 1 do
    begin
      if StopTicks >= Deadline then RaiseException('The service did not stop in time.');
      if (Process = 0) and (WaitForPid = 0) and (State.ProcessId <> 0) then
      begin
        Process := OpenProcess($100000, False, State.ProcessId);
        if Process = 0 then
        begin
          Error := DLLGetLastError;
          if Error = 5 then WaitForPid := State.ProcessId
          else if Error <> 87 then RaiseException('Open service process: ' + SysErrorMessage(Error));
        end;
      end;
      if not Requested and (State.CurrentState <> 2) and (State.CurrentState <> 3) then
      begin
        if ControlService(Service, 1, Ignored) then Requested := True
        else
        begin
          Error := DLLGetLastError;
          if (Error <> 1061) and (Error <> 1062) then RaiseException('Stop service: ' + SysErrorMessage(Error));
        end;
        State := ServiceState(Service);
        if State.CurrentState = 1 then Break;
      end;
      Delay := StopRemaining(Deadline, 500);
      if Delay = 0 then RaiseException('The service did not stop in time.');
      Sleep(Delay);
      State := ServiceState(Service);
    end;
    if Process <> 0 then
      if WaitForSingleObject(Process, StopRemaining(Deadline, 90000)) <> 0 then
        RaiseException('The service process did not end in time.');
    if WaitForPid <> 0 then
      while ServiceProcessPresent(WaitForPid) do
      begin
        Delay := StopRemaining(Deadline, 250);
        if Delay = 0 then RaiseException('The service process did not end in time.');
        Sleep(Delay);
      end;
  finally
    if Process <> 0 then CloseHandle(Process);
  end;
end;

procedure ChangeOwnService(Remove: Boolean);
var
  Manager, Service: UINT_PTR;
  Error: Integer;
begin
  if not OwnService then Exit;
  Manager := OpenSCManager(0, 0, 1);
  if Manager = 0 then RaiseException('Service manager: ' + SysErrorMessage(DLLGetLastError));
  try
    { Delete, stop and query only. }
    Service := OpenService(Manager, ServiceName, $10024);
    if Service = 0 then
    begin
      Error := DLLGetLastError;
      if Error = 1060 then Exit;
      RaiseException('Service: ' + SysErrorMessage(Error));
    end;
    try
      StopRunningService(Service);
      if Remove then
        if not DeleteService(Service) then
        begin
          Error := DLLGetLastError;
          { Already marked for deletion. Windows removes it when its last handle closes. }
          if Error <> 1072 then RaiseException('Delete service: ' + SysErrorMessage(Error));
        end;
    finally
      CloseServiceHandle(Service);
    end;
  finally
    CloseServiceHandle(Manager);
  end;
end;

{ Ends only programs that run from this folder. A program that stays open keeps its file, nothing more. }
procedure CloseOwnPrograms;
var
  Locator, Wmi, Found, Process: Variant;
  I, N, Count: Integer;
  Names: TArrayOfString;
  Path: String;
begin
  SetArrayLength(Names, 2);
  Names[0] := 'Agent';
  Names[1] := 'Desktop';
  try
    Locator := CreateOleObject('WbemScripting.SWbemLocator');
    Wmi := Locator.ConnectServer('.', 'root\CIMV2');
    for N := 0 to 1 do
    begin
      Found := Wmi.ExecQuery('SELECT * FROM Win32_Process WHERE Name = ''WinAutoTask.' + Names[N] + '.exe''');
      Count := Found.Count;
      for I := 0 to Count - 1 do
      begin
        Process := Found.ItemIndex(I);
        Path := '';
        if not VarIsNull(Process.ExecutablePath) then Path := Process.ExecutablePath;
        if SameFile(Path, ProgramPath(Names[N])) then Process.Terminate(0);
      end;
    end;
  except
    Log('WinAutoTask programs were not closed: ' + GetExceptionMessage);
  end;
end;

{ The kept data must not start running schedules by itself after a later installation. }
procedure KeepAutomationPaused;
var
  Data, Marker: String;
begin
  Data := ExpandConstant('{commonappdata}\WinAutoTask\Data');
  Marker := Data + '\paused';
  if not DirExists(Data) or FileExists(Marker) then Exit;
  if LinkedPath(Data) then
    Log('Pause marker skipped. The data folder is a link')
  else if not SaveStringToFile(Marker, 'install', False) then
    Log('Pause marker could not be written');
end;

{ Same order as the helper's uninstall step. Data, backups and the operators group are kept. }
procedure RemoveWithoutHelper;
begin
  RequireOwnInstallation;
  VisitTasks(TaskStop);
  ChangeOwnService(False);
  CloseOwnPrograms;
  VisitTasks(TaskDelete);
  ChangeOwnService(True);
  KeepAutomationPaused;
  Log('WinAutoTask built-in removal finished');
end;

{ Offers removal or repair when the helper cannot start. An unattended uninstall continues after the same checks. }
function OfferBuiltInRemoval(Code: Integer): Boolean;
begin
  Log(Format('WinAutoTask uninstall path: built-in. The setup helper needs .NET 10. Code %d', [Code]));
  Result := False;
  try
    RequireOwnInstallation;
  except
    Log('WinAutoTask built-in removal refused: ' + GetExceptionMessage);
    SuppressibleMsgBox(FmtMessage(CustomMessage('UninstallFailed'), [FmtMessage(CustomMessage('BuiltInReview'), [GetExceptionMessage])]),
      mbCriticalError, MB_OK, IDOK);
    Exit;
  end;
  Result := UninstallSilent;
  if not Result then
    Result := MsgBox(CustomMessage('BuiltInConfirm'), mbConfirmation, MB_YESNO) = IDYES;
  BuiltInRemoval := Result;
end;

function InitializeUninstall: Boolean;
var
  Code: Integer;
begin
  Result := RunHelper(ExpandConstant('{app}\') + HelperName, 'check --uninstall', Code);
  if Result then Exit;
  if HelperNeedsRuntime(Code) then
    Result := OfferBuiltInRemoval(Code)
  else
    SuppressibleMsgBox(FmtMessage(CustomMessage('UninstallFailed'), [HelperFailureText(Code)]), mbCriticalError, MB_OK, IDOK);
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Code: Integer;
begin
  if CurUninstallStep <> usUninstall then
    Exit;
  if not BuiltInRemoval then
  begin
    if RunHelper(ExpandConstant('{app}\') + HelperName, 'uninstall', Code) then Exit;
    { .NET may have been removed while the confirmation was open. }
    if not HelperNeedsRuntime(Code) then
      RaiseException(FmtMessage(CustomMessage('UninstallFailed'), [HelperFailureText(Code)]));
  end;
  try
    RemoveWithoutHelper;
  except
    Log('WinAutoTask built-in removal stopped: ' + GetExceptionMessage);
    RaiseException(FmtMessage(CustomMessage('BuiltInStopped'), [GetExceptionMessage]));
  end;
end;
