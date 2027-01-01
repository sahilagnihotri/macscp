# TLDR

MacSCP is an SFTP client with two panes, like WinSCP: your PC on the left, a server on the right. Pre-alpha.

| | Windows | macOS |
|---|---|---|
| State | Works: login, transfers, tabs, editing, compare and synchronise, installer | Core only, no window yet. Not built since the move to `platform/osx` |
| Code | `platform/windows`, C#, .NET 11, WPF | `platform/osx`, Swift |
| Guide | [README](platform/windows/README.md), [developer guide](platform/windows/ARCHITECTURE.md) | [developer guide](platform/osx/ARCHITECTURE.md) |

## Use it on Windows

1. Run `platform/windows/artifacts/installer/MacSCP-<version>-setup.exe`. No administrator rights needed. Windows may warn about an
   unknown publisher, because the certificate is self-signed. For a PC with an ARM processor there is
   `MacSCP-<version>-setup-arm64.exe`, which was never run on one.
2. Enter server, user and password or key. Compare the fingerprint the first time.
3. F5 copies, F6 moves, F4 edits in your editor, F8 deletes, Ctrl+S synchronises, Ctrl+N opens another server.

A delete on the server is final. One on this PC goes to the Recycle Bin.

## Work on it (Windows)

Needs .NET SDK 11, PowerShell 7, Git and Docker, and Inno Setup 7 and the Windows SDK for the installer. In `platform/windows`:

| Command | Does |
|---|---|
| `dotnet run --project src/MacSCP.App -- --profile C:\Temp\macscp` | Runs the app with settings of its own |
| `scripts/test.ps1` | Builds and tests everything. `-Release` for the optimised build |
| `python scripts/falsify.py` | Puts defects in, one at a time, and checks that a test notices |
| `scripts/installer.ps1` | Builds the two signed installers, x64 and ARM64 |
| `scripts/test-installer.ps1` | Installs, tests, upgrades and removes it |

## Where to look

- Continuing in a new session or on a Mac: [HANDOVER.md](HANDOVER.md).
- What is open: [TODO.md](TODO.md). What was done: [Fixed.md](Fixed.md). Who works on what: [tasks.md](tasks.md).
- How the repository is put together: [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md).
- Why it is built this way: `docs/superpowers/specs/`. Plans: `documentation/plans/`.
