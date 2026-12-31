#requires -Version 7
<#
.SYNOPSIS
  Publishes the app with .NET included, so that users need no .NET, and returns the folder.
  Builds below artifacts/publish and so never touches the obj folders of a normal build.
.EXAMPLE
  scripts/publish.ps1                    optimised build with precompiled code (starts faster)
  scripts/publish.ps1 -NoReadyToRun      without precompiled code, to compare size and start time
#>
param([switch]$NoReadyToRun)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$work = Join-Path $root ($NoReadyToRun ? 'artifacts/publish-jit' : 'artifacts/publish')

# Publishing does not remove files that are no longer part of the app, and the installer takes the whole folder.
$old = Join-Path $work 'publish'
if (Test-Path $old) { Remove-Item $old -Recurse -Force }

# No -r here: the project names the runtime already, and -r would also write it into the lock file of MacSCP.Core.
# Locked mode: the packages are exactly those of the lock files, or the build fails.
# The app speaks English only, so WPF's other languages stay out. No pdb: it would carry the folder names of this PC.
dotnet publish (Join-Path $root 'src/MacSCP.App/MacSCP.App.csproj') -c Release --self-contained true --artifacts-path $work `
    "-p:PublishReadyToRun=$(-not $NoReadyToRun)" -p:PublishTrimmed=false -p:RestoreLockedMode=true -p:SatelliteResourceLanguages=en -p:DebugType=none `
    -v quiet -nologo | Out-Host
if ($LASTEXITCODE -ne 0) { throw 'Publishing failed.' }

$exe = @(Get-ChildItem $old -Recurse -Filter MacSCP.exe)
if ($exe.Count -ne 1) { throw "Expected one MacSCP.exe below $old, found $($exe.Count)." }
$exe[0].DirectoryName
