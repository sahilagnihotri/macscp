#requires -Version 7
<#
.SYNOPSIS
  Drags a file of more than 4 GB from the window to another program and compares all of it. Not a part of test.ps1, because it takes minutes.
.DESCRIPTION
  The file takes no room on the test server, but 4.3 GB in the temporary folder of this PC until the test has ended. The other program is
  one the test starts itself, on a desktop nobody sees. Your Explorer and your mouse are not used. The test server must be running (test.ps1 starts it).
.EXAMPLE
  scripts/check-large-drag.ps1
  scripts/check-large-drag.ps1 -Configuration Release
#>
param([ValidateSet('Debug', 'Release')][string]$Configuration = 'Debug')
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$free = [IO.DriveInfo]::new([IO.Path]::GetTempPath()).AvailableFreeSpace
if ($free -lt 6GB) { throw "The temporary folder has $([Math]::Round($free / 1GB, 1)) GB free. This check needs 6 GB." }
$build = Join-Path $root 'artifacts/check-large-drag'   # Apart, so that the standard tests stay as they are.
dotnet build (Join-Path $root 'tests/MacSCP.App.Tests') -c $Configuration -v quiet -nologo --artifacts-path $build -p:DefineConstants=LARGE_DRAG_CHECK
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
$exe = Get-ChildItem (Join-Path $build 'bin/MacSCP.App.Tests') -Recurse -Filter 'MacSCP.App.Tests.exe' | Where-Object { $_.Directory.Name -like "$Configuration*" } | Select-Object -First 1
& $exe.FullName --filter-method '*Another_program_gets_a_file_over_4_GB_whole' --progress off --timeout 20m
exit $LASTEXITCODE
