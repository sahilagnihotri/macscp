#requires -Version 7
<#
.SYNOPSIS
  Builds and runs the Windows tests. Starts the disposable SFTP container when it is not up.
.EXAMPLE
  scripts/test.ps1                        debug build, all tests
  scripts/test.ps1 -Release               optimised build (native calls can behave differently there)
  scripts/test.ps1 -Coverage              also writes artifacts/coverage.xml
  scripts/test.ps1 -Filter "*Transfer*"   only classes that match
#>
param([switch]$Release, [switch]$Coverage, [string]$Filter)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$repo = Split-Path (Split-Path $root)
$configuration = $Release ? 'Release' : 'Debug'

$up = docker ps --filter 'name=^macscp-test-sftp$' --format '{{.Names}}'
if ($LASTEXITCODE -ne 0) { throw 'Docker does not answer. Start Docker Desktop: the tests need the disposable SFTP container.' }
if (-not $up) {
    # Git's own bash, because "bash" on PATH may be WSL.
    $bash = Join-Path (Split-Path (Split-Path (Get-Command git).Source)) 'bin/bash.exe'
    & $bash (Join-Path $repo 'shared/test-server/sftp-server.sh') start
    if ($LASTEXITCODE -ne 0) { throw 'The test server did not start.' }
}

dotnet build (Join-Path $root 'MacSCP.slnx') -c $configuration -v quiet -nologo
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$failed = 0
foreach ($project in Get-ChildItem (Join-Path $root 'tests') -Directory) {
    $exe = Get-ChildItem (Join-Path $project "bin/$configuration") -Recurse -Filter "$($project.Name).exe" | Select-Object -First 1
    # A skipped test counts as a failure: it would otherwise look like a pass.
    $arguments = @('--timeout', '5m', '--fail-skips', 'on', '--progress', 'off', '--parallel', 'all')
    if ($Filter) { $arguments += '--filter-class', $Filter, '--ignore-exit-code', '8' }
    if ($Coverage) {
        $arguments += '--coverage', '--coverage-output-format', 'cobertura', '--coverage-output', (Join-Path $root "artifacts/coverage-$($project.Name).xml")
    }
    & $exe.FullName @arguments
    if ($LASTEXITCODE -ne 0) { $failed = $LASTEXITCODE }
}
exit $failed
