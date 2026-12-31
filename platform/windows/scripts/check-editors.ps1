#requires -Version 7
<#
.SYNOPSIS
  Checks that saving in the real Visual Studio Code of this PC reaches the server. Not a part of test.ps1, because it needs the editor.
.DESCRIPTION
  Starts a separate Visual Studio Code with its own temporary folders for settings and extensions, on a desktop nobody sees, and works
  it through its debugging port. Your own windows, settings and keyboard are not touched. The test server must be running (test.ps1 starts it).
  Notepad is not checked: the Notepad of Windows 11 is one program for all its windows, and it opens your earlier tabs again when it starts,
  also those you never saved. A script cannot keep apart from them. Check it by hand: F4 on a file of the server, save, look at the server.
.EXAMPLE
  scripts/check-editors.ps1
#>
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$build = Join-Path $root 'artifacts/check-editors'   # Apart, so that the standard tests stay as they are.
dotnet build (Join-Path $root 'tests/MacSCP.App.Tests') -v quiet -nologo --artifacts-path $build -p:DefineConstants=EDITOR_CHECK
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
$exe = Get-ChildItem (Join-Path $build 'bin/MacSCP.App.Tests') -Recurse -Filter 'MacSCP.App.Tests.exe' | Select-Object -First 1
& $exe.FullName --filter-class '*RealEditorChecks' --progress off --timeout 10m
$code = $LASTEXITCODE
Write-Host 'Notepad was not checked. See the description of this script.'
exit $code
