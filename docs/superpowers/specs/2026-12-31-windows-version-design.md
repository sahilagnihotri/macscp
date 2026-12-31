# MacSCP for Windows design

Status: PROCEEDING 2026-12-31. The user asked for the Windows build, the folder split and a self-signed
installer, and has a standing rule not to wait for answers. Choices marked (my call) were not confirmed.

## Intent

The user wants a client of their own on both systems ("self sufficient"), so that Windows does not depend on
WinSCP and macOS does not depend on a substitute for it. This replaces the "no Windows builds" non-goal in the
2026-12-12 design. Everything else in that design still applies: Commander layout, SFTP only, no silent
acceptance of changed host keys, no secrets in files.

## Repository layout

```
platform/osx/       Swift package, tests, Vendor, build scripts (moved, sources unchanged)
platform/windows/   .NET solution, tests, scripts, installer
shared/test-server/ the disposable OpenSSH container both test suites use
docs/, documentation/, TODO.md, tasks.md, Fixed.md   one set for both
```

## Approaches considered

1. **Share the Swift core, build a Windows UI on top.** One transfer engine. Rejected: the core is written on
   Darwin calls (`O_NOFOLLOW`, `getuid`, Keychain, `DispatchSerialQueue` executor), so sharing it means
   rewriting code that is already verified on the Mac, on a machine that cannot run the Mac tests. The WinUI
   bindings for Swift are at version 0.2.1. A C# UI over a Swift DLL adds an interop layer and two toolchains.
2. **Native .NET app, same architecture and rules, own implementation.** Chosen (my call). WPF and the SDK are
   installed, so it can be built, run and tested here. Cost: about 1600 lines of logic exist twice and can
   drift. Mitigation: same module names, same file format, same container, tests named after the same rules.
3. **One cross platform UI (Avalonia, Tauri, Electron) replacing both.** Rejected: throws away the verified Mac
   core and breaks the "native" goal of the first design.

## SSH library

| | Tmds.Ssh 0.91.0 | SSH.NET 2026.0.1 | libssh2 through P/Invoke |
|---|---|---|---|
| Deleting a symlink | removes the link (measured) | resolves the path first, so removes the TARGET (source read) | removes the link |
| lstat, private create mode, attributes on open handle | yes | no public API | yes |
| ssh-agent on Windows, known_hosts | built in | separate package, none | built in |
| Native build needed | no | no | OpenSSL and Perl |

Chosen: Tmds.Ssh, MIT licensed. It is pre 1.0, so the version is pinned and all use sits behind `SftpSession`.
Measured against the test container: 11 MB/s up with one request in flight, 133 MB/s with 16. Transfers use 16.

Gaps in the library that our code closes:
- It treats a host recorded only through a wildcard line as unknown when the key differs, and ignores an
  unreadable known_hosts file. Our own `KnownHosts` check fails closed in both cases.
- It reports success when deleting a missing file. We look first and report `NoSuchFile`.

## Architecture

- `MacSCP.Core`: no UI. `Sftp/` (session, known hosts, transfers), `Files/` (IFileSource, local and remote),
  `Transfers/` (queue, state machine, naming, speed), `Sites/` (JSON store, Credential Manager, ssh_config).
- `MacSCP.App`: WPF, .NET 11, self contained.
- `sites.json` has the same format as on the Mac, stored in `%APPDATA%\MacSCP`. Secrets go to Windows
  Credential Manager under `MacSCP/<site id>`.

## Where Windows differs from the Mac

- **Names.** A server file can be called `a:b`, `CON`, `x.` or `a\b`. Windows would write to an alternate data
  stream, a device, or a different file. Such names are refused on download with a clear reason, never altered
  silently. Two remote names that differ only in case collide locally and go through the conflict prompt.
- **Links.** Reparse points (symlinks and junctions) are never followed or resumed into. Part files are created
  with CreateNew; a resume checks for a reparse point and a hard link count of one on the open handle.
- **Permissions.** Windows has no mode bits. Uploads get 0644, or keep the mode of the file they replace.
- **Delete guard.** Refuses drive roots, the profile folder and its parents, and top level folders.
- **Upload resume** backs up by one pipeline window (16 x 32 KB), because a server may apply writes out of order.

## UI

Same sketch as the first design. Keys follow WinSCP's published Commander map: Tab, F2, F5, F6, F7, F8, F9,
F10, Del, Ctrl+R, Backspace, Ctrl+H, Ctrl+N, Alt+Left and Alt+Right. Classic dense look, light and dark.

## Installer

Inno Setup 7, per user, no administrator rights. Its licence allows any use; the authors ask commercial users to
buy a licence. MSIX was rejected: Windows refuses a self-signed MSIX until an administrator trusts the
certificate. WiX 7 needs an accepted EULA and, above a revenue limit, a fee.

The app and the installer are signed with a self-signed certificate created in the current user's store. What
that gives: tamper evidence and a constant publisher. What it does not give: SmartScreen still warns, exactly as
for an unsigned file, on any PC that does not trust the certificate. The installer never adds the certificate to
a trust store by itself. The private key never enters the repository.

## Non-goals

The first design's non-goals, minus Windows. Also no ARM64 build yet, and no automatic update.
