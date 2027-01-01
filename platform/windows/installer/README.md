# The Windows installer

| Command | What it does |
|---|---|
| `scripts/installer.ps1` | Publishes, signs and packs. Result in `artifacts/installer`: `MacSCP-<version>-setup.exe`, `MacSCP-<version>-setup-arm64.exe`, `MacSCP.cer`, `SHA256SUMS.txt` |
| `scripts/installer.ps1 -Timestamp` | The same with timestamps from a public service (DigiCert) |
| `scripts/test-installer.ps1` | Installs into a temporary folder, runs the end to end tests there, upgrades, also during a transfer, removes. Checks that the setup for ARM64 refuses here |
| `scripts/test-installer.ps1 -Arm64` | Only the check of the setup for ARM64, a few seconds |
| `scripts/test-installer.ps1 -Falsify` | Builds thirteen installers, eleven of them broken, and checks that the test judges each correctly |

Needed: the .NET SDK, Inno Setup 7 and the Windows SDK (signtool). The version is the one in `Directory.Build.props`.

## What it does on a PC

* It installs for one user into `%LOCALAPPDATA%\Programs\MacSCP`, without administrator rights. .NET is included.
* It adds an entry to the start menu and, if wanted, an icon on the desktop.
* An upgrade asks a running MacSCP to close and never ends it by force. If the program file is still in use, a silent upgrade
  stops before it has changed anything.
* **During a transfer, or while a file of the server is open in an editor, MacSCP refuses to close and asks you.** The setup says
  so and waits. Answer "Quit" in MacSCP and then "Try again" in the setup, or cancel the setup and let the transfer end. What has
  arrived is kept, and the same transfer started again goes on from there. A silent upgrade does not wait: it stops with exit code 5,
  and you start it again later.
* An upgrade removes files that only the previous version had. Files that somebody else put into the folder stay.
* The uninstaller does not start while MacSCP runs.
* **Uninstalling keeps your settings and sites** in `%APPDATA%\MacSCP`, saved passwords in the Windows Credential Manager, and
  your `known_hosts`. To remove those too, delete them by hand.

## PCs with an ARM processor

`MacSCP-<version>-setup-arm64.exe` installs the app built for ARM64. The setup itself is an x64 program, which Windows 11 on ARM
runs, and Windows 10 on ARM does not. Both setups use the same folder and the same entry in Windows, so one replaces the other.

**Nothing of this was run on a PC with an ARM processor.** Checked on an x64 PC: every program file is for ARM64 or for any
processor, the setup is signed, and it refuses with a message on a PC without such a processor and changes nothing. On an ARM PC
with the tools above, `scripts/test-installer.ps1 -Setup artifacts/installer/MacSCP-<version>-setup-arm64.exe` tests the rest.

## The signature

The certificate `CN=MacSCP` is self-signed. Windows does not trust it, so it warns about an unknown publisher, and SmartScreen may
too. The signature shows that a file was not changed after signing, if you compare the thumbprint of the certificate with one you
got from a source you trust. The installer adds no certificate to Windows, and neither do the scripts make it trusted.

The private key stays in the certificate store of the user who builds, and cannot be exported. On another PC, or after the
certificate has ended, `scripts/certificate.ps1` creates a new one with another thumbprint. Without `-Timestamp` the signatures
end with the certificate, after five years.
