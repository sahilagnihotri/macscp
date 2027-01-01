#requires -Version 7
<#
.SYNOPSIS
  Builds and runs the Windows tests. Starts the disposable SFTP containers when they are not up.
.EXAMPLE
  scripts/test.ps1                        debug build, all tests
  scripts/test.ps1 -Release               optimised build (native calls can behave differently there)
  scripts/test.ps1 -Coverage              also writes artifacts/coverage-<test program>.xml
  scripts/test.ps1 -Filter "*Transfer*"   only classes that match
#>
param([switch]$Release, [switch]$Coverage, [string]$Filter)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$repo = Split-Path (Split-Path $root)
$configuration = $Release ? 'Release' : 'Debug'

$up = docker ps --filter 'name=^macscp-test-sftp$' --format '{{.Names}}'
if ($LASTEXITCODE -ne 0) { throw 'Docker does not answer. Start Docker Desktop: the tests need the disposable SFTP containers.' }
# Git's own bash, because "bash" on PATH may be WSL. git.exe is in cmd, or in mingw64/bin when this was started from Git Bash.
$git = Split-Path (Get-Command git).Source
while ($git -and -not (Test-Path "$git/bin/bash.exe")) { $git = Split-Path $git }
if (-not $git) { throw 'The bash of Git for Windows is missing.' }
$bash = Join-Path $git 'bin/bash.exe'
if (-not $up) {
    & $bash (Join-Path $repo 'shared/test-server/sftp-server.sh') start
    if ($LASTEXITCODE -ne 0) { throw 'The test server did not start.' }
}
# The server that asks for one time codes. The first start builds its image.
& $bash (Join-Path $repo 'shared/test-server/otp-server.sh') ensure
if ($LASTEXITCODE -ne 0) { throw 'The test server for one time codes did not start.' }

dotnet build (Join-Path $root 'MacSCP.slnx') -c $configuration -v quiet -nologo
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

# Side by side: the end to end test mostly waits (about 2 s for each action), so it does not slow the others down.
$results = Get-ChildItem (Join-Path $root 'tests') -Directory | ForEach-Object -Parallel {
    $exe = Get-ChildItem (Join-Path $_ "bin/$using:configuration") -Recurse -Filter "$($_.Name).exe" | Select-Object -First 1
    # A skipped test counts as a failure: it would otherwise look like a pass.
    $arguments = @('--timeout', '12m', '--fail-skips', 'on', '--progress', 'off', '--parallel', 'all')
    if ($using:Filter) { $arguments += '--filter-class', $using:Filter, '--ignore-exit-code', '8' }
    if ($using:Coverage) {
        $arguments += '--coverage', '--coverage-output-format', 'cobertura', '--coverage-output', (Join-Path $using:root "artifacts/coverage-$($_.Name).xml")
    }
    $output = & $exe.FullName @arguments 2>&1 | Out-String
    [pscustomobject]@{ Output = $output; Code = $LASTEXITCODE }
}
$results.Output
$failed = @($results | Where-Object Code -ne 0)
exit ($failed.Count -eq 0 ? 0 : $failed[0].Code)
