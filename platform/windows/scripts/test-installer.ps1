#requires -Version 7
<#
.SYNOPSIS
  Installs MacSCP for real into a new temporary folder, tests it there, upgrades it, removes it, and checks each step.
  Stops before it touches anything when MacSCP is already installed. All windows open on a desktop that nobody sees.
.EXAMPLE
  scripts/test-installer.ps1                    tests artifacts/installer, builds it first when it is missing or older than the sources
  scripts/test-installer.ps1 -Falsify           builds broken installers and checks that this test refuses each of them
  scripts/test-installer.ps1 -Setup FILE        tests another installer. Its MacSCP.cer must lie next to it
  scripts/test-installer.ps1 -Arm64             tests only that the setup for ARM64 is signed and refuses on this PC. On a PC with an ARM
                                                processor give that setup with -Setup instead, and everything is tested
  scripts/test-installer.ps1 -SkipEndToEnd      without the four end to end tests and the upgrade during a transfer (3 min, need the disposable SFTP container)
  scripts/test-installer.ps1 -SkipEndToEnd -Transfer     with the upgrade during a transfer all the same
#>
param([string]$Setup, [switch]$SkipEndToEnd, [switch]$Transfer, [switch]$Arm64, [switch]$Falsify)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$script = Join-Path $root 'installer/MacSCP.iss'
$appId = [regex]::Match((Get-Content $script -Raw), '(?m)^AppId=\{(\{[0-9A-F-]+\})').Groups[1].Value
if (-not $appId) { throw 'No AppId in installer/MacSCP.iss.' }
$entry = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\${appId}_is1"
$startMenu = Join-Path ([Environment]::GetFolderPath('Programs')) 'MacSCP.lnk'
$desktopIcon = Join-Path ([Environment]::GetFolderPath('Desktop')) 'MacSCP.lnk'
$iscc = @("$env:LOCALAPPDATA\Programs", $env:ProgramFiles, ${env:ProgramFiles(x86)}) |
    ForEach-Object { Join-Path $_ 'Inno Setup 7\ISCC.exe' } | Where-Object { Test-Path $_ } | Select-Object -First 1
$ours = 'MacSCP.exe', 'MacSCP.dll', 'MacSCP.Core.dll'

function Assert($condition, [string]$what) {
    if (-not $condition) { throw "FAILED: $what" }
    Write-Host "  ok: $what"
}

function New-WorkFolder {
    $folder = Join-Path ([IO.Path]::GetTempPath()) "macscp-installer-$([guid]::NewGuid().ToString('N'))"
    (New-Item -ItemType Directory $folder).FullName
}

# ---------------------------------------------------------------- broken installers

