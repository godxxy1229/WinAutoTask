[CmdletBinding()]
param([Parameter(Mandatory)][string]$Folder,[Parameter(Mandatory)][ValidateSet('x64','arm64')][string]$Arch)
$ErrorActionPreference='Stop'
$machine=if($Arch -eq 'x64'){'Amd64'}else{'Arm64'}
$count=0
foreach($file in Get-ChildItem -LiteralPath $Folder -Recurse -File | Where-Object { $_.Extension -eq '.dll' -or $_.Name -like 'WinAutoTask.*.exe' }){
    $stream=[IO.File]::OpenRead($file.FullName)
    try {
        $reader=[System.Reflection.PortableExecutable.PEReader]::new($stream)
        try {
            $headers=$reader.PEHeaders
            $actual=$headers.CoffHeader.Machine.ToString()
            if($actual -eq $machine){$count++; continue}
            # Portable IL assemblies use I386 even on 64-bit systems.
            if($actual -eq 'I386' -and $file.Extension -eq '.dll' -and $headers.CorHeader -and
                ([int]$headers.CorHeader.Flags -band 3) -eq 1){continue}
            throw "Unexpected machine $actual for $($file.Name) in $Arch package"
        } finally {$reader.Dispose()}
    } finally {$stream.Dispose()}
}
foreach($component in 'Service','Desktop','Agent','Setup'){
    if(!(Test-Path -LiteralPath (Join-Path $Folder "WinAutoTask.$component.exe"))){throw "Missing $component apphost"}
}
Write-Host "PASS $count native $Arch binaries and portable IL checked"
