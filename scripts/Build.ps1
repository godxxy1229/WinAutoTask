[CmdletBinding()]
param(
    [string]$Output,
    [ValidateSet('x64','arm64')][string]$Arch='x64',
    [switch]$ParallelSourceTests,
    [string]$Compiler=(Join-Path $env:LOCALAPPDATA 'WinAutoTaskBuild\Inno6\ISCC.exe')
)
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
$root=(Resolve-Path (Join-Path $PSScriptRoot '..')).Path
Push-Location $root
try {
    if(!$Output){$Output="artifacts\beta32\$Arch"}
    $target=[IO.Path]::GetFullPath((Join-Path $root $Output))
    if(!$target.StartsWith(($root+'\artifacts\'),[StringComparison]::OrdinalIgnoreCase) -or (Test-Path -LiteralPath $target)){throw 'Choose a new directory under artifacts.'}
    if(!(Test-Path -LiteralPath $Compiler)){throw 'Install Inno Setup 6 and pass -Compiler or run scripts\Get-Compiler.ps1.'}
    [xml]$props=Get-Content -LiteralPath 'Directory.Build.props' -Raw
    $version=$props.Project.PropertyGroup.Version
    $rid="win-$Arch"
    $runtimeUrl="https://builds.dotnet.microsoft.com/dotnet/WindowsDesktop/10.0.16/windowsdesktop-runtime-10.0.16-$rid.exe"
    $runtimeHash=if($Arch -eq 'arm64'){'CAE8E21887118A85A315B8138E5D98DBAD261B8586C264A90FFD9A4A718D0B17'}
        else{'CB64D47D25E65B95D9A33ACACABC8742BF432DB2CC687E0642765566FC3A3FD3'}
    if($env:GITHUB_ACTIONS -eq 'true'){
        $runtime=Join-Path $env:RUNNER_TEMP 'wat-verify-desktop-runtime.exe'
        Invoke-WebRequest -Uri $runtimeUrl -OutFile $runtime
        $signature=Get-AuthenticodeSignature -LiteralPath $runtime
        if((Get-FileHash -LiteralPath $runtime).Hash -ne $runtimeHash -or $signature.Status -ne 'Valid' -or
            $signature.SignerCertificate.Subject -notmatch '(^|, )O=Microsoft Corporation(,|$)'){
            throw 'Desktop runtime download could not be verified'
        }
        Write-Host 'PASS Lite runtime source, signature and checksum'
    }
    & "$PSScriptRoot\Check-Resources.ps1"
    dotnet restore WinAutoTask.slnx --locked-mode
    if($LASTEXITCODE){throw 'Restore failed'}
    # The CI installation job depends on both architecture-specific tests and packages.
    # Standalone builds always run the full test suite before publishing.
    if(!$ParallelSourceTests -or $env:GITHUB_ACTIONS -ne 'true'){
        dotnet build WinAutoTask.slnx -c Release --no-restore
        if($LASTEXITCODE){throw 'Build failed'}
        & "$PSScriptRoot\Test-Source.ps1" -NoBuild
    }
    $release=Join-Path $target 'release'
    $packages=if($env:NUGET_PACKAGES){$env:NUGET_PACKAGES}else{Join-Path $env:USERPROFILE '.nuget\packages'}
    New-Item -ItemType Directory -Path $release -Force | Out-Null
    foreach($variant in 'Lite','Offline'){
        $minPatch=0
        $app=Join-Path $target "$variant\app"
        $sc=($variant -eq 'Offline').ToString().ToLowerInvariant()
        # A prior UI test publishes with portable symbols for the very same RID.
        # Keep both intermediates and compiled outputs separate so incremental
        # builds cannot carry a developer's PDB paths into the installer.
        $paths=@("-p:IntermediateOutputPath=obj/Installer/$rid/$variant/", "-p:OutputPath=bin/Installer/$rid/$variant/")
        $published=@{}
        foreach($name in 'Service','Agent','Desktop','Setup'){
            dotnet publish "src/WinAutoTask.$name" -r $rid -c Release --self-contained $sc --no-restore -o $app -p:DebugType=None -p:DebugSymbols=false @paths
            if($LASTEXITCODE){throw "$variant $name publish failed"}
            if($variant -eq 'Offline' -and $name -eq 'Service'){
                $ver=((Get-Content (Join-Path $app 'WinAutoTask.Service.runtimeconfig.json') -Raw|ConvertFrom-Json).runtimeOptions.includedFrameworks|Where-Object name -eq Microsoft.NETCore.App).version
                if($ver -notmatch '^10\.0\.(\d+)$'){throw "Unexpected bundled runtime $ver"}
                $minPatch=[int]$Matches[1]
                $desktopPack=Join-Path $packages "microsoft.windowsdesktop.app.runtime.$rid\$ver\runtimes\$rid\lib\net10.0"
                $corePack=Join-Path $packages "microsoft.netcore.app.runtime.$rid\$ver\runtimes\$rid\lib\net10.0"
            }
            foreach($dll in Get-ChildItem -LiteralPath $app -Filter '*.dll' -Recurse -File){
                $hash=(Get-FileHash -LiteralPath $dll.FullName).Hash
                if($published.ContainsKey($dll.FullName) -and $published[$dll.FullName] -ne $hash){
                    # WPF and WinForms carry implementations of Core facades. Always keep the
                    # native Desktop pack implementation, regardless of project publish order.
                    if($variant -ne 'Offline' -or $dll.DirectoryName -ne $app -or $dll.Name -notin
                       'Microsoft.VisualBasic.dll','System.Drawing.dll','WindowsBase.dll',
                       'System.Diagnostics.EventLog.dll','System.Diagnostics.EventLog.Messages.dll'){
                        throw "$name replaced $($dll.Name) with a different binary"
                    }
                    $desktopDll=Join-Path $desktopPack $dll.Name
                    $other=if($dll.Name -like 'System.Diagnostics.EventLog*'){
                        Join-Path $packages "system.diagnostics.eventlog\$ver\runtimes\win\lib\net10.0\$($dll.Name)"
                    }else{Join-Path $corePack $dll.Name}
                    $desktopHash=(Get-FileHash -LiteralPath $desktopDll).Hash
                    $allowed=@($desktopHash,(Get-FileHash -LiteralPath $other).Hash)
                    if($hash -notin $allowed -or $published[$dll.FullName] -notin $allowed){throw "Unknown $($dll.Name) payload"}
                    if($hash -ne $desktopHash){Copy-Item -LiteralPath $desktopDll -Destination $dll.FullName}
                    $hash=$desktopHash
                }
                $published[$dll.FullName]=$hash
            }
        }
        & "$PSScriptRoot\Check-Native.ps1" -Folder $app -Arch $Arch
        foreach($part in 'Agent','Service','Desktop','Setup'){
            if(!(Test-Path -LiteralPath (Join-Path $app "WinAutoTask.$part.exe"))){throw "Missing $part"}
        }
        foreach($file in Get-ChildItem -LiteralPath $app -Filter 'WinAutoTask.*.dll' -File){
            $stream=[IO.File]::OpenRead($file.FullName)
            try {
                $reader=[System.Reflection.PortableExecutable.PEReader]::new($stream)
                try {
                    foreach($entry in $reader.ReadDebugDirectory()){
                        if($entry.Type -in 'CodeView','EmbeddedPortablePdb'){throw "Debug information in $($file.Name)"}
                    }
                } finally { $reader.Dispose() }
            } finally { $stream.Dispose() }
        }
        if((Test-Path -LiteralPath (Join-Path $app 'coreclr.dll')) -ne ($variant -eq 'Offline')){throw "Incorrect runtime for $variant"}
        Copy-Item LICENSE,THIRD-PARTY-NOTICES.txt,README.md,README.ko.md -Destination $app
        $guides=Join-Path $app 'docs'
        $images=Join-Path $guides 'images'
        New-Item -ItemType Directory -Path $images -Force | Out-Null
        Copy-Item -LiteralPath 'docs\guide.md','docs\guide.ko.md','docs\compatibility.md','docs\measurement.md','docs\measurement.ko.md' -Destination $guides
        # Keep the offline help self-contained. Copy only referenced screenshots and
        # fail the build on a missing file, including links inside collapsed sections.
        $manuals = Get-ChildItem -LiteralPath $app,$guides -File -Filter '*.md'
        $pictures = foreach($md in $manuals){
            $content = Get-Content -LiteralPath $md.FullName -Encoding utf8 -Raw
            foreach($link in [regex]::Matches($content,'\((?:docs/)?images/([\w.-]+\.png)\)')){
                $link.Groups[1].Value
            }
        }
        if(!$pictures){throw 'Missing screenshots in packaged documentation'}
        foreach($picture in ($pictures | Sort-Object -Unique)){
            Copy-Item -LiteralPath (Join-Path 'docs\images' $picture) -Destination $images
        }
        if($variant -eq 'Offline'){
            Copy-Item -LiteralPath (Join-Path $packages "microsoft.netcore.app.runtime.$rid\$ver\THIRD-PARTY-NOTICES.TXT") -Destination (Join-Path $app 'DOTNET-NOTICES.txt')
        }
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot Demo.cmd) -Destination (Split-Path $app)
        Get-ChildItem -LiteralPath $app -Recurse -File | Sort-Object FullName | ForEach-Object {
            (Get-FileHash -LiteralPath $_.FullName).Hash+'  '+$_.FullName.Substring($app.Length+1)
        } | Set-Content -Encoding ascii -LiteralPath (Join-Path (Split-Path $app) 'SHA256SUMS')
        & $Compiler '/Qp' "/DTargetArch=$Arch" "/DAppSource=$app" "/DSharedSource=$target\Lite\app" "/DMinSharedPatch=$minPatch" "/DOutputRoot=$release" "/DVariant=$variant" "/DRuntimeUrl=$runtimeUrl" "/DRuntimeHash=$runtimeHash" "/DAppVersion=$version" "$root\installer\WinAutoTask.iss"
        if($LASTEXITCODE){throw "$variant installer build failed"}
    }
    $light=Get-Item -LiteralPath (Join-Path $release "WinAutoTask-Setup-$Arch.exe")
    $offline=Get-Item -LiteralPath (Join-Path $release "WinAutoTask-Offline-$Arch.exe")
    if($light.Length -gt 20000000 -or $offline.Length -le $light.Length){throw 'Installer size gate failed'}
    @($light,$offline) | ForEach-Object {(Get-FileHash -LiteralPath $_.FullName).Hash+'  '+$_.Name} |
        Set-Content -LiteralPath (Join-Path $release 'SHA256SUMS') -Encoding ascii
    @($light,$offline) | Select-Object Name,Length
} finally {Pop-Location}
