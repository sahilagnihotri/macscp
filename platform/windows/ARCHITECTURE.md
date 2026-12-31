# MacSCP for Windows: developer guide

This guide explains how the Windows version is built, so that you can change, debug, test and release it.
What the app does for its user, the keys, and the commands to build and run it are in [README.md](README.md).
The whole repository, with the Mac version and the parts both share, is described in [docs/ARCHITECTURE.md](../../docs/ARCHITECTURE.md).

All paths here start at `platform/windows` unless they start with `../`.

1. [Overview](#1-overview)
2. [Files and classes](#2-files-and-classes)
3. [How the main things work](#3-how-the-main-things-work)
4. [Threads and locking](#4-threads-and-locking)
5. [Safety rules](#5-safety-rules)
6. [Where data is kept](#6-where-data-is-kept)
7. [Common changes](#7-common-changes)
8. [Tests, tools and releases](#8-tests-tools-and-releases)
9. [Troubleshooting](#9-troubleshooting)

## 1. Overview

MacSCP is an SFTP client with two file lists: this PC on the left, a server on the right. It is written in C# for .NET 11 with WPF.
There are two projects:

* **MacSCP.Core** is a library without any window. It holds the SFTP session, the file sources, the transfer queue, saved sites, editing and synchronising.
* **MacSCP.App** is the program `MacSCP.exe`. Its *models* hold the state of a window and decide what happens. Its *views* show the models and pass keys and clicks on.

```mermaid
flowchart TD
    subgraph app["MacSCP.App"]
        views["Views and Themes: windows, lists, dialogs"]
        models["Models: MainModel, PaneModel, TransfersModel and others"]
        shell["Shell: icons, Recycle Bin"]
    end
    subgraph core["MacSCP.Core"]
        sync["Sync: FolderSync"]
        transfers["Transfers: TransferQueue, TransferRunner"]
        editing["Editing: EditFolder, Editors"]
        sites["Sites: SiteStore, CredentialManagerStore"]
        files["Files: IFileSource, LocalSource, RemoteSource"]
        sftp["Sftp: SftpSession, KnownHosts"]
    end
    lib["Tmds.Ssh library"]
    win["Windows: disk, Credential Manager, shell"]
    views --> models
    views --> shell
    shell --> models
    models --> sync
    models --> transfers
    models --> editing
    models --> sites
    models --> files
    models --> sftp
    sync --> transfers
    sync --> files
    editing --> transfers
    transfers --> files
    transfers --> sftp
    sites --> sftp
    files --> sftp
    sftp --> lib
    files --> win
    sites --> win
    shell --> win
```

What may depend on what:

* The app uses Core. Core never uses the app and knows nothing about WPF.
* Only `SftpSession` uses the SSH library. Nothing else may show a type of that library, so the library can be updated or replaced in one place.
* Models do not open windows. They ask through the interface `IDialogs`, which tests replace with a fake.
* Core asks its two questions through interfaces too: `IHostKeyPrompter` (a new host key) and `IConflictResolver` (a file name that is taken).
* `Files` and `Sftp` use each other: `RemoteSource` wraps a session, and the session uses the path rules in `Files`.
* Every expected error is a `MacScpException` with an `ErrorKind`. Code above the session and the file sources handles only this type.

## 2. Files and classes

The source has 72 C# files and 10 XAML files: 21 and 10 in the app, 25 in Core, 10 in the app tests, 15 in the Core tests, 1 beside the installer.

### Project files

| File | Job |
|---|---|
| `MacSCP.slnx` | The solution: both projects and both test projects |
| `Directory.Build.props` | Settings for every project: target framework, warnings are errors, lock files, and **the version of the app** |
| `global.json` | The .NET SDK version, and Microsoft.Testing.Platform as test runner |
| `src/MacSCP.Core/MacSCP.Core.csproj` | The library. Pins the version of Tmds.Ssh |
| `src/MacSCP.App/MacSCP.App.csproj` | The program. Its assembly is called `MacSCP` |
| `src/MacSCP.App/app.manifest` | No administrator rights, long paths, sharp on every screen |
| `src/MacSCP.App/MacSCP.ico` | The icon, drawn by `scripts/icon.ps1` |
| `tests/*/*.csproj` | The test programs. The app tests also compile `TestServer.cs` and `CuttableProxy.cs` of the Core tests |
| `*/packages.lock.json` (4) | The exact version and hash of every package. NuGet writes them |

### `src/MacSCP.Core`

| File | Main types | Job |
|---|---|---|
| `Errors.cs` | `ErrorKind`, `MacScpException` | The one error type for both sides, with a text the user can read |

### `src/MacSCP.Core/Sftp`

| File | Main types | Job |
|---|---|---|
| `ConnectionSettings.cs` | `ConnectionSettings`, `Authentication`, `IHostKeyPrompter`, `HostKeyInfo`, `HostKeyDecision` | What is needed to connect, and the question about a new host key |
| `KnownHosts.cs` | `KnownHosts`, `Glob` | Reads the `known_hosts` format of OpenSSH, says whether a key is trusted, unknown, changed or revoked, and adds keys |
| `SftpSession.cs` | `SftpSession` | Connects, checks the host key, logs in, sets time limits, and turns library errors into `MacScpException` |
| `SftpSession.Files.cs` | `SftpSession` | Lists, finds, renames, deletes, makes folders and changes rights |
| `SftpSession.Transfer.cs` | `SftpSession` | Downloads and uploads one file, with part files, resume and the replacing of the old file |

### `src/MacSCP.Core/Files`

| File | Main types | Job |
|---|---|---|
| `FileEntry.cs` | `FileEntry`, `FileKind` | One file, folder or link, the same for both sides |
| `IFileSource.cs` | `IFileSource` | What a file list can do with its side: list, find, rename, delete, make folders |
| `LocalSource.cs` | `LocalSource`, `ILocalRemover`, `PermanentRemover` | The disk of this PC. Holds the guard for local deletes |
| `NativeFile.cs` | `NativeFile` | Windows calls .NET has no equivalent for: open without following a link, count links, the real path of a folder |
| `PosixPath.cs` | `PosixPath` | Path rules of the server, safe names, and the guard for deletes on the server |
| `RemoteSource.cs` | `RemoteSource` | A connected session as a file source. Leaves out unsafe names and counts them |
| `WindowsNames.cs` | `WindowsNames` | Names a server may have and Windows may not, such as `CON` or `a:b` |

### `src/MacSCP.Core/Transfers`

| File | Main types | Job |
|---|---|---|
| `TransferModel.cs` | `TransferJob`, `TransferRequest`, `TransferState`, `TransferStates`, `FileStamp`, `ConflictDecision`, `IConflictResolver`, `SessionFactory` | The data of the queue, and which state may follow which |
| `TransferQueue.cs` | `TransferQueue` | The list of jobs and its workers: start, pause, retry, ask, report |
| `TransferRunner.cs` | `TransferRunner`, `IJobHooks`, `Outcome` | Carries out one job: checks, the question, the transfer, the removal of a moved original |
| `ConflictNaming.cs` | `ConflictNaming` | The new name for "keep both": `report (2).pdf` |
| `SpeedMeter.cs` | `SpeedMeter` | Speed over the last three seconds |

### `src/MacSCP.Core/Sites`

| File | Main types | Job |
|---|---|---|
| `Site.cs` | `Site`, `SiteAuth` | One saved connection, without its password. Checks its fields |
| `SiteStore.cs` | `SiteStore` | Reads and writes `sites.json`, shared safely by several copies of the app |
| `SecretStore.cs` | `ISecretStore`, `CredentialManagerStore` | Passwords and passphrases in Windows Credential Manager |
| `SshConfigImporter.cs` | `SshConfigImporter` | Turns an ssh `config` file into sites |

### `src/MacSCP.Core/Editing` and `src/MacSCP.Core/Sync`

| File | Main types | Job |
|---|---|---|
| `Editing/EditFolder.cs` | `EditFolder`, `EditedFile` | The local copies of edited server files, and when a copy must be uploaded |
| `Editing/Editors.cs` | `Editors`, `Editor` | Finds the editors of this PC and starts one safely |
| `Sync/FolderSync.cs` | `FolderSync`, `SyncOptions`, `SyncItem`, `SyncDirection`, `SyncAction` | Compares two folder trees, makes the list of copies, and deletes what the user agreed to |

### `src/MacSCP.App`

| File | Main types | Job |
|---|---|---|
| `App.xaml` | | The app resources: a colour dictionary and the styles |
| `App.xaml.cs` | `App` | Start, command line, colours, and the last resort for unexpected errors |

### `src/MacSCP.App/Models`

| File | Main types | Job |
|---|---|---|
| `MainModel.cs` | `MainModel` | One tab: connect, transfer, edit, compare, rename, delete, properties |
| `PaneModel.cs` | `PaneModel`, `Row`, `SortColumn`, `Side` | One file list: its folder, rows, order, marks and history |
| `TransfersModel.cs` | `TransfersModel`, `TransferRow` | The transfer list. Brings news of the queue to the UI thread |
| `EditsModel.cs` | `EditsModel`, `EditRow` | The files open in an editor. Looks at them every second |
| `SyncModel.cs` | `SyncModel`, `SyncRow` | The window "Synchronise folders" |
| `LoginModel.cs` | `LoginModel`, `SiteNode` | The login window: the tree of sites and the fields of one |
| `Profile.cs` | `Profile`, `AppState` | Where this copy of the app keeps its data, and the remembered settings |
| `IDialogs.cs` | `IDialogs`, `FileProperties` | Every question the models can ask |
| `Format.cs` | `Format` | Sizes, times, rights and counts as text |
| `Observable.cs` | `Observable` | Base class that tells WPF about changed properties |

### `src/MacSCP.App/Shell`

| File | Main types | Job |
|---|---|---|
| `FileIcons.cs` | `FileIcons`, `IconConverter` | The icons of Explorer, by file extension only |
| `RecycleBin.cs` | `RecycleBin` | Local deletes go to the Recycle Bin |

### `src/MacSCP.App/Themes`

| File | Job |
|---|---|
| `Light.xaml` | Colours of the light theme |
| `Dark.xaml` | Colours of the dark theme, with the same keys |
| `Contrast.xaml` | The same keys, taken from the contrast theme of Windows |
| `Styles.xaml` | Sizes, lists, buttons, tabs and dialogs. Takes its colours from the other three |

### `src/MacSCP.App/Views`

| File | Main types | Job |
|---|---|---|
| `MainWindow.xaml` | | The row of tabs and the place for the current one |
| `MainWindow.xaml.cs` | `MainWindow` | Tabs, login, closing, and the window position |
| `SessionView.xaml` | | The content of one tab: toolbar, two lists, transfers, edited files, key bar |
| `SessionView.xaml.cs` | `SessionView`, `Command` | **All commands with their keys and buttons** |
| `PaneView.xaml` | | One file list with its path field and columns |
| `PaneView.xaml.cs` | `PaneView` | Selection, sorting, typing a path, drag and drop |
| `LoginWindow.xaml` | | The login window |
| `LoginWindow.xaml.cs` | `LoginWindow` | Joins it to `LoginModel`. Passes the password by hand, not by binding |
| `SyncWindow.xaml` | | The window "Synchronise folders" |
| `SyncWindow.xaml.cs` | `SyncWindow` | Joins it to `SyncModel` |
| `Dialogs.cs` | `Dialogs` | All small dialogs, built in code. Brings questions of Core to the UI thread |
| `FileList.cs` | `FileList` | A list that can select many rows at once |
| `Announcer.cs` | `Announcer` | Has a screen reader say a text that changed |

### `tests/MacSCP.Core.Tests`

| File | Main types | Job |
|---|---|---|
| `TestServer.cs` | `TestServer`, `Prompter`, `Expect`, `Junction` | The test server and small helpers |
| `CuttableProxy.cs` | `CuttableProxy` | Stands between app and server, and can cut or freeze the connection |
| `ConnectionTests.cs` | `ConnectionTests` | Login, host keys, errors and time limits |
| `AgentTests.cs` | `AgentTests` | Login through an ssh agent made by the test |
| `KnownHostsTests.cs` | `KnownHostsTests` | Reading and extending `known_hosts` |
| `FileOperationTests.cs` | `FileOperationTests` | File operations on the server |
| `TransferTests.cs` | `TransferTests` | One upload or download: resume, rights, links, replacing |
| `PathRuleTests.cs` | `PathRuleTests` | Safe names and delete guards, without a server |
| `SourceTests.cs` | `LocalSourceTests`, `RemoteSourceTests`, `RecordingRemover` | Both file sources |
| `QueueRuleTests.cs` | `QueueRuleTests` | State transitions, new names, speed, without a server |
| `QueueTests.cs` | `QueueTestBase`, `QueueTests`, `ReplaceQueueTests` | The queue with real transfers |
| `SiteTests.cs` | `SiteTests`, `SshConfigTests` | Site file, Credential Manager, ssh config import |
| `EditTests.cs` | `EditFolderTests`, `EditorTests` | Local copies and starting editors |
| `SyncTests.cs` | `SyncTests` | Comparing, copying and deleting |
| `VectorTests.cs` | `VectorTests` | The cases in `../../shared/test-vectors`, which the Mac version reads too |

### `tests/MacSCP.App.Tests`

| File | Main types | Job |
|---|---|---|
| `Ui.cs` | `Ui`, `FakeDialogs`, `OnlyInside` | A UI thread for tests, dialogs that answer by themselves, and a remover that works only in the test folder |
| `OwnDesktop.cs` | `OwnDesktop` | Runs these tests on a desktop nobody sees |
| `MainTests.cs` | `MainTestBase`, `MainTests` | `MainModel` with the test server |
| `EditSyncTests.cs` | `EditSyncTests` | Editing, comparing and synchronising on the models |
| `PaneTests.cs` | `PaneTests` | One file list without a window |
| `LoginTests.cs` | `LoginTests` | `LoginModel` |
| `ShellTests.cs` | `ShellTests` | Recycle Bin, remembered settings, number formats |
| `WindowTests.cs` | `WindowTests` | The real window without a server: keys, focus, screen reader, themes |
| `ServerWindowTests.cs` | `ServerWindowTests` | The real window and dialogs with the test server |
| `EndToEndTests.cs` | `EndToEndTests`, `EditingEndToEndTests` | The real program, worked from outside |

### `scripts` and `installer`

| File | Job |
|---|---|
| `scripts/test.ps1` | Builds and runs all tests |
| `scripts/falsify.py` | Puts defects into copies of the source and checks that a test notices each |
| `scripts/publish.ps1` | Builds the program with .NET inside, ready to hand out |
| `scripts/certificate.ps1` | Finds or creates the signing certificate |
| `scripts/installer.ps1` | Builds and signs the installer |
| `scripts/test-installer.ps1` | Installs, tests, upgrades and removes the app for real |
| `scripts/icon.ps1` | Draws the icon |
| `installer/MacSCP.iss` | The Inno Setup script |
| `installer/HiddenDesktop.cs` | Starts a program on a desktop nobody sees. Used by the installer test |
| `installer/README.md` | How a user checks the signature and installs |