if ($Falsify) {
    $built = Join-Path $root 'artifacts/installer'
    $payload = (Get-ChildItem (Join-Path $root 'artifacts/publish/publish') -Recurse -Filter MacSCP.exe).DirectoryName
    if (-not $payload -or -not (Test-Path "$built/MacSCP.cer")) { throw 'Run scripts/installer.ps1 first.' }
    $signtool = Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin\*\x64\signtool.exe" | Sort-Object { [version]$_.Directory.Parent.Name } | Select-Object -Last 1 -ExpandProperty FullName
    $thumbprint = [Security.Cryptography.X509Certificates.X509CertificateLoader]::LoadCertificateFromFile("$built/MacSCP.cer").Thumbprint
    $version = (Get-ChildItem $built -Filter 'MacSCP-*-setup.exe').VersionInfo.FileVersionRaw.ToString(3)
    $text = Get-Content $script -Raw
    $swap = {
        param($from, $to)
        if (-not $text.Contains($from)) { throw "installer/MacSCP.iss no longer has: $from" }
        $text.Replace($from, $to)
    }
    # Name, what the test must say, changes to a copy of the app, changes to a copy of the script.
    $broken = @(
        @{ Name = 'nothing broken'; Says = $null }
        @{ Name = 'one byte of a signed file changed'; Says = 'MacSCP.Core.dll is signed'; App = { param($p)
            $bytes = [IO.File]::ReadAllBytes("$p\MacSCP.Core.dll"); $bytes[$bytes.Length / 2] = $bytes[$bytes.Length / 2] -bxor 1; [IO.File]::WriteAllBytes("$p\MacSCP.Core.dll", $bytes) } }
        @{ Name = 'one file not signed'; Says = 'MacSCP.dll is signed'; App = { param($p)
            & $signtool remove /q /s "$p\MacSCP.dll" | Out-Null; if ($LASTEXITCODE -ne 0) { throw 'signtool remove failed' } } }
        @{ Name = 'uninstaller not signed'; Says = 'unins000.exe is signed'; Script = { & $swap 'SignedUninstaller=yes' 'SignedUninstaller=no' } }
        @{ Name = 'files of the old version stay'; Says = 'the files of the old version are gone'; Script = { & $swap "    RemoveStaleFiles;" "    ;" } }
        @{ Name = 'a running app is not closed'; Says = 'the upgrade succeeds'; Script = { & $swap 'CloseApplications=yes' 'CloseApplications=no' } }
        @{ Name = 'a running app is ended by force'; Says = 'an upgrade during a transfer stops'; More = '-Transfer'; Script = { & $swap 'CloseApplications=yes' 'CloseApplications=force' } }
        @{ Name = 'the program is not replaced first'; Says = 'a blocked upgrade changes nothing'; Script = {
            (& $swap 'Source: "{#Payload}\MacSCP.exe"; DestDir: "{app}"; Flags: ignoreversion' '').Replace('Excludes: "\MacSCP.exe"; ', '') } }
        @{ Name = 'uninstalling does not look for a running app'; Says = 'the uninstaller refuses'; Script = { & $swap 'function InitializeUninstall: Boolean' 'function NotCalled: Boolean' } }
        @{ Name = 'uninstalling removes the settings'; Says = 'the settings are still there'; Script = {
            & $swap '[Code]' "[UninstallDelete]`r`nType: files; Name: `"{app}\..\profile\state.json`"`r`n`r`n[Code]" } }
        @{ Name = 'an entry in the start menu stays'; Says = 'the start menu entry is gone'; Script = {
            & $swap 'Name: "{autoprograms}\MacSCP"; Filename: "{app}\MacSCP.exe"' 'Name: "{autoprograms}\MacSCP"; Filename: "{app}\MacSCP.exe"; Flags: uninsneveruninstall' } }
        @{ Name = 'nothing broken, for ARM64'; Says = $null; Arm64 = $true }
        @{ Name = 'the setup for ARM64 installs on any PC'; Says = 'refuses on a PC without an ARM processor'; Arm64 = $true; Script = {
            & $swap 'ArchitecturesAllowed=arm64' 'ArchitecturesAllowed=x64compatible' } }
    )
    $work = Join-Path $root 'artifacts/falsify-installer'
    $wrong = 0
    foreach ($b in $broken) {
        if (Test-Path $work) { Remove-Item $work -Recurse -Force }
        New-Item -ItemType Directory "$work/installer", "$work/out" | Out-Null
        Copy-Item $payload "$work/app" -Recurse
        Copy-Item "$built/MacSCP.cer" "$work/out"
        if ($b.App) { & $b.App "$work/app" }
        $changed = $b.Script ? (& $b.Script) : $text
        [IO.File]::WriteAllText("$work/installer/MacSCP.iss", $changed.Replace('..\src\MacSCP.App\MacSCP.ico', (Join-Path $root 'src\MacSCP.App\MacSCP.ico')))
        $define = @($b.Arm64 ? '/DArm64' : $null) -ne $null
        & $iscc --quiet --no-compression --no-ide-signtools @define "/DAppVersion=$version" "/DPayload=$work\app" "--output-dir=$work\out" '--output-filename=broken-setup' `
            "--signtool=macscp=`$q$signtool`$q sign /q /sha1 $thumbprint /fd sha256 `$f" "$work\installer\MacSCP.iss" | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "The installer for '$($b.Name)' did not build." }
        $output = pwsh -NoProfile -File $PSCommandPath -Setup "$work\out\broken-setup.exe" -SkipEndToEnd @(@($b.More, ($b.Arm64 ? '-Arm64' : $null)) -ne $null) 2>&1 | Out-String
        $code = $LASTEXITCODE
        # The last one: PowerShell shows the line of the script before it.
        $failure = [regex]::Match($output, 'FAILED: [^\r\n\x1b]*', 'RightToLeft').Value
        $right = $b.Says ? ($code -ne 0 -and $failure.Contains($b.Says)) : ($code -eq 0)
        if (-not $right) { $wrong++; Write-Host $output }
        Write-Host ('{0}  {1}: exit {2} {3}' -f ($right ? 'right' : 'WRONG'), $b.Name, $code, $failure)
        if (Test-Path $entry) { throw "The test left an uninstall entry behind: $entry" }
    }
    Remove-Item $work -Recurse -Force
    Write-Host "$($broken.Count) installers, $wrong judged wrongly."
    exit ($wrong -eq 0 ? 0 : 1)
}

# ---------------------------------------------------------------- the test

if (-not $Setup) {
    $folder = Join-Path $root 'artifacts/installer'
    $built = Get-ChildItem $folder -Filter 'MacSCP-*-setup.exe' -ErrorAction Ignore | Select-Object -First 1
    $newest = (git -C $root ls-files src installer Directory.Build.props | ForEach-Object { Get-Item (Join-Path $root $_) } | Measure-Object LastWriteTimeUtc -Maximum).Maximum
    if (-not $built -or $built.LastWriteTimeUtc -lt $newest) { & (Join-Path $PSScriptRoot 'installer.ps1') }
    $Setup = (Get-ChildItem $folder -Filter 'MacSCP-*-setup.exe' | Select-Object -First 1).FullName
    foreach ($line in Get-Content "$folder/SHA256SUMS.txt") {
        $sum, $name = $line -split '  ', 2
        Assert ((Get-FileHash "$folder/$name").Hash -eq $sum) "the checksum of $name"
    }
    $armSetup = $Setup -replace '-setup\.exe$', '-setup-arm64.exe'
    Assert (Test-Path $armSetup) 'there is a setup for ARM64 too'
    # It cannot be unpacked here without installing it, so this looks at the folder it was built from.
    $armApp = (Get-ChildItem (Join-Path $root 'artifacts/publish-arm64/publish') -Recurse -Filter MacSCP.exe).DirectoryName
    foreach ($name in 'MacSCP.exe', 'coreclr.dll') {
        $stream = [IO.File]::OpenRead("$armApp/$name")
        try { Assert ([Reflection.PortableExecutable.PEReader]::new($stream).PEHeaders.CoffHeader.Machine -eq 'Arm64') "$name for that setup is for ARM64" } finally { $stream.Dispose() }
    }
    if ($Arm64) { $Setup = $armSetup }
}
elseif ($Arm64) { $armSetup = (Resolve-Path $Setup).Path }
$Setup = (Resolve-Path $Setup).Path
$thumbprint = [Security.Cryptography.X509Certificates.X509CertificateLoader]::LoadCertificateFromFile((Join-Path (Split-Path $Setup) 'MacSCP.cer')).Thumbprint
$version = (Get-Item $Setup).VersionInfo.FileVersionRaw.ToString(3)

foreach ($present in @($entry, $startMenu, $desktopIcon) | Where-Object { Test-Path $_ }) {
    throw "MacSCP is installed on this PC ($present). This test installs and removes it, so it stops here and changes nothing."
}

# The words Windows has for a signature whose hash is right and whose root is not trusted, in the language of this PC.
$untrusted = [ComponentModel.Win32Exception]::new([int]0x800B0109).Message
function Assert-Signed([string]$file) {
    $s = Get-AuthenticodeSignature -LiteralPath $file
    $right = $s.SignerCertificate.Thumbprint -eq $thumbprint -and
        ($s.Status -eq 'NotTrusted' -or ($s.Status -eq 'UnknownError' -and $s.StatusMessage.Trim() -eq $untrusted.Trim()))
    Assert $right "$(Split-Path $file -Leaf) is signed by us, unchanged, and not trusted by Windows ($($s.Status))"
}
function Get-Content-Hashes([string]$folder) {
    (Get-ChildItem $folder -Recurse -File | Sort-Object FullName | ForEach-Object { "$($_.FullName) $((Get-FileHash -LiteralPath $_.FullName).Hash)" }) -join "`n"
}
function Get-RealSettings {
    $folder = Join-Path $env:APPDATA 'MacSCP'
    (Test-Path $folder) ? (Get-Content-Hashes $folder) : 'none'
}

Add-Type -Path (Join-Path $root 'installer/HiddenDesktop.cs'), (Join-Path $root 'tests/MacSCP.App.Tests/SlowLink.cs')
$work = New-WorkFolder
$app = Join-Path $work 'app'
$exe = Join-Path $app 'MacSCP.exe'
$settings = Join-Path $work 'profile\state.json'
$silent = '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART'
$desktop = [HiddenDesktop]::new()
$running = $null
$realSettings = Get-RealSettings
$log = 0
# Another container of the same image, for example when the usual one is busy. Only for the upgrade during a transfer.
$server = $env:MACSCP_TEST_CONTAINER ?? 'macscp-test-sftp'
$port = [int]($env:MACSCP_TEST_PORT ?? 2222)
$line = $null
$remote = "/home/tester/data/installer-$([guid]::NewGuid().ToString('N'))"
function Install([string]$file, [string]$more = '') {
    $desktop.Run($file, "$silent /CURRENTUSER /DIR=`"$app`" /LOG=`"$work\setup-$((++$script:log)).log`" $more", 300)
}
function Uninstall { $desktop.Run((Join-Path $app 'unins000.exe'), "$silent /LOG=`"$work\uninstall-$((++$script:log)).log`"", 120) }
function Start-App {
    $process = $desktop.Start($exe, "--profile `"$work\profile`"")
    $desktop.WaitForWindow($process, 60) | Out-Null
    $process
}

function Invoke-Server([string]$command) {
    $answer = docker exec -u tester $server sh -c $command
    if ($LASTEXITCODE -ne 0) { throw "The test server refused: $command. scripts/test.ps1 starts it." }
    $answer
}
function Wait-For([scriptblock]$done, [string]$what) {
    for ($end = (Get-Date).AddMinutes(3); -not (& $done); Start-Sleep -Milliseconds 300) { if ((Get-Date) -gt $end) { throw "FAILED: waited in vain for $what" } }
}
# The windows are on the hidden desktop, so the program that works them must run there too.
function Drive([string[]]$steps) {
    $result = Join-Path $work 'drive.txt'
    $code = $desktop.Run((Get-Process -Id $PID).Path, "-NoProfile -File `"$root\installer\drive.ps1`" -Id $($running.Id) -Out `"$result`" -Do `"$($steps -join '|')`"", 300)
    if ($code -ne 0) { throw "FAILED: $(Get-Content $result -Raw)" }
}
function Start-Upload([string]$name) {
    $script:running = Start-App
    Drive 'put Host 127.0.0.1', "put Port $($line.Port)", 'put Username tester', 'put Secret testpass', "put RemoteDirectory $remote", "put LocalDirectory $work\files",
        'click Login', 'click AnswerTrustonce', "pick LocalList $name", 'click ToolUpload'
    Wait-For { Invoke-Server "ls $remote" | Where-Object { $_ -like "$name.*.macscp-part" } } "the upload of $name to begin"
}
function Assert-Arrived([string]$name, [string]$what) {
    $line.BytesPerSecond = 100MB
    Wait-For { (Invoke-Server "ls $remote") -contains $name } "$name on the server"
    Assert ((Invoke-Server "sha256sum $remote/$name").Split(' ')[0] -eq (Get-FileHash "$work\files\$name").Hash) $what
}

# No PC with an ARM processor is needed for this. What the setup does on one is not tested here.
function Assert-RefusedWithoutArm([string]$file) {
    Write-Host "Trying $file"
    Assert-Signed $file
    if ([Runtime.InteropServices.RuntimeInformation]::OSArchitecture -eq 'Arm64') { Write-Host '  SKIPPED: this PC has an ARM processor'; return }
    $code = Install $file
    $said = Get-Content "$work\setup-$log.log" -Raw
    Assert ($code -ne 0 -and $said.Contains('For this PC, take the setup without arm64 in its name.')) "it refuses on a PC without an ARM processor, and says why (exit code $code)"
    Assert (-not (Test-Path $app) -and -not (Test-Path $entry) -and -not (Test-Path $startMenu)) 'it has changed nothing'
}

# The user decides, and in both cases nothing of the transfer is lost.
function Assert-UpgradeDuringTransfer {
    Write-Host 'Upgrading during a transfer'
    Invoke-Server "mkdir $remote" | Out-Null
    New-Item -ItemType Directory "$work\files" | Out-Null
    foreach ($name in 'first.bin', 'second.bin') {
        $bytes = [byte[]]::new(60MB); [Random]::new().NextBytes($bytes); [IO.File]::WriteAllBytes("$work\files\$name", $bytes)
    }
    $script:line = [MacSCP.App.Tests.SlowLink]::new($port, 200KB)
    $before = Get-Content-Hashes $app

    Start-Upload 'first.bin'
    Assert ((Install $Setup) -ne 0 -and -not $running.HasExited) 'an upgrade during a transfer stops, and the app goes on'
    Assert ((Get-Content-Hashes $app) -eq $before) 'it has changed nothing'
    Drive 'wait AnswerQuit', 'click AnswerCancel', 'gone AnswerQuit'
    Assert-Arrived 'first.bin' 'the app asked, the answer was no, and the file arrived complete'
    $running.Kill(); $running.WaitForExit()

    $line.BytesPerSecond = 200KB
    Start-Upload 'second.bin'
    Assert ((Install $Setup) -ne 0) 'the next upgrade during a transfer stops too'
    Drive 'click AnswerQuit'
    Assert ($running.WaitForExit(60000) -and $running.ExitCode -eq 0) 'the answer was yes, and the app ended normally'
    $part = [string](Invoke-Server "stat -c %s $remote/second.bin.*.macscp-part")
    Assert ([long]$part -gt 0) "what had arrived is kept ($part bytes)"
    Assert ((Install $Setup) -eq 0) 'now the upgrade succeeds'
    Start-Upload 'second.bin'
    Assert-Arrived 'second.bin' 'the same transfer in the new version completes the file'
    Assert (-not ((Invoke-Server "ls $remote") -like '*.macscp-part')) 'no part file is left'
    $running.Kill(); $running.WaitForExit(); $script:running = $null
}

# Tried while the app runs, then for real.
function Assert-Removal {
    Write-Host 'Removing'
    $script:running = Start-App
    $before = Get-Content-Hashes $app
    Assert ((Uninstall) -ne 0) 'the uninstaller refuses while the app runs'
    Assert ((Get-Content-Hashes $app) -eq $before -and (Test-Path $entry) -and -not $running.HasExited) 'a refused removal changes nothing'
    $running.Kill(); $running.WaitForExit(); $script:running = $null
    $saved = Get-Content $settings -Raw
    Assert ((Uninstall) -eq 0) 'the removal succeeds'
    # The last steps run in a copy of the uninstaller, after the first one has ended.
    for ($i = 0; $i -lt 100 -and ((Test-Path $app) -or (Test-Path $entry)); $i++) { Start-Sleep -Milliseconds 200 }
    Assert (-not (Test-Path $app)) 'the folder is gone'
    Assert (-not (Test-Path $entry)) 'the uninstall entry is gone'
    Assert (-not (Test-Path $startMenu)) 'the start menu entry is gone'
    Assert ((Test-Path $settings) -and (Get-Content $settings -Raw) -eq $saved) 'the settings are still there, unchanged'
    Assert ((Get-RealSettings) -eq $realSettings) 'the settings of the user of this PC are untouched'
}

try {
    New-Item -ItemType Directory (Split-Path $settings) | Out-Null
    Set-Content $settings '{ "ShowHidden": false }'
    if ($armSetup) { Assert-RefusedWithoutArm $armSetup }
    if ($Arm64) { Write-Host 'PASSED'; return }
    Write-Host "Installing $Setup"
    Assert-Signed $Setup
    Assert ((Install $Setup) -eq 0) 'the installation succeeds'
    foreach ($name in $ours + 'unins000.exe') { Assert-Signed (Join-Path $app $name) }
    $listed = @(Get-Content "$app\files.txt") + 'unins000.exe', 'unins000.dat', 'unins000.msg' | Sort-Object
    $present = Get-ChildItem $app -Recurse -File | ForEach-Object { [IO.Path]::GetRelativePath($app, $_.FullName) } | Sort-Object
    Assert ($listed.Count -gt 100 -and -not (Compare-Object $listed $present)) "the folder has exactly the $($listed.Count) files of the list"
    Assert (-not (Compare-Object @('coreclr.dll', 'PresentationFramework.dll', 'Tmds.Ssh.dll') $present | Where-Object SideIndicator -eq '<=')) '.NET, WPF and the SSH library are included'
    $values = Get-ItemProperty $entry
    Assert ($values.DisplayName -eq "MacSCP $version" -and $values.DisplayVersion -eq $version -and $values.InstallLocation.TrimEnd('\') -eq $app) "the uninstall entry says MacSCP $version in this folder"
    Assert ((New-Object -ComObject WScript.Shell).CreateShortcut($startMenu).TargetPath -eq $exe) 'the start menu entry starts this program'
    Assert (-not (Test-Path $desktopIcon)) 'there is no desktop icon'

    if ($SkipEndToEnd) { Write-Host '  SKIPPED: the end to end test' }
    else {
        $tests = Join-Path $root 'tests/MacSCP.App.Tests/bin/Debug/net11.0-windows/win-x64/MacSCP.App.Tests.exe'
        # A build in progress takes the program away for a moment, or leaves it unable to start. A test that ran and failed is not repeated.
        for ($try = 1; ; $try++) {
            $output = ''
            if (Test-Path $tests) {
                $before = $env:MACSCP_EXE
                $env:MACSCP_EXE = $exe
                try { $output = & $tests --progress off --timeout 6m --filter-class '*EndToEndTests' 2>&1 | Out-String; $code = $LASTEXITCODE }
                catch { $output = "$_" }
                finally { $env:MACSCP_EXE = $before }
            }
            if ($output -match '(?m)^\s*total:\s*[1-9]' -or $try -eq 4) { break }
            Write-Host "  The end to end test did not start. Trying again in a minute. $output"
            Start-Sleep 60
        }
        if (-not $output) { throw "FAILED: $tests is missing. Build it with scripts/test.ps1." }
        Write-Host $output
        Assert ($code -eq 0 -and $output -match '(?m)^\s*total:\s*4\s*$' -and $output -match '(?m)^\s*succeeded:\s*4\s*$' -and $output -match '(?m)^\s*skipped:\s*0\s*$') 'all four end to end tests ran against the installed program and passed, none was skipped'
    }

    # An older version for the upgrade: the same app with two more files and one that differs.
    $old = Join-Path $work 'old'
    New-Item -ItemType Directory "$old\app\old folder" -Force | Out-Null
    Get-Content "$app\files.txt" | ForEach-Object { New-Item -ItemType Directory -Force (Split-Path "$old\app\$_") | Out-Null; Copy-Item -LiteralPath "$app\$_" "$old\app\$_" }
    Set-Content "$old\app\old-part.dll" 'old'
    Set-Content "$old\app\old folder\old.txt" 'old'
    [IO.File]::AppendAllText("$old\app\Accessibility.dll", 'old')
    Add-Content "$old\app\files.txt" 'old-part.dll', 'old folder\old.txt'
    # Not signed: only its files matter.
    & $iscc --quiet --no-compression --no-signing --no-ide-signtools '/DAppVersion=0.0.9' "/DPayload=$old\app" "--output-dir=$old" '--output-filename=old-setup' $script | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'The installer of the older version did not build.' }

    # Before anything else is installed: the uninstaller of the older version would hide a mistake in this one.
    Assert-Removal

    Write-Host 'Upgrading'
    Assert ((Install "$old\old-setup.exe") -eq 0) 'the older version installs'
    Assert ((Get-ItemProperty $entry).DisplayVersion -eq '0.0.9' -and (Test-Path "$app\old-part.dll") -and (Test-Path "$app\old folder\old.txt")) 'the older version is there with its files'
    Set-Content "$app\not ours.txt" 'somebody put this here'

    $running = Start-App
    $before = Get-Content-Hashes $app
    Assert ((Install $Setup '/NOCLOSEAPPLICATIONS') -ne 0) 'an upgrade that may not close the running app fails'
    Assert ((Get-Content-Hashes $app) -eq $before -and -not $running.HasExited) 'a blocked upgrade changes nothing'
    Remove-Item $settings
    Assert ((Install $Setup) -eq 0) 'the upgrade succeeds while the app runs'
    Assert ($running.WaitForExit(1000) -and $running.ExitCode -eq 0) 'the running app was closed and ended normally'
    Assert (Test-Path $settings) 'it saved its settings while closing'
    $running = $null
    Assert (-not (Test-Path "$app\old-part.dll") -and -not (Test-Path "$app\old folder")) 'the files of the old version are gone'
    Assert (Test-Path "$app\not ours.txt") 'a file that is not ours is still there'
    Remove-Item "$app\not ours.txt"
    $present = Get-ChildItem $app -Recurse -File | ForEach-Object { [IO.Path]::GetRelativePath($app, $_.FullName) } | Sort-Object
    Assert (-not (Compare-Object $listed $present)) 'the folder has exactly the files of the new version'
    Assert ((Get-ItemProperty $entry).DisplayVersion -eq $version) "the uninstall entry says $version again"
    foreach ($name in $ours + 'unins000.exe') { Assert-Signed (Join-Path $app $name) }
    if ($SkipEndToEnd -and -not $Transfer) { Write-Host '  SKIPPED: the upgrade during a transfer' } else { Assert-UpgradeDuringTransfer }
    Assert-Removal
    Write-Host 'PASSED'
}
finally {
    # Only what this run installed: before it, there was no entry and no shortcut.
    if ($running -and -not $running.HasExited) { $running.Kill(); $running.WaitForExit() }
    if ((Test-Path $entry) -and (Get-ItemProperty $entry).InstallLocation.TrimEnd('\') -eq $app) {
        try { Uninstall | Out-Null } catch { Write-Warning "$_" }
        for ($i = 0; $i -lt 50 -and (Test-Path $entry); $i++) { Start-Sleep -Milliseconds 200 }
        if (Test-Path $entry) { Write-Warning "An uninstall entry is left: $entry" }
    }
    if ((Test-Path $startMenu) -and (New-Object -ComObject WScript.Shell).CreateShortcut($startMenu).TargetPath -eq $exe) { Remove-Item $startMenu }
    $desktop.Dispose()
    if ($line) { $line.Dispose(); docker exec -u tester $server rm -rf $remote }
    for ($i = 0; $i -lt 20 -and (Test-Path $work); $i++) { try { Remove-Item $work -Recurse -Force } catch { Start-Sleep -Milliseconds 500 } }
    if (Test-Path $work) { Write-Warning "Left behind: $work" }
}
