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
8. [Build system](#8-build-system)
9. [Tests, tools and releases](#9-tests-tools-and-releases)
10. [Troubleshooting](#10-troubleshooting)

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
    sync --> sftp
    editing --> transfers
    editing --> files
    editing --> sftp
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
* Only `SftpSession` and `LoginConversation` use the SSH library. Nothing else may show a type of that library, so the library can be updated or replaced in one place.
* Models do not open windows. They ask through the interface `IDialogs`, which tests replace with a fake.
* Core asks its three questions through interfaces too: `IHostKeyPrompter` (a new host key), `ILoginPrompter` (what a server wants to know besides the password) and `IConflictResolver` (a file name that is taken).
* `Files` and `Sftp` use each other: `RemoteSource` wraps a session, and the session uses the path rules in `Files`.
* Every expected error is a `MacScpException` with an `ErrorKind`. Code above the session and the file sources handles only this type.

## 2. Files and classes

The source has 124 C# files and 10 XAML files: 38 and 10 in the app, 36 in Core, 26 in the app tests, 23 in the Core tests, 1 beside the installer.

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
| `LoginConversation.cs` | `LoginConversation` | Answers a server during one login: the known password once, everything else by asking the user |
| `LoginQuestion.cs` | `LoginQuestion`, `LoginPrompt`, `ILoginPrompter` | One question of a server, with its texts made harmless |
| `SessionOpener.cs` | `SessionOpener` | Opens all sessions of one tab. After a login with questions they share one connection |
| `SftpSession.cs` | `SftpSession` | Connects, checks the host key, logs in, sets time limits, and turns library errors into `MacScpException` |
| `SftpSession.Files.cs` | `SftpSession` | Lists, finds, renames, deletes, makes folders and changes rights |
| `SftpSession.Read.cs` | `SftpSession` | Reads one file from any place, as fast as the reader takes it. For files dragged to Explorer |
| `SftpSession.Transfer.cs` | `SftpSession` | Downloads and uploads one file, with part files, resume and the replacing of the old file |

### `src/MacSCP.Core/Files`

| File | Main types | Job |
|---|---|---|
| `FileEntry.cs` | `FileEntry`, `FileKind` | One file, folder or link, the same for both sides |
| `IFileSource.cs` | `IFileSource` | What a file list can do with its side: list, find, rename, delete, make folders |
| `FileTree.cs` | `FileTree`, `TreeSize` | Counts the size of folders, and changes the rights of everything in one. Never follows a link |
| `NamePattern.cs` | `NamePattern` | `*.txt; old*/`: which names a selection by name takes |
| `LocalSource.cs` | `LocalSource`, `ILocalRemover`, `PermanentRemover` | The disk of this PC. Holds the guard for local deletes |
| `NativeFile.cs` | `NativeFile` | Windows calls .NET has no equivalent for: open without following a link, count links, delete an old part file by its handle, mark a file as one from the internet, the real path of a folder |
| `PosixPath.cs` | `PosixPath` | Path rules of the server, safe names, and the guard for deletes on the server |
| `RemoteSource.cs` | `RemoteSource` | A connected session as a file source. Leaves out unsafe names and counts them |
| `WindowsNames.cs` | `WindowsNames` | Names a server may have and Windows may not, such as `CON` or `a:b` |

### `src/MacSCP.Core/Transfers`

| File | Main types | Job |
|---|---|---|
| `TransferModel.cs` | `TransferJob`, `TransferRequest`, `TransferState`, `TransferStates`, `FileStamp`, `ConflictDecision`, `IConflictResolver`, `SessionFactory` | The data of the queue, and which state may follow which |
| `TransferQueue.cs` | `TransferQueue` | The list of jobs and its workers: start, pause, retry, ask, report |
| `TransferRunner.cs` | `TransferRunner`, `IJobHooks`, `Outcome` | Carries out one job: checks, the question, the transfer, the removal of a moved original |
| `PickedLink.cs` | `PickedLink`, `PickedTransfer` | Finds what a link leads to that the user picked by itself, or the reason to refuse it |
| `PartFiles.cs` | `PartFiles` | Finds the part files that an older version of the same source left behind, and those with a name from before |
| `KeptTransfers.cs` | `KeptTransfers`, `TransferOwner` | Keeps the unfinished jobs of a queue on the disk, and puts those of an earlier run into the list, paused |
| `ConflictNaming.cs` | `ConflictNaming` | The new name for "keep both": `report (2).pdf` |
| `OfferedFiles.cs` | `OfferedFiles`, `OfferedItem` | Files of the server that another program may fetch: the tree with safe names, and the connection for it |
| `OfferedStream.cs` | `OfferedStream` | One of these files, for a reader that waits. Reads 4 MB ahead at most |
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
| `Editing/Leftovers.cs` | `EditNote`, `EditRecord`, `Leftover`, `CopyFile` | The record and lock of each copy, and what the next start does with copies that no running app looks after |
| `Editing/Editors.cs` | `Editors`, `Editor` | Finds the editors of this PC and starts one safely |
| `Sync/FolderSync.cs` | `FolderSync`, `SyncOptions`, `SyncItem`, `SyncDirection`, `SyncAction` | Compares two folder trees, makes the list of copies, and deletes what the user agreed to |

### `src/MacSCP.App`

| File | Main types | Job |
|---|---|---|
| `App.xaml` | | The app resources: a colour dictionary and the styles |
| `App.xaml.cs` | `App` | Start, command line, colours, and the last resort for unexpected errors |
| `App.Ending.cs` | `App` | Windows or a setup wants to end the app: refuses while something is unfinished, and asks the user |

### `src/MacSCP.App/Models`

| File | Main types | Job |
|---|---|---|
| `MainModel.cs` | `MainModel` | One tab: connect, transfer, edit, compare, rename, delete, properties. The class goes on in the files below |
| `MainModel.Commands.cs` | `MainModel` | New file, move to another folder, select by name, size of folders, bookmarks |
| `MainModel.Connecting.cs` | `MainModel` | Stops an attempt to connect |
| `MainModel.Ending.cs` | `MainModel` | Whether the user must be asked before Windows may end the app |
| `MainModel.Files.cs` | `MainModel` | Copies files from Explorer to the folder of this PC |
| `MainModel.DragOut.cs` | `MainModel` | Offers chosen files of the server to the program they are dragged to |
| `MainModel.Queue.cs` | `MainModel` | Keeps the transfers of a tab for the next login to the same server |
| `Bookmarks.cs` | `Bookmarks` | The remembered folders, one list for each server and user, and one for this PC |
| `PaneModel.cs` | `PaneModel`, `Row`, `SortColumn`, `Side` | One file list: its folder, rows, order, marks and history |
| `TransfersModel.cs` | `TransfersModel`, `TransferRow` | The transfer list. Brings news of the queue to the UI thread |
| `EditsModel.cs` | `EditsModel`, `EditRow` | The files open in an editor. Looks at them every second |
| `LeftoversModel.cs`, `MainModel.Leftovers.cs`, `IDialogs.Leftovers.cs` | `LeftoversModel`, `LeftoverRow` | The question at the start and after a login about copies of an earlier run |
| `SyncModel.cs` | `SyncModel`, `SyncRow` | The window "Synchronise folders" |
| `LoginModel.cs` | `LoginModel`, `SiteNode` | The login window: the tree of sites and the fields of one |
| `Profile.cs` | `Profile`, `AppState` | Where this copy of the app keeps its data, and the remembered settings |
| `IDialogs.cs` | `IDialogs`, `FileProperties` | Every question the models can ask |
| `IDialogs.Login.cs` | `IDialogs` | The question of a server during a login |
| `Format.cs` | `Format` | Sizes, times, rights and counts as text |
| `Observable.cs` | `Observable` | Base class that tells WPF about changed properties |

### `src/MacSCP.App/Shell`

| File | Main types | Job |
|---|---|---|
| `FileIcons.cs` | `FileIcons`, `IconConverter` | The icons of Explorer, by file extension only |
| `RecycleBin.cs` | `RecycleBin` | Local deletes go to the Recycle Bin |
| `ShellOperation.cs` | `ShellOperation` | Lets Windows itself copy or recycle files, with its own window and questions |
| `VirtualFiles.cs` | `VirtualFiles`, `FileStreamOut` | A drag from the server to Explorer: names and streams through COM |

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
| `Dialogs.Login.cs` | `Dialogs` | What a server asks during a login, in a frame of its own |
| `Dialogs.Size.cs` | `Dialogs` | The line of the properties that counts the size of folders |
| `Dialogs.Leftovers.cs` | `Dialogs` | The dialog about copies of an earlier run |
| `FileList.cs` | `FileList` | A list that can select many rows at once |
| `Announcer.cs` | `Announcer` | Has a screen reader say a text that changed |

### `tests/MacSCP.Core.Tests`

| File | Main types | Job |
|---|---|---|
| `TestServer.cs` | `TestServer`, `Prompter`, `Expect`, `Junction` | The test server and small helpers |
| `CuttableProxy.cs` | `CuttableProxy` | Stands between app and server, and can cut or freeze the connection |
| `ConnectionTests.cs` | `ConnectionTests` | Login, host keys, errors and time limits |
| `OneTimeCodeTests.cs` | `OneTimeCodeTests`, `Answers` | Logins with more than a password, and sessions that share a connection |
| `OtpServer.cs` | `OtpServer` | The test server that asks for codes |
| `AgentTests.cs` | `AgentTests` | Login through an ssh agent made by the test |
| `KnownHostsTests.cs` | `KnownHostsTests` | Reading and extending `known_hosts` |
| `FileOperationTests.cs` | `FileOperationTests` | File operations on the server |
| `TransferTests.cs` | `TransferTests` | One upload or download: resume, rights, links, replacing |
| `PathRuleTests.cs` | `PathRuleTests` | Safe names and delete guards, without a server |
| `SourceTests.cs` | `LocalSourceTests`, `RemoteSourceTests`, `RecordingRemover` | Both file sources |
| `QueueRuleTests.cs` | `QueueRuleTests` | State transitions, new names, speed, without a server |
| `MarkOfTheWebTests.cs` | `MarkOfTheWebTests` | The mark on downloads that makes Windows check a program |
| `PartFileTests.cs` | `PartFileTests` | Which part files are removed after a new version, which stay, and which are only named |
| `KeptTransfersTests.cs` | `KeptTransfersTests` | Transfers kept between runs: what comes back, damaged lists, two programs at once |
| `QueueTests.cs` | `QueueTestBase`, `QueueTests`, `ReplaceQueueTests` | The queue with real transfers |
| `LinkQueueTests.cs` | `LinkQueueTests` | The question when a link is where a file goes |
| `PickedLinkTests.cs` | `PickedLinkTests` | Links picked by themselves, and folders copied onto a link |
| `SiteTests.cs` | `SiteTests`, `SshConfigTests` | Site file, Credential Manager, ssh config import |
| `EditTests.cs` | `EditFolderTests`, `EditorTests` | Local copies and starting editors |
| `LeftoverTests.cs` | `LeftoverTests` | Copies that an earlier run left behind |
| `FileTreeTests.cs` | `FileTreeTests` | The size and the rights of everything inside a folder |
| `SyncTests.cs` | `SyncTests` | Comparing, copying and deleting |
| `OfferedFilesTests.cs` | `OfferedFilesTests` | Files for another program: safe names, reading, lost connections |
| `VectorTests.cs` | `VectorTests` | The cases in `../../shared/test-vectors`, which the Mac version reads too |

### `tests/MacSCP.App.Tests`

| File | Main types | Job |
|---|---|---|
| `Ui.cs` | `Ui`, `FakeDialogs`, `OnlyInside` | A UI thread for tests, dialogs that answer by themselves, and a remover that works only in the test folder |
| `OwnDesktop.cs` | `OwnDesktop` | Runs these tests on a desktop nobody sees |
| `TransfersTests.cs` | `TransfersTests` | The list of transfers without a server |
| `MainTests.cs` | `MainTestBase`, `MainTests` | `MainModel` with the test server |
| `CancelConnectingTests.cs` | `CancelConnectingTests`, `SilentServer` | Stopping a connection, on the model and in the window |
| `LoginQuestionTests.cs` | `LoginQuestionTests` | One time codes, on the model and in the window |
| `FakeDialogs.Login.cs` | `FakeDialogs` | The answer to a server that asks for more |
| `EditSyncTests.cs` | `EditTestBase`, `EditSyncTests`, `OfflineEditTests` | Editing, comparing and synchronising on the models. The slow test without a connection has its own class, so that it runs beside the others |
| `SendAgainTests.cs` | `SendAgainTests` | "Send again" while the queue is ahead of the screen. The test holds back the news of the queue and each login, so the order is always the same |
| `LeftoverTests.cs`, `FakeDialogs.Leftovers.cs` | `LeftoverTests` | The question about copies of an earlier run |
| `LeftoverSendTests.cs`, `ServerWindowTests.Leftovers.cs` | `LeftoverSendTests`, `LeftoverSendDialogTests` | Sending such a copy after the login, with the test server, and the dialog for it |
| `LeftoverEndToEndTests.cs` | `LeftoverEndToEndTests` | The real program, ended by force, started again, and the copy sent after the login |
| `KeptTransfersTests.cs` | `KeptTransfersTests`, `KeptTransfersLimitTests`, `KeptTransfersEndToEndTests` | Transfers of an earlier run in the list, on the model and in the real program, and what is said about old ones, too many and a list that was not saved |
| `PaneTests.cs` | `PaneTests` | One file list without a window |
| `LoginTests.cs` | `LoginTests` | `LoginModel` |
| `ShellTests.cs` | `ShellTests` | Recycle Bin, remembered settings, number formats |
| `DragOutRefusedTests.cs` | `DragOutRefusedTests` | The message when a drag brings nothing, because the folder cannot be read |
| `DragOutTakerTests.cs` | `DragOutTakerTests` | Another program that crashes or waits during the copy, and closing the real window meanwhile |
| `DragOutTests.cs` | `DragOutTests`, `DragOutLoginTests` | Dragging from the server: the COM calls of Explorer, the shell of Windows as the target, and the window |
| `DragOutProcessTests.cs` | `DragOutProcessTests` | Dragging from the real window to another program, which the test starts itself. The file over 4 GB is only built by `scripts/check-large-drag.ps1` |
| `WindowTests.cs` | `WindowTests` | The real window without a server: keys, focus, screen reader, themes |
| `CommandTests.cs` | `CommandTests` | New file, move on the same side, select by name, properties of a folder, bookmarks |
| `PickedLinkTests.cs` | `PickedLinkTests` | Links picked in a pane or dropped from Explorer |
| `ServerWindowTests.cs`, `.Commands.cs`, `.Links.cs` | `ServerWindowTests` | The real window and dialogs with the test server |
| `EndingTests.cs` | `EndingTests` | Windows or a setup ends the app, with and without something unfinished |
| `SlowLink.cs` | `SlowLink` | A slow line to the test server, so that a transfer lasts long enough. The installer test uses it too |
| `EndToEndTests.cs` | `EndToEndTests`, `EditingEndToEndTests` | The real program, worked from outside |
| `RealEditorChecks.cs` | `RealEditorChecks` | Saving in the real Visual Studio Code. Only built by `scripts/check-editors.ps1` |

### `scripts` and `installer`

| File | Job |
|---|---|
| `scripts/test.ps1` | Builds and runs all tests |
| `scripts/falsify.py` | Puts defects into copies of the source and checks that a test notices each |
| `scripts/test-own.py` | Builds and tests chosen changed files on top of the last commit, in a copy. For several people or programs at work in one folder |
| `scripts/publish.ps1` | Builds the program with .NET inside, ready to hand out |
| `scripts/certificate.ps1` | Finds or creates the signing certificate |
| `scripts/installer.ps1` | Builds and signs the installer |
| `scripts/test-installer.ps1` | Installs, tests, upgrades and removes the app for real |
| `scripts/check-editors.ps1` | Checks that saving in the real Visual Studio Code reaches the server. Not a part of the standard tests |
| `scripts/check-large-drag.ps1` | Drags a whole file over 4 GB to another program. Not a part of the standard tests |
| `scripts/icon.ps1` | Draws the icon |
| `installer/MacSCP.iss` | The Inno Setup script |
| `installer/HiddenDesktop.cs` | Starts a program on a desktop nobody sees. Used by the installer test |
| `installer/drive.ps1` | Works the window of an installed MacSCP. Used by the installer test |
| `installer/README.md` | How a user checks the signature and installs |

## 3. How the main things work

### Connecting

The user fills in the login window (`LoginWindow`, `LoginModel`). `MainWindow.LoginAsync` takes the result, opens a new tab when the current one has a server already, and calls `MainModel.ConnectAsync`.

```mermaid
sequenceDiagram
    actor U as User
    participant M as MainModel
    participant S as SessionOpener, SftpSession
    participant K as KnownHosts
    participant D as Dialogs
    participant H as Server
    U->>M: ConnectAsync
    opt no secret typed and the site is saved
        M->>M: read the secret from Credential Manager
    end
    opt password login and still no secret
        M->>D: AskSecret
    end
    M->>S: OpenAsync
    S->>H: connect
    H-->>S: host key
    S->>K: Check
    alt key is trusted
        S->>S: go on
    else key is unknown
        S->>D: DecideAsync with the fingerprint
        D-->>S: Reject, TrustOnce or TrustAndSave
        opt TrustAndSave
            S->>K: Add
        end
    else key has changed or is revoked
        S-->>M: error, without a question
    end
    S->>H: log in
    opt the server asks for more than the password
        S->>D: AnswerAsync with its question
        D-->>S: answers, or null to stop
    end
    H-->>S: SFTP is ready
    M->>M: CloseAsync ends the old session
    M->>M: attach a new TransferQueue and the server list
```

* A login that is refused leads back to `AskSecret` with the reason. With the ssh agent there is nothing to ask, so the error is shown.
* The question goes through `RememberingPrompter`, which remembers "trust once" until the app closes. Without it each transfer worker would ask again, because each has its own connection.
* The time limit for connecting stands still while the question is open. After an answer to the server it is two minutes, because the server may wait for a phone.
* Esc or the Cancel button calls `CancelConnectingAsync`. It stops at once, also when the server never answers. After a lost connection the queue and the offer to reconnect stay.
* `LoginConversation` gives the known password to one hidden question that asks for a password, once. Everything else goes to the user through `ILoginPrompter`, ten questions and three attempts at most. After a login with a key it asks only when the server accepted the key and wants another step. The library tells that only in its log, as the event `PartialSuccessAuth`.
* A text without a question, in the conversation or as a banner, goes through `LoginConversation.Hear` to `ConnectionSettings.ServerSays`, and from there to `MainModel.ServerText` in the box with the Cancel button, if the login still runs after 0.7 seconds. The login then gets two minutes, but only when somebody can see the text, for ten texts at most, and for a banner only when it holds a web address. When such a login took more than three seconds after the address, `AskedUser` is true, so the later sessions share the connection. The library ends a login when a banner is not UTF-8, so `ConnectAsync` then tries once more without listening.
* Null from `ILoginPrompter` ends the login with `ErrorKind.LoginCancelled`, and nothing is shown. When the user answered and was refused, the error is shown and the password is not asked for again.
* A password typed with "save" ticked is not saved when the server asked for a password in a question too. Some servers say only after the code that the first one was wrong, and which one they accepted is not known.
* The file list uses one session. Each transfer worker opens another one through the `SessionOpener` of the tab, each with its own connection. So a large transfer does not block the list. Only when the server asked the user something do the sessions share one connection, because a code works once. It closes with its last session. A server with `MaxSessions 1` refuses to share. Then `SessionOpener` asks for one more login, which serves the transfers one after the other. The second worker of the queue gets an error and leaves its job to the first. Dragged files come through `OpenForDragAsync`. They and the queue each keep one further login, so neither waits for the other: when both want one at once, the user is asked a third time, and never more often.
* When the connection of the list breaks, `PaneModel` raises `ConnectionLost` and `MainModel.IsLost` becomes true. The app offers `ReconnectAsync`, which replaces only the session of the list. The queue goes on with its own connections. The session never reconnects by itself.

### A transfer, from key press to finished file

```mermaid
sequenceDiagram
    actor U as User
    participant V as SessionView
    participant M as MainModel
    participant Q as TransferQueue
    participant R as TransferRunner
    participant S as SftpSession
    participant D as Dialogs
    U->>V: F5
    V->>M: Transfer
    M->>Q: Enqueue
    Q->>Q: WorkAsync takes the job, state Running
    Q->>R: RunAsync
    R->>R: check source and target folder
    opt the target name is taken
        R->>Q: DecideAsync
        Q->>D: ResolveAsync, state WaitingForDecision
        D-->>Q: decision, state Running
        Q-->>R: decision
    end
    R->>S: DownloadAsync or UploadAsync
    loop up to 16 blocks of 32 KB at once
        S->>S: read and write into the part file
        S-->>Q: progress through the runner
    end
    S->>R: ensureSame, is the target still what was agreed to
    S->>S: give the part file its real name
    R-->>Q: Outcome.Done
    Q-->>M: news through TransfersModel, the lists refresh
```

1. **Queue.** `SessionView.Press` finds the command for the key. `MainModel.Transfer` builds one `TransferRequest` for each row, and `TransfersModel.Add` calls `TransferQueue.Enqueue`. A link among the rows is looked up first (`PickedLink.FollowAsync`): the request then has the real path of its target and the real folder around that, so the rest of the transfer follows no link. One that cannot be used is added as skipped, with the reason. All of them share a batch. "Do the same for all" holds for this batch and no further. Files and links have an answer each, because whoever wants all files replaced may not know that a link is among them. Only Cancel counts for both.
2. **Workers.** Nothing a worker does for one job may grow with the length of the list, so the queue keeps the waiting jobs, the running jobs and the number of active ones apart (`Count` moves a job between them). Two workers run `TransferQueue.WorkAsync`. Each takes the first queued job that is due and whose target no other running job writes to (`IsClaimed`). A worker without work closes its session and waits.
3. **Folders.** `TransferRunner.ExpandAsync` lists the folder, makes the target folder and returns one child for each entry. The folder job is then done and the children are queued. When a link is where the folder goes, the user is asked as for a file, and "Replace" removes the link before the folder is made. Links in the folder, special files and names Windows cannot hold become skipped jobs with a reason.
4. **Files.** `TransferRunner.TransferFileAsync` finds the source without following a link, checks the target folder, and asks when the name is taken. The question says when a link is in the way, because "Replace" removes the link and does not write to what it points at: whoever made the link would choose that file.
5. **Part file.** The bytes go into `<name>.<id>.macscp-part` beside the target. The id has two halves. The first 12 characters are made from the PC, user, server, port, direction and both paths, the last 8 also from the size and time of the source. So a part file is continued only for the same, unchanged source. When a new version of the source has arrived, the part files with the same first half are of no use any more and are removed (`TransferRunner.RemoveOlderAsync`). Part files with a name from before (`<name>.<12 characters>.macscp-part` and `<name>.macscp-part`) do not say whose they are. The finished transfer names them once for each queue, and they stay (`PartFiles.TakeFromBefore`). When it exists, the transfer resumes. An upload goes back one window (512 KB) first, because the last blocks may have arrived out of order.
6. **Finish.** `ensureSame` looks at the target once more. If it changed since the answer, the user is asked again, in three rounds at most. Then the part file gets the real name. SFTP version 3 cannot rename over a file, so an upload deletes the old file and then renames. That short step cannot be cancelled.
7. **Move.** `RemoveOriginalAsync` deletes the original only when it is still the file that was copied. The last job of a moved folder removes the folders that are empty now (`FinishMoveAsync`).

A paused, cancelled or failed transfer keeps its part file.

**Between runs.** `KeptTransfers` writes the jobs that are waiting, running, paused or failed to one file for each queue, at most once a second and only when `TransferQueue.Revision` changed. Progress does not change it. A lock file, open as long as the queue lives, shows that the list belongs to a running program. After a login, `MainModel.KeepTransfersAsync` takes over the lists without a lock that have the same host, port and user. `TransferQueue.Restore` adds their jobs as paused (`TransferJob.IsLeftOver`), so nothing starts before the user chooses Continue. Answers are not kept: a taken name is asked about again. Uploads of files open in an editor are not kept, because `EditFolder` looks after those.

Each job in the file has a date: when it was last worked on. A login that only looks at it does not change the date. After `KeptTransfers.KeptFor` (30 days) it does not come back, and a file holds `KeptTransfers.Limit` (50,000) jobs at most and the number of those left out. `MainModel.KeepTransfersAsync` tells both after the login. Lists of a server that nobody logs in to any more are not touched. When the last save fails (`KeptTransfers.IsLost`), `MainModel.TellLostLists` says so, on quitting only after everything has ended, because the window closes after 8 seconds at the latest.

### The states of a transfer

The table `TransferStates.Allowed` in `TransferModel.cs` holds every step that is allowed. `TransferQueue.Move` is the only place that changes a state. It refuses any other step and counts it in `RefusedTransitions`, which tests expect to be 0.

```mermaid
stateDiagram-v2
    [*] --> Queued
    [*] --> Skipped: found in a folder, cannot be copied
    Queued --> Running: a worker takes it
    Queued --> Paused: Pause, or no server can be reached
    Queued --> Cancelled: Cancel
    Running --> WaitingForDecision: the name is taken
    Running --> Queued: network error, or the worker leaves
    Running --> Paused: Pause, or the queue closes
    Running --> Done
    Running --> Skipped: answer Skip
    Running --> Cancelled: Cancel
    Running --> Failed
    WaitingForDecision --> Running: answered
    WaitingForDecision --> Skipped: allowed, not used
    WaitingForDecision --> Cancelled: allowed, not used
    Paused --> Queued: Continue
    Paused --> Cancelled: Cancel
    Failed --> Queued: Continue
    Failed --> Cancelled: Cancel
    Cancelled --> Queued: Continue
    Done --> [*]
    Skipped --> [*]
```

* After a question the job always goes back to `Running` first, and from there to its end.
* Children of a folder can also start as `Paused` or `Cancelled`, when that was asked for while the folder was read.
* `TransferQueue.Finish` decides what follows an error. Only `ConnectionFailed`, `HandshakeFailed` and `Ssh` are tried again (`IsRetryable`): twice, two seconds apart. New bytes set the count back to 0.
* When a worker gets no connection but another one has it, the server probably allows no more sessions. The worker puts the job back and ends (`Leave`).
* When nobody gets a connection and the retries are used up, the job fails and all other queued jobs are paused with the same reason. Otherwise each would try the login again, which can lock an account.

### Editing a file of the server

```mermaid
sequenceDiagram
    actor U as User
    participant M as EditsModel
    participant E as EditedFile
    participant Q as TransferQueue
    participant P as Editor program
    U->>M: F4, EditThereAsync
    M->>E: EditFolder.Open makes a folder for the copy
    M->>Q: queue the download
    Q-->>M: Ended with Done
    M->>E: Arrived
    M->>P: Editors.Start
    loop WatchAsync, every second
        M->>E: Check
        opt saved, and unchanged for two looks
            E-->>M: upload request
            M->>Q: queue the upload
            Q-->>M: Ended
            alt arrived
                M->>E: Saved
            else not arrived
                M->>E: NotSaved, the row offers Save again
            end
        end
    end
    U->>M: Stop
    M->>E: EditFolder.Close deletes the copy when nothing is unsent
```

* The upload request carries `Replaces`, the size and time the server file had when it was last seen. If the server file is still like that, it is replaced without a question. If not, the usual question comes.
* Only one upload of a file is under way at a time.
* The file is always handed to a chosen `.exe` as an argument (`Editors.StartInfo`). It is never opened "as Windows would", because that would run a script.
* A file on this PC is opened directly by `EditHere`, without a copy.
* Beside the folder of each copy are `<guid>.json` (`EditRecord`: server, path, and the SHA-256 of what the server is known to have) and `<guid>.lock`. The lock is an open file. Windows closes it with the process, so a copy whose lock can be taken belongs to no running app.
* The hash is taken out of the record before each upload and comes back when it arrived. So a record with a hash always means "the server had exactly this".
* At the start `MainModel.AskAboutLeftoversAsync` calls `EditFolder.FindLeftovers`. It deletes a copy only when its hash matches and nothing else is in the folder. Without a usable record a copy counts as changed. Links are never followed.
* After a login `MainModel.OfferLeftoversAsync` calls it again with the `EditOrigin` of the session. Then it returns only copies whose record has the same host, port and user and that are plain files. A copy kept at the start (`Kept`) comes again, one kept after a login (`KeptAfterLogin`) does not.
* "Send" makes an `EditedFile` out of the record (`Leftover.Reopen`) and `EditsModel.Send` puts it in the list of open files. Its first check sends it like any save, with the recorded size and time in `Replaces`. So there is no second way to the server, and the question about a changed file is the same. Two copies of one file do not replace each other in silence either, because the queue looks at the file once more before it replaces it.

### Dragging files from the server to Explorer

Explorer names no folder when something is dropped on it, so the queue cannot do this copy. `PaneView.StartDrag` gives the chosen rows to `MainModel.Offer` and starts the drag with `VirtualFiles.Drag`.

* `VirtualFiles` offers a list of names (`FileGroupDescriptorW`) and a stream for each file (`FileContents`). Explorer reads the streams in the background and shows its own window. Only a copy is allowed, never a move.
* While the mouse moves, only the names on screen are given and the server is asked nothing. After the button is released `OfferedFiles.ListAsync` reads the whole tree. Links and names Windows cannot hold are left out, and the pane says so.
* Paths over 259 characters are left out too. `FILEDESCRIPTORW.cFileName` is an array of `MAX_PATH` characters with a zero at the end. The pane says how many there are and that the other pane takes them, because the queue has no such limit.
* An error goes to Explorer as a code, so it shows the error and keeps no half file. When the tree itself cannot be read, Explorer stays silent. Then a message says why (`OfferedFiles.NothingCopied`), once for each drag.
* When Explorer ends or the user presses its Cancel, `OfferedFiles.Rest` stops the reading and closes the session. A session nobody uses for two minutes closes too.
* Leaving during such a copy asks first (`MainModel.IsCopyingOut`). It counts until the other program says it has ended, also while that one waits for an answer of its user and asks for nothing. A program that crashed says nothing, so `VirtualFiles` takes the process id of the caller in `StartOperation` and keeps the process open: when it is gone, nobody copies. When Windows does not give the process, the copy counts from `StartOperation` (`OfferedFiles.Taken`) until two minutes without a request. After "yes", and on every disconnect, `OfferedFiles.EndAsync` closes the session for good: a later read gets an error and does not log in again.
* The other pane of the same window recognises the drag by `VirtualFiles.From` and uses the queue, as for every drag between the panes.
* `PaneView.OnDrop` takes the folder from the position of the drop itself. The frame around a row (`MarkDrop`) follows the moves and is only for the eye.
* The format `ZoneIdentifier` has Windows mark the copies as files from the internet. It holds one number for each item of the list, folders too. Microsoft does not describe it. Seen on Windows 11: the shell asks once, and each file is marked by the number at its own place. With a single number only the first item is marked. Another program may ignore the format.

### Comparing and synchronising

"Compare" (`MainModel.Compare`) uses only the rows on screen: `FolderSync.Differences` returns the names to mark. "Synchronise" opens `SyncWindow` with a `SyncModel`.

```mermaid
sequenceDiagram
    actor U as User
    participant M as SyncModel
    participant F as FolderSync
    participant Q as TransferQueue
    U->>M: Compare
    M->>F: CompareAsync
    F->>F: read both trees, follow no links
    F-->>M: list of SyncItem
    M-->>U: rows, some of them ticked
    U->>M: Synchronise
    opt deletes are ticked
        M->>U: confirm
    end
    M->>F: Transfers
    F-->>M: requests with stamp and target folder
    M->>Q: Enqueue
    loop each ticked delete
        M->>F: DeleteAsync
        F->>F: check again, then delete
    end
    opt something was to be deleted
        M->>M: refresh both lists
    end
```

* Two files are the same when the size is equal and the times differ by two seconds at most.
* `DeleteAsync` deletes only when the folder is still the same one, the item is unchanged (for a folder, its whole content), and the other side still does not have it.
* A change of an option throws the list away (`Outdate`), so the user never runs a list that belongs to other options.

### Tabs and closing

One tab is one `SessionView` with one `MainModel`. All views stay in the `Host` grid of `MainWindow` and only the current one is visible, so transfers in other tabs go on. The tabs share the `Profile`.

```mermaid
flowchart TD
    close["User closes the window"] --> ask{"ConfirmLeaving: unfinished transfers or open files?"}
    ask -->|"user says no"| stay["The window stays"]
    ask -->|"nothing open, or user says yes"| save["Save the window position, hide the window"]
    save --> wait["EndAsync for each tab, 8 seconds at most"]
    wait --> order["For each: pause the queue, end the edits, close the session"]
    order --> done["Close"]
```

Windows can end the app too: when the user signs out, or when a setup wants to replace the program. `App.OnSessionEnding` then asks `MainModel.MustAsk`. If a transfer is unfinished, dragged files are still being copied or a file is open in an editor, it refuses and shows the question of the flow above, so the setup waits and nothing is cut off. It must refuse there and not in `Closing`: once one window has agreed, WPF closes them all and ignores a `Closing` that was cancelled.

* `MainModel.CloseAsync` fixes the order: detach the queue and the list from the window, end what was dragged to other programs, wait for `TransferQueue.DisposeAsync`, then `EditsModel.End`, then close the session. The edits come after the queue because an upload may still read a copy.
* `MainWindow.CloseTabAsync` asks the same question for one tab. The last tab is not removed, it only disconnects.

## 4. Threads and locking

| Where | What runs there |
|---|---|
| UI thread | Views, models, every change of a bound property, and all dialogs |
| Thread pool, through `LocalSource` | Reading and changing the local disk |
| Thread pool, one task for each worker | `TransferQueue.WorkAsync`, `TransferRunner`, uploads and downloads |
| Thread pool, through COM | What Explorer asks of `VirtualFiles` and its streams. They wait for the server, so `VirtualFiles.OnWorkers` keeps them off the UI thread |
| The SSH library | Its own network work. It calls back into `SftpSession.CheckHostKeyAsync`, so do not count on the UI thread there |

**Models live on the UI thread.** Their `await` returns there, so they need no lock. After each `await` something else may have happened: the user may be in another folder, or disconnected. So the models read `Source`, `Path` and `RealPath` into local variables before they wait or ask, and compare afterwards. `PaneModel.LoadAsync` drops an answer that comes too late.

**Core uses `ConfigureAwait(false)`** and must not count on the UI thread.

**The queue has one lock,** `TransferQueue._lock`. It guards the list of jobs, their states and claims, the number of workers and connections, the waiting times, and the answers "for all". Rules for code under it:

* Do not wait for anything: no network, no disk, no `await`, no dialog.
* Do not cancel a `CancellationTokenSource`. Cancelling runs callbacks at once. `Stop` takes the source under the lock and cancels it after.
* `TransferQueue.Changed` is raised under the lock. A handler may only pass the news on. It must not call the queue or wait for the UI thread. `TransfersModel` puts each piece of news into a `ConcurrentQueue` and posts one `TakeIn` to the UI thread.

A `TransferJob` is an unchanging record. The queue publishes a new one for each change, so any thread may read it.

**Other places that take turns:**

| Lock | What for |
|---|---|
| `TransferQueue._prompt` | One question about a taken name at a time in each queue. After the wait the stored answers are checked again |
| `Dialogs.OneQuestion` | One question of Core at a time in the whole app, across tabs |
| `RememberingPrompter` | One host key question at a time, so the second worker finds the first answer |
| Mutex `Local\MacSCP-sites-...` | Two copies of the app change `sites.json` one after the other |

`Dialogs.OnUiAsync` brings a question from a worker to the UI thread, and closes the dialog when the transfer is cancelled meanwhile.

## 5. Safety rules

These rules protect the files and passwords of the user. Do not weaken one to make a feature easier. Each has tests, and most have a defect in `scripts/falsify.py`.

| Rule | Where it is enforced |
|---|---|
| A changed or revoked host key is refused without a question | `SftpSession.CheckHostKeyAsync`, `KnownHosts.Check` |
| An unknown host key needs an answer. With nobody to ask, the answer is no | `SftpSession.CheckHostKeyAsync` |
| A `known_hosts` file that cannot be read is an error, not "unknown" | `KnownHosts` |
| Secrets are only in Credential Manager. They are never written to a file | `SecretStore.cs`, `Site.cs` |
| A saved secret goes only to the server, user and key it was saved for | `Site.IsSameLogin`, `LoginModel.Login`, `SiteStore.Update` |
| A new part file on the server is private (0600) until it is complete. One that others can read or write is not continued | `SftpSession.UploadAsync` |
| A local part file is continued only when it is a plain file with one link | `NativeFile.OpenPart` |
| An old part file is removed only when nobody can be writing to it. On the PC: a plain file with one link that is not open. On the server: private, of the same user, and unchanged for 2 minutes | `NativeFile.RemovePart`, `SftpSession.RemoveOldPartAsync` |
| A download is marked as a file from the internet before its first byte arrives, so Windows checks a program before it runs. The mark does not name the server | `NativeFile.MarkAsForeign` |
| A file is never replaced without an answer or a matching `Replaces` stamp | `TransferQueue.Hooks.DecideAsync`, `TransferRunner.TransferFileAsync` |
| A target that changed after the answer is asked about again | `EnsureSameAsync` in `TransferRunner` |
| The target folder is checked before the transfer and after the question. An upload checks it again before data, rights and replacing. A folder swapped for a link gets nothing | `TransferRunner.IsStillInAsync`, `SftpSession.EnsureFolderAsync` |
| The original of a move is deleted only when it is unchanged | `TransferRunner.RemoveOriginalAsync` |
| A transfer of an earlier run starts only when the user continues it, with the same checks of its folders and its original. A list in which one of these values is missing is damaged, and nothing of it is used | `TransferQueue.Restore`, `KeptTransfers` |
| A folder is not deleted when it is too high in the tree or a folder of the user | `LocalSource.IsDeletable`, `PosixPath.IsDeletable` |
| A folder directly below a root is deleted only when the question named its full path (`namedInFull`), and the root is no system's: a fixed disk without Windows and no system attribute, or a server where the user starts in `/` and sees no `etc`, `usr`, `bin`, `var`, `proc` or drives. What cannot be read counts as a system. Synchronise never passes `namedInFull` | `LocalSource.IsTopFolderDeletable`, `RemoteSource.IsOwnTopFolderAsync`, `MainModel.DeleteAsync` |
| A path with a character that is not valid Unicode, or with U+FFFD, is never sent to the server. The library shows every wrong byte as U+FFFD, so it could mean another file | `SftpSession.CanSend` |
| Links are removed, never followed, in a delete | `SftpSession.RemoveRecursiveAsync` |
| Only a link that the user picked by itself is followed, once, when it is picked. It is never moved. A folder is never written through a link, and only the link that the question was about is removed | `PickedLink.FollowAsync`, `TransferRunner.ExpandAsync` |
| Local deletes go to the Recycle Bin. Wildcards and relative paths are refused | `RecycleBin.Remove` |
| Before a rename, delete, new folder or change of rights on the server, the folder must still be the one on screen | `MainModel.EnsureSameAsync` |
| A name from the server must be one path component | `PosixPath.IsSafeName`, `SftpSession.ListAsync`, `RemoteSource` |
| A name Windows cannot hold is refused, never changed | `WindowsNames`, `TransferRunner.RefuseBadLocalName`, `OfferedFiles.Usable`, `VirtualFiles.Write` |
| A file from the server is never run | `Editors.StartInfo` |
| A copy that an earlier run left behind is deleted quietly only when the server had exactly this content | `EditFolder.FindLeftovers`, `CopyFile.DeleteIfSame` |
| Such a copy is sent only when the user says so, and only to the server, port and user it came from | `EditOrigin.Is`, `MainModel.OfferLeftoversAsync`, `EditsModel.Send` |
| Synchronising changes nothing before the list was shown, and checks each delete again | `SyncModel`, `FolderSync.DeleteAsync` |
| A damaged `sites.json` is moved aside. One from a newer version is not changed | `SiteStore.Load`, `SiteStore.Writable` |

Some gaps are known and cannot be closed with SFTP version 3. The code marks them with `DEFER(...)`, and [TODO.md](../../TODO.md) explains them: `M1-rmrf-race`, `M1-part-race`, `M2-resume-integrity`.

## 6. Where data is kept

The table for users is in [README.md](README.md#where-things-are-kept). This one names the code.

| What | Where | Code |
|---|---|---|
| Sites | `%APPDATA%\MacSCP\sites.json` | `SiteStore` |
| Settings and window position | `%APPDATA%\MacSCP\state.json` | `Profile`, `AppState` |
| Copies for the editor, with a record and a lock each | `%LOCALAPPDATA%\MacSCP\edit\<guid>\`, `<guid>.json`, `<guid>.lock` | `EditFolder`, `EditNote` |
| Passwords and passphrases | Credential Manager, `MacSCP/<site id>` | `CredentialManagerStore` |
| Host keys | `%USERPROFILE%\.ssh\known_hosts`, and `%ProgramData%\ssh\ssh_known_hosts` read only | `KnownHosts` |
| Unfinished transfers | `<name>.<20 characters>.macscp-part` beside the target | `SftpSession.PartPath` |
| The list of unfinished transfers, with a lock for each | `%APPDATA%\MacSCP\transfers\<guid>.json`, `<guid>.lock` | `KeptTransfers` |
| The installed app | `%LOCALAPPDATA%\Programs\MacSCP` | `installer/MacSCP.iss` |
| Results of the scripts | `artifacts\`, not in git | `scripts/` |

With `--profile FOLDER`, `sites.json`, `state.json`, `known_hosts`, `edit\` and `transfers\` are in that folder, the credentials start with `MacSCP <folder>`, and the `known_hosts` of the PC is not read.

There is no log file.

## 7. Common changes

After each change run the tests, and check that a new test fails without your change (see [section 9](#9-tests-tools-and-releases)).

### Add a command with a key and a button

1. Put what it does into a method of `Models/MainModel.cs`, or `PaneModel.cs` when it concerns one list. Ask through `IDialogs`.
2. In the constructor of `Views/SessionView.xaml.cs`, declare a `Command`: label, glyph (a character of Segoe Fluent Icons, or `null`), key, modifiers, when it is possible (`Can`), and what it runs.
3. Add it to `_commands` for the key. For a button, add it to a group of the toolbar or to the array for the `Keys` bar. For a context menu, add it to the call of `Menu`.
4. A key works only while a file list has the focus. If it must work elsewhere, add it to `everywhere` in `Press`. In a text box no command key works.
5. The button gets the automation id `Tool`, `Key` or `Queue` plus the label without spaces. Use it in a test in `WindowTests.cs` or `ServerWindowTests.cs`.
6. Add the key to the table in `README.md`.

### Add a setting

1. Add a property with a default to `AppState` in `Models/Profile.cs`. An older `state.json` without it then loads with the default.
2. Read it with `Profile.LoadState()`.
3. Write it with `SaveState(LoadState() with { ... })`, so the other settings stay. `EditsModel` does it for the editor, `MainWindow.OnClosing` for the window.
4. Test it in `ShellTests.cs`, and add it to the table in `README.md`.

Something that belongs to one server goes into `Site` instead. The Mac version reads the same format, so look at `SiteStore.cs` and the other version first.

### Add a file operation on the server

1. Add a method to `Sftp/SftpSession.Files.cs`. Wrap the library call in `RunAsync`, which adds the time limit and turns errors into `MacScpException`. If the operation creates a name, wrap it in `PreciselyAsync` too, so a taken name gives `AlreadyExists`.
2. If this PC needs it as well, add it to `IFileSource`, `LocalSource` and `RemoteSource`. If not, call it through `RemoteSource.Session`, as `PropertiesAsync` does for the rights.
3. Add a method to `MainModel.cs`. Follow `RenameAsync`: read `Source`, `Path` and `RealPath` first, then ask, then call `EnsureSameAsync` and the operation inside `RunAsync`, then refresh.
4. If it deletes or overwrites, read [section 5](#5-safety-rules) first.
5. Tests: `FileOperationTests.cs` for the session, `SourceTests.cs` for the sources, `MainTests.cs` for the model.
6. Add a command for it, as above.

### Add a column to the file lists

1. If the data is new, add it to `FileEntry`, and fill it in `LocalSource` and in `SftpSession.Files.cs`.
2. Add a property with the text to `Row` in `Models/PaneModel.cs`.
3. Add a value to `SortColumn`, and a case to `PaneModel.Compare`.
4. Add a `GridViewColumn` to `Views/PaneView.xaml`. The `Tag` of its header must be the name of the `SortColumn` value, because `PaneView` reads it with `Enum.Parse`. A wrong name fails as soon as the list is shown.
5. If only one side has it, remove it for the other in the constructor of `PaneView`, as for `RightsColumn`.
6. For a sort key, extend the list of `SortColumn` values in the constructor of `SessionView`. The keys count up from Ctrl+F3.
7. Test the order in `PaneTests.cs`.

A column of the transfer list is in `SessionView.xaml` and shows a property of `TransferRow`.

### Add a dialog

1. Add a method to `IDialogs`. It takes plain data and returns the answer, or `null` when the user cancels.
2. Write it in `Views/Dialogs.cs` with the private class `Box`: `Say` for text, `Line` for a field, `Answer` for a button. With `danger` the button Cancel has the focus.
3. Add it to `FakeDialogs` in `tests/MacSCP.App.Tests/Ui.cs`. A question a test did not expect must make it fail.
4. Models call it on the UI thread. A question that comes from a worker must go through `OnUiAsync` and have a safe answer for the case that it cannot be shown.
5. For a larger window, follow `SyncWindow.xaml` with `SyncModel`.

A new colour must be in `Light.xaml`, `Dark.xaml` and `Contrast.xaml` under the same key. Use it with `DynamicResource`, or it does not change with the theme.

## 8. Build system

There is no build tool of its own: `dotnet` builds, and PowerShell scripts in `scripts/` join the steps. This is the way from the source to the signed setup file:

```mermaid
flowchart TD
    src["src: MacSCP.Core and MacSCP.App"] --> publish
    props["Directory.Build.props: version and settings"] --> publish
    locks["packages.lock.json: exact packages"] --> publish
    publish["publish.ps1: dotnet publish, Release, .NET included"] --> payload["two folders, release_win-x64 and release_win-arm64"]
    store["Certificate store of the user"] <--> cert["certificate.ps1: find or create CN=MacSCP"]
    cert --> cer["MacSCP.cer, the public part"]
    payload --> sign["signtool: sign MacSCP.exe, MacSCP.dll, MacSCP.Core.dll"]
    cert --> sign
    sign --> list["write files.txt, the list of all files"]
    list --> iscc["Inno Setup: installer/MacSCP.iss"]
    props -->|"version"| iscc
    cert -->|"signs setup and uninstaller"| iscc
    iscc --> setup["MacSCP-version-setup.exe and MacSCP-version-setup-arm64.exe"]
    setup --> sums["SHA256SUMS.txt"]
    cer --> sums
    setup --> test["test-installer.ps1"]
```

`installer.ps1` runs everything from `publish.ps1` to `SHA256SUMS.txt`. `test-installer.ps1` is a step of its own.

### A fresh PC

| Install | Version | Needed for |
|---|---|---|
| Windows, 64 bit Intel or AMD | 10 or later | Everything. The app is built for `win-x64` and `win-arm64`, and the second was never run |
| .NET SDK | 11.0.100, or a later 11.0 SDK (`global.json`) | Everything |
| PowerShell | 7 or later. The Windows PowerShell 5 that comes with Windows is refused | All scripts except `icon.ps1`, `falsify.py` and `test-own.py` |
| Git for Windows | No version is set | The source, and its bash starts the test server |
| Docker Desktop | No version is set. It must run Linux containers | All tests that use the server, `falsify.py`, `test-installer.ps1` |
| Python | 3, no exact version is set | `falsify.py`, `test-own.py` |
| Inno Setup | 7. The scripts look for a folder of that name | `installer.ps1`, `test-installer.ps1` |
| Windows SDK with the signing tools | 10. The newest `signtool.exe` found is used | `installer.ps1`, `test-installer.ps1 -Falsify` |

Visual Studio is not required. To build and run only, the .NET SDK is enough:

```powershell
dotnet build MacSCP.slnx
dotnet run --project src/MacSCP.App -- --profile C:\Temp\macscp
```

The first build downloads packages, so it needs the internet.

### The project files and their settings

`MacSCP.slnx` lists the four projects and nothing else. `dotnet build MacSCP.slnx` builds them all.

`global.json`:

| Setting | What it is for |
|---|---|
| `sdk.version`, `rollForward: latestFeature` | Use SDK 11.0.100 or a later one with the same 11.0. Another main version is refused |
| `test.runner` | `dotnet test` uses Microsoft.Testing.Platform, which the test projects are made for |

`Directory.Build.props` applies to all four projects. There is no `Directory.Build.targets` and no central list of package versions.

| Setting | What it is for |
|---|---|
| `TargetFramework` `net11.0-windows` | .NET 11 with the parts that exist only on Windows |
| `Version` | The version of the app |
| `Product`, `Company` | Shown in the file properties of the program |
| `Nullable` | The compiler warns when `null` may be used by mistake |
| `ImplicitUsings` | Common namespaces need no `using` |
| `TreatWarningsAsErrors` | A warning stops the build |
| `AllowUnsafeBlocks` | The calls to Windows functions use pointers |
| `InvariantGlobalization` `false` | Numbers and sorting follow the language of the user |
| `RestorePackagesWithLockFile` | Write and use `packages.lock.json` |

The projects:

| Project | Settings that matter |
|---|---|
| `MacSCP.Core.csproj` | The only package of the app, `Tmds.Ssh`. The brackets in `[0.91.0]` allow exactly this version. Lets the Core tests see internal types |
| `MacSCP.App.csproj` | `WinExe` and `UseWPF`: a window program. `AssemblyName` makes it `MacSCP.exe`. `RuntimeIdentifier` comes from `AppRuntime`, a property of our own: `win-x64`, or `win-arm64` from `publish.ps1 -Arm64`. Both are in `RuntimeIdentifiers`, so one lock file serves both. `SelfContained` `false`, so a normal build uses the installed .NET. `NoWarn` `WPF0001`, because `ThemeMode` is still marked experimental. `app.manifest` and `MacSCP.ico` |
| `MacSCP.Core.Tests.csproj` | A program that runs its own tests. xUnit v3 and the coverage extension. `NoWarn` `xUnit1051`, which would ask for a cancellation token in every call |
| `MacSCP.App.Tests.csproj` | The same with WPF and `win-x64`. Compiles two helper files of the Core tests |

New `.cs` and `.xaml` files are found by themselves. You do not list them anywhere.

### Packages and lock files

Each project has a `packages.lock.json` with the exact version and hash of every package, also those that come along with another, such as BouncyCastle with Tmds.Ssh. It is in git.

* **A normal build** uses the lock file, and writes it again when the packages in the project file have changed. Look at such a change before you commit it.
* **`publish.ps1`** restores in locked mode (`RestoreLockedMode`). If a lock file does not fit the project, it fails. So a release has only packages that are in git.
* The lock files do not list the .NET runtime that `publish.ps1` includes. That comes with the choice of the SDK, so build releases with an up to date SDK.

To update a package:

1. Change its version in the `.csproj`. The two test packages are in both test projects. Keep them the same.
2. Run `dotnet restore MacSCP.slnx --force-evaluate`.
3. Read the difference in all four lock files. A package you did not expect is worth a question.
4. Run the tests, debug and release.
5. Commit the project files and the lock files together.

**The SSH library.** Read first what changed in it. Only `LoginConversation.cs`, `SftpSession.cs`, `SftpSession.Files.cs`, `SftpSession.Read.cs` and `SftpSession.Transfer.cs` should need changes. `ConnectionTests`, `OneTimeCodeTests`, `AgentTests`, `FileOperationTests` and `TransferTests` check the behaviour the app relies on.

**.NET.**

1. For a later SDK of .NET 11, install it. `global.json` accepts it.
2. For a new main version, change `global.json`, and `TargetFramework` in `Directory.Build.props`. Then change the folder name `net11.0-windows` in `scripts/falsify.py` and `scripts/test-installer.ps1`, and in this guide.
3. Refresh the lock files, run all tests in both builds, then build and test the installer. The installer contains .NET, so a security update of .NET needs a new release of the app.

### Output folders

None of these is in git. All can be deleted.

| Folder | What makes it |
|---|---|
| `src/MacSCP.App/bin/Debug/net11.0-windows/win-x64` | `dotnet build`, `dotnet run`, `test.ps1` |
| `src/MacSCP.App/bin/Release/net11.0-windows/win-x64` | `test.ps1 -Release` |
| `src/MacSCP.Core/bin/<build>/net11.0-windows` | The same. The library has no `win-x64` folder |
| `tests/<project>/bin/<build>/net11.0-windows` | The test programs. Those of the app have `win-x64` below it |
| `*/obj` | Files between the steps |
| `artifacts/publish/publish/MacSCP.App/release_win-x64` | `publish.ps1`: the app as it is installed |
| `artifacts/publish-arm64/publish/MacSCP.App/release_win-arm64` | `publish.ps1 -Arm64` |
| `artifacts/publish-jit`, `artifacts/publish-arm64-jit` | The same with `-NoReadyToRun` |
| `artifacts/installer` | `installer.ps1`: the four files to hand out |
| `artifacts/falsify`, `artifacts/falsify-installer` | Working copies of the checks. The second is removed at the end |

`publish.ps1` uses `--artifacts-path`, so it has its own `bin` and `obj` and does not disturb a normal build.

### How the app is published

| Option in `publish.ps1` | Why |
|---|---|
| `--self-contained true` | .NET and WPF are included, so users need not install .NET. The price is a larger setup file and that updates of .NET need a new release |
| `PublishReadyToRun` | Code is compiled ahead, so less is compiled at the start. When measured, it added 3 MB to the setup (51.7 instead of 48.4 MB). The first start was faster, the later ones were not ([Fixed.md](../../Fixed.md)) |
| `PublishTrimmed=false` | Nothing is cut out of .NET |
| `RestoreLockedMode=true` | Only packages from the lock files |
| `SatelliteResourceLanguages=en` | Leaves out the other languages of WPF. The app speaks English only |
| `DebugType=none` | No `.pdb` files. They would contain folder names of the PC that built it |

The script then reads every `.exe` and `.dll` and stops when one is for another processor.

**Do not add `-r win-x64` or `-r win-arm64`.** The project names the runtime already. With `-r` the runtime would also be used for `MacSCP.Core`, and its `packages.lock.json` would change.

### The scripts

They find their files by their own place, so you can start them from any folder.

| Script | Needs | Does and leaves |
|---|---|---|
| `test.ps1` | Docker, Git | Starts the two test servers if they are not up, builds the solution, runs both test programs. `-Release`, `-Coverage`, `-Filter`. The exit code is not 0 when a test failed or was skipped |
| `falsify.py` | The test server, Python | Result on the screen. Exit code 1 when a defect was not noticed |
| `test-own.py` | The test server, Python, git | Copies in `artifacts/own`. Result on the screen. Exit code 1 or more when a test failed |
| `publish.ps1` | The lock files | Deletes the last published folder, publishes, and returns the new folder. `-Arm64` for the other processor, `-NoReadyToRun` to compare |
| `certificate.ps1` | | Returns the thumbprint. Creates a certificate if there is none. `-Export FILE` writes the public part |
| `installer.ps1` | Inno Setup, Windows SDK | Calls the two above, `publish.ps1` once for each processor. Empties `artifacts/installer` and fills it again. `-Timestamp` contacts a public service |
| `test-installer.ps1` | The test server, a debug build of the app tests, Inno Setup | Installs and removes the app. Calls `installer.ps1` when the setup file is missing or older than the sources. `-Setup FILE`, `-SkipEndToEnd`, `-Transfer`, `-Arm64`, `-Falsify`. `MACSCP_TEST_CONTAINER` and `MACSCP_TEST_PORT` name another test server for the upgrade during a transfer |
| `check-editors.ps1` | The test server, Visual Studio Code | Build in `artifacts/check-editors`. Starts its own Visual Studio Code on a desktop nobody sees, with temporary settings. Notepad is not checked: the one of Windows 11 opens the earlier tabs of the user again, so a script cannot keep apart from them. Exit code 1 or more when the check failed |
| `check-large-drag.ps1` | The test server, 6 GB free in the temporary folder | Build in `artifacts/check-large-drag`. Takes two to four minutes. `-Configuration Release`. Exit code 1 or more when the check failed |
| `icon.ps1` | | Draws the icon into the file named with `-Out`. Only when the icon changes: `scripts/icon.ps1 -Out src/MacSCP.App/MacSCP.ico` |

The order for a release is `test.ps1`, `falsify.py`, `installer.ps1`, `test-installer.ps1`. See [Making a release](#making-a-release).

### How the installer is put together

`installer/MacSCP.iss` is the script for Inno Setup. It cannot be compiled alone, because `installer.ps1` passes the version (`/DAppVersion`), the folder with the app (`/DPayload`) and the command for signing (`--signtool`). `/DArm64` makes the setup for the other processor.

| Part | What it does |
|---|---|
| `[Setup]` | Name, `AppId`, target folder, no administrator rights, the processor (`x64compatible`, or `arm64` with `/DArm64`), compression, signing of setup and uninstaller |
| `[Messages]` | Texts of our own: the app is still open and may be asking something, what stays after the removal, and that the setup for ARM64 is the wrong one for this PC |
| `[Tasks]`, `[Icons]` | The start menu entry, and a desktop icon if the user wants one |
| `[Files]` | `MacSCP.exe` first, then all the rest. If the program still runs, the installation stops before anything old is replaced |
| `[Run]` | Offers to start the app at the end, but not in a silent installation |
| `[Code]`, `RemoveStaleFiles` | After an upgrade, removes files that are in the `files.txt` of the old version and not in the new one. Other files stay |
| `[Code]`, `InitializeUninstall` | The uninstaller does not start while the app runs |

`installer.ps1` writes `files.txt` into the published folder just before Inno Setup runs.

**Never change `AppId`.** Windows would treat the next version as another program and not replace the old one.

`test-installer.ps1` installs into a temporary folder and stops when MacSCP is already installed on the PC. It checks the checksums, the signatures, the list of files, the upgrade from an older version, the upgrade during a transfer and the removal, and runs the two end to end tests against the installed program. With `-Falsify` it builds eleven installers, ten of them broken, and checks that each is judged correctly. That needs the files `installer.ps1` left.

What the installer does for the user is in [installer/README.md](installer/README.md).

### Signing and the certificate

`certificate.ps1` looks in the certificate store of the current user (`Cert:\CurrentUser\My`) for `CN=MacSCP` with a private key and more than 30 days left. It takes the one that ends last. If there is none, it creates one: RSA with 3072 bits, SHA-256, five years.

`installer.ps1` then signs with `signtool`:

1. `MacSCP.exe`, `MacSCP.dll` and `MacSCP.Core.dll` in the published folder. The files of others are left as they are.
2. The setup program and the uninstaller. Inno Setup calls `signtool` for these.

The certificate is self-signed, so Windows does not know the publisher and warns. The signature shows only that a file has not changed, to someone who compares the thumbprint. No script makes the certificate trusted.

Without `-Timestamp` the signatures end with the certificate. With it they stay valid.

**Replacing the certificate** happens by itself in the next `installer.ps1` once the old one is gone or has 30 days or less left.

* The private key cannot be exported. On another PC the script creates another certificate.
* A new certificate has a new thumbprint. Users who compare it must be told, so publish it.
* To use a certificate from an authority, change `certificate.ps1` to find it. `test-installer.ps1` must change too, because it expects a signature that Windows does not trust.

### The version number

It is `<Version>` in `Directory.Build.props`. The program, the name of the setup file, the list of installed apps and the upgrade all take it from there. To raise it, change that one line.

Use three numbers, such as `0.2.0`. `installer.ps1` refuses anything else, such as `0.2` or `0.2.0-beta`.

`app.manifest` has a version of its own, `0.1.0.0`. No script reads or changes it.

### No CI

There is no `.github` folder and no other CI file in the repository. Nothing is built or tested unless somebody does it.

A CI job would have to:

1. Use a Windows PC or runner with the tools of the table above. Docker there must run Linux containers, because the test server is one. The tests also call `docker exec` themselves, so a server on another machine is not enough.
2. Run `scripts/test.ps1`, then `scripts/test.ps1 -Release`. Both give a usable exit code.
3. Run `python scripts/falsify.py`. It takes long, so once a night may be better than for each change.
4. Run `scripts/publish.ps1`, which also shows that the lock files fit.
5. For a release, run `scripts/installer.ps1` and `scripts/test-installer.ps1`. The PC must not have MacSCP installed.

Two things to solve first:

* **The certificate.** A runner that starts empty each time would create a new certificate, with a new thumbprint, for each build. Sign on one PC that stays, or give the runner a certificate and keep its key secret.
* **The desktop.** The app tests and the installer test open windows on a hidden desktop. Try whether this works for the account the runner uses.

## 9. Tests, tools and releases

What to install is in [section 8](#a-fresh-pc).

### Running the app while you work

Open `MacSCP.slnx` in Visual Studio, make `MacSCP.App` the start project, and set the command line to `--profile C:\some\empty\folder`. Then your own sites, passwords and known servers are not touched.

The test server is a good server to try things on. `scripts/test.ps1` starts it if needed. It listens on `127.0.0.1` port 2222, user `tester`, password `testpass`. The user `limited` with the same password is not allowed to change rights and times. More about it is in [docs/ARCHITECTURE.md](../../docs/ARCHITECTURE.md).

A second one asks for codes. `scripts/test.ps1` starts it too, with `../../shared/test-server/otp-server.sh ensure`. It listens on port 2223. The user `code` with the password `testpass` is asked for the code `424242`. What the other users are asked is in `../../shared/test-server/otp/sshd.pam`.

Good places for a breakpoint: `SessionView.Press` for a key, `MainModel.ConnectAsync` for a login, `TransferQueue.Finish` for the end of any transfer, `SftpSession.Map` for any error of the SSH library.

### Running tests

```powershell
scripts/test.ps1                        # debug build, all tests
scripts/test.ps1 -Release               # optimised build
scripts/test.ps1 -Coverage              # writes artifacts/coverage-<test program>.xml
scripts/test.ps1 -Filter "*QueueTests"  # only classes that match
```

Run both builds before a release. The app calls Windows functions directly, and a mistake there can show only in the optimised build.

For one test, start the test program itself after a build:

```powershell
tests/MacSCP.Core.Tests/bin/Debug/net11.0-windows/MacSCP.Core.Tests.exe --filter-method "*.Name_of_the_test"
tests/MacSCP.App.Tests/bin/Debug/net11.0-windows/win-x64/MacSCP.App.Tests.exe --filter-method "*.Name_of_the_test"
```

`test.ps1` counts a skipped test as a failure. Without the server, tests fail and do not skip.

The coverage files are in the Cobertura format. Visual Studio and most coverage viewers read it.

What each test class covers is in [section 2](#testsmacscpcoretests). How the tests work:

* `TestServer` gives each test class its own folder on the server and on this PC, and removes both. `Shell` runs a command inside the container, for example to change a file behind the back of the app.
* `CuttableProxy` cuts, freezes or slows down a connection.
* App tests run inside `Ui.RunAsync`, on one UI thread with the real resources. `Ui.UntilAsync` waits for something to become true. Do not use a fixed delay. Make limits wide: a PC that is busy with other work needs many times the usual time.
* The app tests run on a desktop nobody sees, so they do not take the focus. Set `MACSCP_VISIBLE=1` to see the windows.
* The end to end tests start the real program. `MACSCP_EXE` names another one to test, and `MACSCP_PICTURES` a folder for pictures of the windows. Set `MACSCP_VISIBLE=1` too, or the pictures show empty windows. `MACSCP_TEST_PORT` sets another port for the server.
* A test that uses a dangerous path must use `RecordingRemover` or `OnlyInside`, never the real remover.

### Checking that the tests notice defects

`scripts/falsify.py` puts one defect at a time into a copy of the source, builds it, and runs the tests that should fail.

```powershell
python scripts/falsify.py               # all defects, takes long
python scripts/falsify.py --check       # only whether each defect still matches the code, one second
python scripts/falsify.py "queue:"      # only those with this text in the name
```

| Result | Meaning |
|---|---|
| `noticed` | A test failed, twice. This is what you want |
| `NOT NOTICED` | No test failed. Write or repair a test |
| `BAD MUTATION` | The text to replace is not in the file exactly once. The code has changed, so update the entry |
| `DOES NOT BUILD` | The defect is not valid C#. Change the entry |

It works in five copies below `artifacts/falsify`. Your source is never changed. `noticed.json` there remembers which test noticed each defect, and that test runs first the next time. The exit code is 1 when any defect was not noticed.

A defect can also make a test wait for ever. Each wait in the tests of the app ends with a message after `Ui.Patience` seconds (240, and 40 in this script), and a blocked UI thread or a lost error there fails the test that runs. So do not put a fixed limit that is longer than that into a test. `the tests hang` or `the tests crash` instead of a name means that no test failed before the limit of three minutes: give the wait in that test a message.

The broken code really runs, so a defect must not reach anything outside the folders of its test. This went wrong once: code that followed links changed the rights of the home folder of the test server, because the test had a link to it. Every later test failed, and so every defect looked noticed. Now the tests that noticed something run once more without a defect at the end. `PROVES NOTHING` means that one failed then too: repair the PC or the test server and run again.

To add a defect, append a line to the list `M`. This one is in it already:

```python
('two jobs write one file',Q,'if (IsClaimed(DestinationOf(e.Job), e)) continue;','','*QueueTests'),
```

The parts are: a name, the file, the text to find, the text to put there, and the test classes to run. A path that starts with `App/` is below `src/MacSCP.App`. Any other is below `src/MacSCP.Core`, and the letters at the top of the list, such as `Q`, are short names for files there. The text to find must be in the file exactly once.

Never add a defect that removes a guard while a real delete can follow. For this reason the check for wildcards in `RecycleBin` is not in the list.

### Making a release

There is no build server and no script that publishes. A release is made by hand:

1. Raise `<Version>` in `Directory.Build.props` ([more](#the-version-number)).
2. Run `scripts/test.ps1` and `scripts/test.ps1 -Release`.
3. Run `python scripts/falsify.py`.
4. Run `scripts/installer.ps1`, with `-Timestamp` if the signatures shall outlive the certificate.
5. Run `scripts/test-installer.ps1`.
6. Commit the new version and push.
7. Hand out all four files from `artifacts/installer`.

## 10. Troubleshooting

| What you see | Where to look |
|---|---|
| "Docker does not answer" | Start Docker Desktop |
| Many tests fail at once with a connection error | The test server is not running or stuck. In Git Bash: `../../shared/test-server/sftp-server.sh status`. If it is stuck, `reset` removes it with its keys, and `start` makes a new one |
| Logins of every user fail after a change of the PAM file of `macscp-test-otp` | A condition with a jump, such as `success=1`, breaks `pam_setcred` in OpenSSH 9.7. Use `nullok` for users without the module |
| A change to the `Dockerfile` of the test server has no effect | Raise the number in `IMAGE` in `sftp-server.sh`, then run its `start`. `test.ps1` does not start the server again when it is already running |
| `publish.ps1` or `installer.ps1` fails in the restore | They accept only what the lock files say, and a package version changed. Run `dotnet restore MacSCP.slnx --force-evaluate` and commit the lock files |
| The build stops on a warning | Warnings are errors here. Fix the cause |
| The build cannot write `MacSCP.dll` or `MacSCP.exe` | The app is still running from the build folder |
| App tests end with exit code 99 | They reached the limit of `OwnDesktop`. A dialog may be waiting for an answer. Run with `MACSCP_VISIBLE=1` |
| A test says a question was not expected | `FakeDialogs` got a question the test has no answer for. Often this is the real finding |
| "Something went wrong" in the app | An error no code expected. `App.xaml.cs` shows it and goes on. The whole error goes to the error output. Run in the debugger to see it |
| "The key of ... is not the one recorded in ..." | `SftpSession.CheckHostKeyAsync`. Only if the server was really set up again, remove its line from `known_hosts` |
| Login works in `ssh` but not here | `SftpSession.Credentials`. PuTTY keys are not supported. For servers that ask questions, `LoginConversation`. For the agent, the Windows service must run |
| "Cannot set up a secure connection: The packet contains an unexpected value" | The server sends an SSH ignore message early, which Tmds.Ssh 0.91.0 does not expect. asyncssh 2.14.2 does so. Only the library can fix it (W-ssh-ignore in TODO.md) |
| A transfer stays in "queued" | Another job writes to the same file (`IsClaimed`), or the queue waits two seconds after a network error (`NotBefore`, `_offlineUntil`) |
| All transfers are paused with the same reason | No connection could be made. See `TransferQueue.Finish`. After the cause is gone, choose Continue |
| A transfer starts from 0 and does not resume | The source changed, or the part file on the server is open to others, or the target has another name. Then the id or the checks do not match |
| "The folder is no longer the one the list shows" | The folder was replaced or is a link that leads elsewhere now. Refresh |
| A colour is missing | A key is missing in one of the three colour files |
| A new button is always disabled | Its `Can` returns false. `UpdateButtons` runs it after most input and after changes of the model |
| "MacSCP is installed on this PC" from `test-installer.ps1` | Remove the installed app first. The test will not touch it |
| "Inno Setup 7 is missing" or "signtool.exe is missing" | Install them. The message says from where, or what to choose |
| `BAD MUTATION` from `falsify.py` | The code of that defect was changed. Update its entry |
| `PROVES NOTHING` from `falsify.py` | The tests fail without a defect too. Look at the test server first: `docker rm -f macscp-test-sftp`, and `scripts/test.ps1` starts a new one |
| "Another run is at work in the same copies" from `falsify.py` | A second run. Wait for it. `artifacts/falsify/pid` holds its process number |
