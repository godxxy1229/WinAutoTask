[CmdletBinding()]
param([string]$Compiler=(Join-Path $env:LOCALAPPDATA 'WinAutoTaskBuild\Inno6\ISCC.exe'),
    [ValidateSet('x64','arm64')][string]$Arch='x64')
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest

# Compile only the page and its detection functions into a throwaway, non-elevated
# Inno test harness. No payload, install steps, account lookup or network code.
$root=(Resolve-Path (Join-Path $PSScriptRoot '..')).Path
# Exercise WOF on the installation volume. Hosted x64 runners check out to
# a separate work disk where compact /exe can fail even when it reports NTFS.
$parent=if($env:GITHUB_ACTIONS -eq 'true'){Join-Path $env:LOCALAPPDATA 'WinAutoTaskBuild'}else{Join-Path $root 'artifacts'}
$out=Join-Path $parent ('runtime-check-'+[guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $out | Out-Null
$source=Get-Content -LiteralPath (Join-Path $root 'installer\WinAutoTask.iss') -Raw -Encoding UTF8
function Select-InnoBlock([string]$First,[string]$Until) {
    $a=$source.IndexOf($First,[StringComparison]::Ordinal)
    if($a -lt 0){throw "Missing start of runtime check code $First"}
    $b=$source.IndexOf($Until,$a,[StringComparison]::Ordinal)
    if($b -lt 0){throw "Missing end of runtime check code $Until"}
    $source.Substring($a,$b-$a)
}
function New-TestFramework([string]$CaseName,[string]$Version,[string]$CoreVersion=$Version,[switch]$Partial) {
    $frameworks=@{
        "host\fxr\$CoreVersion"=@('hostfxr.dll')
        "shared\Microsoft.NETCore.App\$CoreVersion"=@('coreclr.dll','hostpolicy.dll','System.Private.CoreLib.dll','Microsoft.NETCore.App.deps.json')
        "shared\Microsoft.WindowsDesktop.App\$Version"=@('PresentationFramework.dll','PresentationCore.dll','WindowsBase.dll',
            'Microsoft.WindowsDesktop.App.deps.json','Microsoft.WindowsDesktop.App.runtimeconfig.json','System.Windows.Forms.dll')
    }
    foreach($entry in $frameworks.GetEnumerator()){
        $dir=Join-Path $out "$CaseName\$($entry.Key)"
        New-Item -ItemType Directory -Path $dir -Force | Out-Null
        foreach($file in $entry.Value){
            if($Partial -and $file -eq 'System.Windows.Forms.dll'){continue}
            if($file -eq 'hostfxr.dll' -and $CaseName -ne 'truncated'){
                $bytes=[byte[]]::new(80)
                $bytes[0]=77; $bytes[1]=90; $bytes[60]=64
                $bytes[64]=80; $bytes[65]=69; $bytes[68]=0x64
                $bytes[69]=if(($Arch -eq 'arm64') -xor ($CaseName -eq 'otherarch')){0xAA}else{0x86}
                [IO.File]::WriteAllBytes((Join-Path $dir $file),$bytes)
                continue
            }
            [IO.File]::WriteAllText((Join-Path $dir $file),'fixture')
        }
    }
}
New-TestFramework only8 8.0.34
New-TestFramework both 8.0.34
New-TestFramework both 10.0.16
New-TestFramework older 10.0.2
New-TestFramework incomplete 10.0.16 -Partial
New-TestFramework mismatch 10.0.16 10.0.2
New-TestFramework newer 10.0.17 10.0.18
New-TestFramework preview '10.0.17-preview'
New-TestFramework otherarch 10.0.16
New-TestFramework truncated 10.0.16
# Real compressed files, so the 32-bit setup process reads the same state as an installed app.
$samples=(New-Item -ItemType Directory -Path (Join-Path $out 'storage')).FullName
foreach($name in 'plain','lzx','xpress4k'){[IO.File]::WriteAllBytes((Join-Path $samples "$name.dll"),[byte[]]::new(262144))}
if([IO.DriveInfo]::new([IO.Path]::GetPathRoot($samples)).DriveFormat -eq 'NTFS'){
    foreach($name in 'lzx','xpress4k'){
        $details=& "$env:SystemRoot\System32\compact.exe" /c "/exe:$name" (Join-Path $samples "$name.dll")
        if($LASTEXITCODE){throw "Could not prepare the $name sample on $samples ($LASTEXITCODE) $details"}
    }
    [IO.File]::WriteAllText((Join-Path $samples 'ntfs'),'1')
}
[IO.File]::WriteAllText((Join-Path $samples 'note-lzx'),'Lzx')
[IO.File]::WriteAllText((Join-Path $samples 'note-xpress4k'),'Xpress4K')
[IO.File]::WriteAllText((Join-Path $samples 'note-other'),'Other')
$test=@'
#define RuntimeVersion "10.0.16"
#define AppVersion "@current@"
#define RuntimeHost "builds.dotnet.microsoft.com"
#define MinSharedPatch 16
[Setup]
AppName=Runtime page checks
AppVersion=1
PrivilegesRequired=lowest
UsePreviousPrivileges=no
Uninstallable=no
CreateAppDir=no
CloseApplications=no
RestartApplications=no
WizardStyle=modern
ShowLanguageDialog=no
UsePreviousLanguage=no
Compression=none
'@
$test+=[Environment]::NewLine + (Select-InnoBlock '[Languages]' '[Files]') + (Select-InnoBlock '[Code]' '{ The setup process')
$test+=@'
  Fixture, TestKept, TestVersion: String;
function PreviousAppFolder: String;
begin
  Result := 'fixture';
end;
function AppVersionIn(const Dir: String): String;
begin
  Result := TestVersion;
end;
function RuntimeRoot: String;
begin
  Result := ExpandConstant('{src}\') + Fixture;
end;
'@
$test+=[Environment]::NewLine + (Select-InnoBlock 'function LatestPatch(' 'function AppFolder:')
$test+=[Environment]::NewLine + (Select-InnoBlock 'function NextPart(' 'function BundledVersionIn(')
$test+=@'
procedure ScanCurrentApp;
begin
  RtCurrent := AppBundled;
  RtCurrentName := 'WinAutoTask 0.2.0-beta.5';
  RtCurrentOwn := '10.0.16';
  RtKept := TestKept;
end;
'@
$test+=[Environment]::NewLine + (Select-InnoBlock 'procedure ScanRuntimes;' 'procedure InitializeWizard;')
$test+=@'
procedure Require(Condition: Boolean; What: String);
begin
  if not Condition then RaiseException(Fixture + ' ' + What);
end;

procedure Check(Name: String; Usable: Boolean);
var
  Height: Integer;
begin
  Fixture := Name;
  RuntimeCheckAgainClick(nil);
  Require(RtUsable = Usable, 'wrong detection');
  Require((RtUsesValue.Caption <> '') = Usable, 'shared label');
  Require(RtAddsValue.Caption <> '', 'missing plan');
  Require(RtDownloadValue.Caption <> '', 'missing download info');
  if (Name = 'only8') or (Name = 'both') then
  begin
    Require(Pos('8.0.34', RtInstalledValue.Caption) > 0, 'missing .NET 8');
    Require(RtKeepsValue.Visible, 'missing coexistence note');
  end;
  if Name = 'both' then Require(Pos('10.0.16', RtInstalledValue.Caption) > 0, 'missing .NET 10');
  Height := LayoutRuntimePage(ScaleY(2), ScaleY(6));
  Require(Height <= RuntimePage.SurfaceHeight, 'layout overflow ' + IntToStr(Height) + '/' + IntToStr(RuntimePage.SurfaceHeight));
#if Variant == "Lite"
  Require(RtApproveBox.Visible = not Usable, 'download checkbox');
  Require(not RtApproveBox.Checked, 'approval must be opt in');
  if not Usable then
  begin
    Require(Pos(RuntimeHost, RtDownloadValue.Caption) > 0, 'missing download host');
    Require(RtApproveHint.Visible, 'missing consent instructions');
    RtApproveBox.Checked := True;
    Require(not RtApproveHint.Visible, 'consent not applied');
    RtApproveBox.Checked := False;
  end;
#else
  Require((StorageMode = 'shared') = Usable, 'wrong automatic selection');
  if not Usable then Require(StorageMode = 'lzx', 'offline fallback');
  StorageCombo.ItemIndex := 2;
  RefreshRuntimePage;
  Require((StorageMode = 'xpress4k') and (RtUsesValue.Caption = ''), 'manual selection');
  StorageCombo.ItemIndex := 0;
#endif
  Log('PASS ' + Name);
end;

#if Variant == "Offline"
{ An update starts on the current mode even when a usable shared runtime is installed. }
procedure CheckKept(Mode: String; Index: Integer);
begin
  TestKept := Mode;
  Fixture := 'both';
  RuntimeCheckAgainClick(nil);
  StorageCombo.ItemIndex := StorageIndex(RtKept);
  RefreshRuntimePage;
  Require(RtUsable and (StorageCombo.ItemIndex = Index) and (StorageMode = Mode), 'kept storage ' + Mode);
  Require(Pos(CustomMessage('RtNoteKept'), RtNoteValue.Caption) > 0, 'kept note ' + Mode);
  Require(LayoutRuntimePage(ScaleY(2), ScaleY(6)) <= RuntimePage.SurfaceHeight, 'kept layout ' + Mode);
  StorageCombo.ItemIndex := 0;
  RefreshRuntimePage;
  Require(StorageMode = 'shared', 'explicit automatic after ' + Mode);
  Require(Pos(CustomMessage('RtNoteKept'), RtNoteValue.Caption) = 0, 'stale kept note');
  TestKept := '';
  ScanCurrentApp;
end;
#endif

procedure CheckStorageDetection;
var
  Root: String;
begin
  Root := ExpandConstant('{src}\storage\');
  Fixture := 'storage';
  Require(FileStorage(Root + 'plain.dll') = 'none', 'plain file');
  Require(FileStorage(Root + 'missing.dll') = 'lzx', 'missing file');
  Require(ObservedStorage(Root + 'missing.dll') = 'unknown', 'no compression evidence for missing file');
  Require(PairStorage('lzx', 'none') = 'mixed', 'partial runtime compression');
  Require(PairStorage('unknown', 'lzx') = 'unknown', 'incomplete runtime measurement');
  Require(PairStorage('xpress4k', 'xpress4k') = 'xpress4k', 'matching runtime compression');
  if FileExists(Root + 'ntfs') then
  begin
    Require(FileStorage(Root + 'lzx.dll') = 'lzx', 'LZX file');
    Require(FileStorage(Root + 'xpress4k.dll') = 'xpress4k', 'XPRESS4K file');
  end;
  Require(RecordedStorage(Root + 'note-lzx') = 'lzx', 'recorded LZX');
  Require(RecordedStorage(Root + 'note-xpress4k') = 'xpress4k', 'recorded XPRESS4K');
  Require(RecordedStorage(Root + 'note-other') = 'none', 'unknown record');
  Require(RecordedStorage(Root + 'missing') = 'none', 'missing record');
  Log('PASS storage detection');
end;

procedure InitializeWizard;
begin
  Fixture := 'empty';
  TestVersion := '0.2.0-beta.9';
  Require(DowngradeText = '', 'numeric beta upgrade');
  TestVersion := '@current@';
  Require(DowngradeText = '', 'reinstall');
  TestVersion := '@newer@';
  Require(DowngradeText <> '', 'newer beta');
  TestVersion := '0.2.0';
  Require(DowngradeText <> '', 'stable to beta');
  TestVersion := '';
  Require(DowngradeText = '', 'unknown version');
  CreateRuntimePage;
  Check('empty', False);
  Check('only8', False);
  Check('both', True);
  Check('newer', True);
  Check('incomplete', False);
  Check('mismatch', False);
  Check('preview', False);
  Check('otherarch', False);
  Check('truncated', False);
#if Variant == "Lite"
  Check('older', True);
#else
  Check('older', False);
  CheckKept('lzx', 1);
  CheckKept('xpress4k', 2);
  CheckKept('none', 3);
#endif
  CheckStorageDetection;
  Log('PASS runtime checks ' + ActiveLanguage);
  Abort;
end;
'@
# Keep the downgrade fixture ahead of the product on every beta bump.
$version=([xml](Get-Content (Join-Path $root 'Directory.Build.props') -Raw)).Project.PropertyGroup.Version
if($version -notmatch '^(\d+\.\d+\.\d+-beta\.)(\d+)$'){throw 'Update the beta comparison fixtures for this version.'}
$newer=$Matches[1]+([int]$Matches[2]+1)
$test=$test.Replace('@current@',$version).Replace('@newer@',$newer)
$script=Join-Path $out 'page.iss'
Set-Content -LiteralPath $script -Value $test -Encoding utf8BOM
foreach($flavor in 'Lite','Offline'){
    & $Compiler '/Q' "/O$out" "/F$flavor" "/DVariant=$flavor" "/DTargetArch=$Arch" $script
    if($LASTEXITCODE){throw "Failed to compile $flavor page"}
    foreach($lang in 'korean','english'){
        $log=Join-Path $out "$flavor-$lang.log"
        $p=Start-Process -FilePath (Join-Path $out "$flavor.exe") -WindowStyle Hidden -PassThru -ArgumentList @(
            '/VERYSILENT','/SP-','/SUPPRESSMSGBOXES','/NORESTART',"/LANG=$lang",('/LOG="'+$log+'"'))
        try {
            if(!$p.WaitForExit(30000)){$p.Kill();throw 'Page test timed out'}
            if(!(Test-Path -LiteralPath $log) -or !(Select-String -LiteralPath $log -SimpleMatch "PASS runtime checks $lang" -Quiet)){
                if(Test-Path -LiteralPath $log){Get-Content -LiteralPath $log -Tail 14}
                throw "$flavor $lang preflight test failed"
            }
            Write-Output "PASS $Arch $flavor $lang preflight, 10 runtime fixtures and page sizing"
        }finally{$p.Dispose()}
    }
}
