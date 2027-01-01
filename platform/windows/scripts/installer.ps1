#requires -Version 7
<#
.SYNOPSIS
  Builds the signed installers in artifacts/installer: MacSCP-<version>-setup.exe, MacSCP-<version>-setup-arm64.exe for
  PCs with an ARM processor, MacSCP.cer and SHA256SUMS.txt. Publishes the app and creates the certificate itself when needed. Needs Inno Setup 7 and the Windows SDK (signtool).
.EXAMPLE
  scripts/installer.ps1                  signed, without contact to the outside
  scripts/installer.ps1 -Timestamp       also asks a public service (DigiCert) for timestamps, so that the signatures
                                         stay valid after the certificate has ended
#>
param([switch]$Timestamp)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$out = Join-Path $root 'artifacts/installer'

$iscc = @("$env:LOCALAPPDATA\Programs", $env:ProgramFiles, ${env:ProgramFiles(x86)}) |
    ForEach-Object { Join-Path $_ 'Inno Setup 7\ISCC.exe' } | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) { throw 'Inno Setup 7 is missing. Install it from https://jrsoftware.org/isdl.php' }
$signtool = Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin\*\x64\signtool.exe" -ErrorAction Ignore |
    Sort-Object { [version]$_.Directory.Parent.Name } | Select-Object -Last 1 -ExpandProperty FullName
if (-not $signtool) { throw 'signtool.exe is missing. Install the Windows SDK with its signing tools.' }

$builds = @(
    @{ Payload = & (Join-Path $PSScriptRoot 'publish.ps1'); Suffix = ''; Define = @() }
    @{ Payload = & (Join-Path $PSScriptRoot 'publish.ps1') -Arm64; Suffix = '-arm64'; Define = @('/DArm64') }
)
# From the one place that has it, Directory.Build.props.
$version = dotnet msbuild (Join-Path $root 'src/MacSCP.App/MacSCP.App.csproj') -getProperty:Version
if ($LASTEXITCODE -ne 0 -or $version -notmatch '^\d+\.\d+\.\d+$') { throw "No usable version: $version" }

# Results of an earlier run must not pass for those of this one.
New-Item -ItemType Directory -Force $out | Out-Null
Get-ChildItem $out -File | Remove-Item
$thumbprint = & (Join-Path $PSScriptRoot 'certificate.ps1') -Export (Join-Path $out 'MacSCP.cer')

$sign = @('sign', '/q', '/sha1', $thumbprint, '/fd', 'sha256', '/d', 'MacSCP')
if ($Timestamp) { $sign += '/tr', 'http://timestamp.digicert.com', '/td', 'sha256' }
foreach ($build in $builds) {
    $payload = $build.Payload
    $define = $build.Define
    $ours = 'MacSCP.exe', 'MacSCP.dll', 'MacSCP.Core.dll' | ForEach-Object { Join-Path $payload $_ }
    & $signtool @sign @ours | Out-Host
    if ($LASTEXITCODE -ne 0) { throw 'Signing the app failed.' }

    # The next version removes what is in this list and no longer in its own.
    $names = @(Get-ChildItem $payload -Recurse -File | ForEach-Object { [IO.Path]::GetRelativePath($payload, $_.FullName) }) + 'files.txt'
    [IO.File]::WriteAllLines((Join-Path $payload 'files.txt'), [string[]]($names | Sort-Object -Unique))

    & $iscc --quiet @define "/DAppVersion=$version" "/DPayload=$payload" "--output-dir=$out" "--output-filename=MacSCP-$version-setup$($build.Suffix)" --no-ide-signtools `
        "--signtool=macscp=`$q$signtool`$q $($sign -join ' ') `$f" (Join-Path $root 'installer/MacSCP.iss') | Out-Host
    if ($LASTEXITCODE -ne 0) { throw 'Inno Setup failed.' }
}

$sums = Get-ChildItem $out -File | Sort-Object Name | ForEach-Object { "$((Get-FileHash $_ -Algorithm SHA256).Hash.ToLowerInvariant())  $($_.Name)" }
[IO.File]::WriteAllText((Join-Path $out 'SHA256SUMS.txt'), ($sums -join "`n") + "`n")
Get-ChildItem $out -File | ForEach-Object { Write-Host ('{0}  {1:N2} MB' -f $_.FullName, ($_.Length / 1MB)) }
