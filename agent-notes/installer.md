# Installer, notes of 2026-12-31

Everything here was run on one PC with Windows 11 (build 26300), .NET SDK 11.0.101, Inno Setup 7.1.1 and signtool 10.0.26100.0.

## Sizes and start times

| | With ReadyToRun | Without |
|---|---|---|
| Installed files | 151.6 MB | 143.2 MB |
| Setup | 51.68 MB | 48.44 MB (not signed) |
| First start after publishing, two rounds | 1014 and 1284 ms | 1358 and 1959 ms |
| Next 30 starts, median | 680 ms | 697 ms |
| Next 30 starts, quartiles | 606 and 854 ms | 609 and 1052 ms |

Measured from process start to the first visible window with a title, on a hidden desktop, the two builds in turn. Other work ran on
the PC. The median differs by less than the noise. The first start was faster both times, but that is two samples, and the PC was not
restarted before them. ReadyToRun stays on: it costs 3 MB of download and may help the first start.

WPF's other languages were left out (`SatelliteResourceLanguages=en`). Together with the pdb files this took the folder from 160.0 to 151.6 MB.

## Results

* `scripts/installer.ps1`: 41 s in the first run.
* `scripts/test-installer.ps1`: passed. The end to end test ran against the installed program: total 1, succeeded 1, skipped 0, 87 s.
* `scripts/test-installer.ps1 -Falsify`: 322 s, 10 of 10 judged correctly. The unbroken one passed. Refused: a changed byte (HashMismatch),
  an unsigned dll and an unsigned uninstaller (NotSigned), old files left, app not closed, program not replaced first, uninstaller that
  does not look for a running app, settings removed, start menu entry left.
* The first version of the test missed two of these. It removed the app only after an "older version" had been installed over it, and the
  uninstaller of that one hid the mistake. Now the installer under test is also removed on its own.
* A second test run while MacSCP was installed stopped with an error and changed nothing.
* A test filter without a match gives exit code 8 and does not pass the check for one test. A wrong `MACSCP_EXE` makes the end to end test fail.

## Found on the way

* `dotnet publish -r win-x64` writes the runtime into `src/MacSCP.Core/packages.lock.json`. The scripts leave `-r` out, because the project
  names the runtime, and use locked mode.
* `New-SelfSignedCertificate` puts the certificate into `CurrentUser\My` and also a public copy into `CurrentUser\CA` (intermediate
  certificates). That grants no trust: Windows still reports an untrusted root. The copy was left there.
* Inno's uninstaller does not close programs, so `MacSCP.iss` checks for a running app itself.
* Restart Manager closes the app on a hidden desktop when the installer runs on the same one. The app ended with code 0 and saved its state.

## Not verified

* `-Timestamp`: not run, because it contacts an outside service.
* An upgrade while a transfer runs. The app asks a question then, and nobody has tried what the installer does meanwhile.
* The visible wizard, the desktop icon, and the SmartScreen warning on a downloaded copy.
* Another PC, Windows 10, and Windows on Arm (allowed by the installer, through emulation).
