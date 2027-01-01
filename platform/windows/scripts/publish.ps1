#requires -Version 7
<#
.SYNOPSIS
  Publishes the app with .NET included, so that users need no .NET, and returns the folder.
  Builds below artifacts/publish and so never touches the obj folders of a normal build.
.EXAMPLE
  scripts/publish.ps1                    optimised build with precompiled code (ReadyToRun)
  scripts/publish.ps1 -NoReadyToRun      without precompiled code, to compare size and start time
  scripts/publish.ps1 -Arm64             for PCs with an ARM processor, in artifacts/publish-arm64
#>
param([switch]$NoReadyToRun, [switch]$Arm64)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$work = Join-Path $root ('artifacts/publish' + ($Arm64 ? '-arm64' : '') + ($NoReadyToRun ? '-jit' : ''))

# Publishing does not remove files that are no longer part of the app, and the installer takes the whole folder.
$old = Join-Path $work 'publish'
if (Test-Path $old) { Remove-Item $old -Recurse -Force }

# No -r here: the project names the runtime already, and -r would also write it into the lock file of MacSCP.Core.
# Locked mode: the packages are exactly those of the lock files, or the build fails.
# The app speaks English only, so WPF's other languages stay out. No pdb: it would carry the folder names of this PC.
dotnet publish (Join-Path $root 'src/MacSCP.App/MacSCP.App.csproj') -c Release --self-contained true --artifacts-path $work "-p:AppRuntime=$($Arm64 ? 'win-arm64' : 'win-x64')" `
    "-p:PublishReadyToRun=$(-not $NoReadyToRun)" -p:PublishTrimmed=false -p:RestoreLockedMode=true -p:SatelliteResourceLanguages=en -p:DebugType=none `
    -v quiet -nologo | Out-Host
if ($LASTEXITCODE -ne 0) { throw 'Publishing failed.' }

$exe = @(Get-ChildItem $old -Recurse -Filter MacSCP.exe)
if ($exe.Count -ne 1) { throw "Expected one MacSCP.exe below $old, found $($exe.Count)." }

# A file for another processor shows only when it is loaded, and nobody here may have such a PC.
$wanted = $Arm64 ? 'Arm64' : 'Amd64'
foreach ($file in Get-ChildItem $exe[0].DirectoryName -Recurse -File -Include *.exe, *.dll) {
    $stream = [IO.File]::OpenRead($file.FullName)
    try {
        $pe = [Reflection.PortableExecutable.PEReader]::new($stream)
        $cor = $pe.PEHeaders.CorHeader
        $any = $cor -and $pe.PEHeaders.CoffHeader.Machine -eq 'I386' -and "$($cor.Flags)" -match 'ILOnly' -and "$($cor.Flags)" -notmatch 'Requires32Bit'
        if (-not $any -and $pe.PEHeaders.CoffHeader.Machine -ne $wanted) { throw "$($file.Name) is for $($pe.PEHeaders.CoffHeader.Machine), not for $wanted." }
    }
    finally { $stream.Dispose() }
}
$exe[0].DirectoryName
