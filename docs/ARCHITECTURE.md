# MacSCP: guide to the repository

MacSCP is an SFTP client with two panes, in the style of WinSCP Commander. It exists as two native programs that share
rules and tests, but no program code. Start here, then read the guide of the version you want to change:

- [Mac version](../platform/osx/ARCHITECTURE.md)
- [Windows version](../platform/windows/ARCHITECTURE.md)

| Version | Written in | SSH library | State |
|---|---|---|---|
| `platform/osx` | Swift | libssh2 and OpenSSL, built from archives in the repo | The parts below the window exist. The program only opens an empty window. The build and the tests have not been run on a Mac since the sources moved to `platform/osx` (TODO.md, W1-mac-verify) |
| `platform/windows` | C#, .NET and WPF | Tmds.Ssh | Complete app with an installer. Pre-alpha, open points are in TODO.md |

```mermaid
flowchart TB
    subgraph mac["platform/osx"]
        macapp["MacSCP: empty window, UI not written"] --> maccore["SFTPKit, FileSystemKit, TransferKit, SiteStore"]
        mactests["Swift tests"] --> maccore
    end
    subgraph win["platform/windows"]
        winapp["MacSCP.App: WPF windows"] --> wincore["MacSCP.Core"]
        wintests["C# tests"] --> winapp
        wintests --> wincore
    end
    subgraph shared["shared"]
        vectors["test-vectors: cases with the expected answer"]
        server["test-server: SFTP server in Docker"]
    end
    mactests --> vectors
    mactests --> server
    wintests --> vectors
    wintests --> server
```

## Folders

| Path | What |
|---|---|
| `platform/osx/` | Swift package, its tests, build scripts, and the archives of libssh2 and OpenSSL |
| `platform/windows/` | .NET solution, its tests, scripts and installer |
| `shared/test-server/` | The SFTP server that both test suites talk to |
| `shared/test-vectors/` | Cases that both versions must answer alike |
| `docs/` | This guide. `docs/superpowers/specs/` holds the designs |
| `documentation/plans/` | Plans. Finished ones are in `done/` |
| `scripts/dev/` | A helper for the owner's own development tool. Not needed to build, test or release |
| `README.md` | Short introduction |
| `TODO.md`, `Fixed.md`, `tasks.md` | Open work, finished work, work in progress. See below |

## Which Swift module matches which C# folder

| Swift, in `platform/osx/Sources` | C#, in `platform/windows/src` | Job |
|---|---|---|
| `SFTPKit` | `MacSCP.Core/Sftp`, `MacSCP.Core/Errors.cs` | Connection, login, host keys, file operations, upload and download |
| `FileSystemKit` | `MacSCP.Core/Files` | One view of the local disk and the server, path rules, guard for deletes |
| `TransferKit` | `MacSCP.Core/Transfers` | Queue, workers, states, questions about existing files, speed |
| `SiteStore` | `MacSCP.Core/Sites` | Saved sites, passwords, import of an OpenSSH config |
| `CSSH` | none, Tmds.Ssh is a package | The C library |
| `MacSCP` | `MacSCP.App` | The program with its window |
| none | `MacSCP.Core/Editing`, `MacSCP.Core/Sync` | Editing server files in a local editor, comparing and synchronising folders |

The Windows version went through more reviews and has fixes that the Mac version lacks. They are listed in `TODO.md` under the
IDs that begin with `W-mac-`. Look there before you assume that the two behave the same.

## What must stay the same

`shared/test-vectors` holds one JSON file for each rule. Both test suites read the same files.

| File | Rule | Swift | C# |
|---|---|---|---|
| `ssh-config.json` | Import of an OpenSSH config | `SSHConfigImporter.parse` | `Sites/SshConfigImporter.cs` |
| `sites-file.json` | Reading `sites.json`, also a damaged one or one from a newer version | `SiteStore` | `Sites/SiteStore.cs` |
| `site-rules.json` | What a site may hold, and the text of the error | `Site.validationError` | `Sites/Site.cs` |
| `conflict-names.json` | Names for "keep both" | `ConflictNaming.candidate` | `Transfers/ConflictNaming.cs` |
| `posix-paths.json` | Joining and splitting paths, safe names, what may be deleted | `PosixPath` | `Files/PosixPath.cs` |
| `speed-meter.json` | Speed and time left | `SpeedMeter` | `Transfers/SpeedMeter.cs` |
| `transfer-states.json` | Which state may follow which | `TransferState.allowed` | `Transfers/TransferModel.cs` |

Two things must also stay the same but have no vector: the ending `.macscp-part` of unfinished files, and never asking the
user to accept a host key that has changed.

**To add a case:**

1. Add it to the JSON file. The expected value is what the Swift version does.
2. Run both sides: `VectorTests` on Windows, `VectorTests` and `SiteVectorTests` on the Mac. On a PC without Swift,
   `bash shared/test-vectors/check-swift.sh` runs the Swift side in a Linux container. That does not replace a run on a Mac.
3. When the two disagree, fix one of them. Do not change the case to fit.
4. A new field needs a change in the test code of both sides. A new file also needs a new test on both sides, and a line in the
   [table of the vectors](../shared/test-vectors/README.md). `check-swift.sh` copies only named source files, so add yours
   there when the new test needs it.

## The test server

A container with OpenSSH on `127.0.0.1`, port 2222. The tests create and delete files only there and in temporary folders.
You need Docker, and on Windows Git Bash.

| User | Login | For |
|---|---|---|
| `tester` | password `testpass`, or a key | Nearly all tests |
| `limited` | password `testpass` | A server that refuses to set times and rights. Used by the Windows tests |
| `root` | key only | Files that belong to other owners. Used by the Windows tests |

The two keys are made on first use and are in `shared/test-server/.keys`, which git ignores: `id_ed25519`, and `id_ed25519_pass`
with the passphrase `testphrase`.

```bash
shared/test-server/sftp-server.sh start    # builds the image when needed, replaces a running container
shared/test-server/sftp-server.sh status   # prints nothing when it is down
shared/test-server/sftp-server.sh stop     # removes the container, keeps the image and the keys
shared/test-server/sftp-server.sh reset    # removes the container, the image and the keys
```

`platform/osx/scripts/test.sh` and `platform/windows/scripts/test.ps1` start it when it is down.

**When you change the `Dockerfile`**, raise the number in `IMAGE="macscp-test-sftp:3"` in `sftp-server.sh`. Otherwise everyone
who has the old image keeps using it. Then run `start` yourself: the test scripts only check that a container with the
right name is up, not which image it runs.

## Where the documents live

| Where | What it is for |
|---|---|
| `TODO.md` | Open work only. Each item has an ID, such as `W-mac-parity`. Code marks the matching place with `DEFER(ID)`. When an item is done, it leaves this file |
| `Fixed.md` | What was done, with the commits and how it was tested. Good for the question "why is it like this" |
| `tasks.md` | Who works on what right now, and on which paths |
| `docs/superpowers/specs/` | Designs: the goal, the choices and the rejected alternatives |
| `documentation/plans/` | The steps to carry out a design. `2026-12-12-macscp-v1.md` still has the open Mac milestones M4 (UI) and M5 (release) |

Designs and plans describe what was intended on their date. Entries from before the folder split use old paths: read `Sources/`,
`Tests/`, `Vendor/` and `scripts/` as `platform/osx/...`, and `scripts/test/` as `shared/test-server/`.

## Build systems

| | Mac | Windows |
|---|---|---|
| Tool | SwiftPM, with shell scripts | .NET SDK 11, with PowerShell 7 scripts |
| Build | `scripts/deps/build-deps.sh` once, then `scripts/build.sh` | `dotnet build MacSCP.slnx`, or `scripts/test.ps1`, which builds first |
| Dependencies | libssh2 and OpenSSL, compiled from `Vendor/archives`, compared with `SHA256SUMS`. No download | NuGet packages, downloaded on the first build. Versions and hashes are fixed in `packages.lock.json` |
| Output | `.build/`: a bare program, no app bundle | `bin/` in each project. `artifacts/publish/` with .NET included, `artifacts/installer/` with the setup |
| Architectures | arm64 and x86_64 | x64 |
| All tests | `scripts/test.sh`: debug, release and x86_64 | `scripts/test.ps1`, and once more with `-Release` |
| Coverage | No script | `scripts/test.ps1 -Coverage` |
| Release | Not possible yet: no UI, no signing, no disk image (M5 in `TODO.md`) | `scripts/installer.ps1`, then `scripts/test-installer.ps1`. Needs Inno Setup 7 and the Windows SDK |
| CI | None | None |

Paths are relative to `platform/osx` and `platform/windows`. Both test scripts need Docker for the test server. The repo has no
`.github` folder and no other CI file, so nothing is tested unless you run it. Details: section 6 of the
[Mac guide](../platform/osx/ARCHITECTURE.md#6-build-system), and the [Windows guide](../platform/windows/ARCHITECTURE.md).

Work is committed straight to `master`. A change to a shared rule touches both versions and the vectors in one go. When you
can only build one of them, write the other half into `TODO.md` with an ID.
