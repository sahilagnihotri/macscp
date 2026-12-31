# tasks.md

## CURRENT (2026-12-31) Windows version
| ID | Goal | Owned paths | Status | TODO |
|----|------|-------------|--------|------|
| W1 | Folder split | platform/osx/, shared/ | awaiting-verification (needs a Mac run) | W1-mac-verify |

## CURRENT (2026-12-31) Windows version, second round: open items that can be done on the Windows PC
Paths below platform/windows. Shared files (MainModel.cs, SessionView.xaml*, Dialogs.cs, IDialogs.cs, PaneView.xaml*, Ui.cs, falsify.py, the guides) are changed under the claim `artifacts/claims/shared`, in short edits.
| ID | Goal | Owned paths | Status | TODO |
|----|------|-------------|--------|------|
| N1 | Small fixes (main) | Core/Files, Core/Sites/SshConfigImporter.cs, App/Models/LoginModel.cs, PaneModel.cs, PaneView | verified except W-link-target, which N3.queue does (20075b0) | W-link-target, W-delete-near-root, W-missing |
| N2 | WinSCP gaps (main) | new App/Models/MainModel.Files.cs, Core/Files | verified (408 Core and 145 App tests, 15 defects noticed) | W-remote-move, W-missing |
| N2.1 | Rights of a whole tree: special bits never reach files, others cannot write to a folder while it is worked on, ask also when a chosen folder is open to all (from a security review of f16dde8) | Core/Files/FileTree.cs, FileTreeTests, CommandTests, MainModel.PropertiesAsync | verified (b897c72: 15 Core and 20 App tests, 8 defects noticed) | none |
| N3.queue | Queue speed, orphans, mark of the web, kept queue | Core/Transfers, Core/Sftp/SftpSession.Transfer.cs, App/Models/TransfersModel.cs, QueueTests, TransferTests | W-queue-speed, W-link-target, W-part-orphans done (code of the last one read). W-motw (0f93207, code read, tests repeated). In progress: W-queue-kept | W-queue-speed, W-part-orphans, W-motw, W-queue-kept |
| N3.login | One time codes, cancel while connecting | Core/Sftp/SftpSession.cs, ConnectionSettings.cs, ConnectionTests, shared/test-server | W-otp verified (34c5fc7, bc495d7: code read, 44 Core and 4 App tests run again on HEAD). W-otp-saved (c2c877d) and W-otp-sessions (c21a2fe): code read | W-otp, W-missing |
| N3.edits | Copies after a crash, saving from real editors | Core/Editing, App/Models/EditsModel.cs, EditTests, EditSyncTests | W-edit-leftovers (code read) and W-editor-save done. W-offline-test (73b051d, code read, tests repeated). No work assigned | W-edit-leftovers, W-editor-save |
| N3.drag | Drag files of the server to Explorer | new App/Shell/VirtualFiles.cs, its tests | W-drag-out: code read (65c9ccd). W-drag-close (68fd1de, code read, tests repeated). No work assigned | W-drag-out |
| N4 | Installer seen, upgrade while busy, origin of the archives | platform/windows/installer, scripts/test-installer.ps1, platform/osx/scripts/deps | done (code read), waits for the final full run | W-installer-seen, W-upgrade-busy, S1, S2 |

## 2026-12-13
| ID | Goal | Owned paths | Status | TODO |
|----|------|-------------|--------|------|
| M0.1 | Repo, TODO, tasks, README | repo root | verified | M0 |
| M0.2 | Package skeleton, scripts | Package.swift, Sources/, Tests/, scripts/ | verified | M0.2 |
| M0.3 | libssh2 static build + CSSH | scripts/deps/, Vendor/, Sources/CSSH/ | verified | M0.3 |
| M0.4 | OpenSSH test container script | scripts/test/ | verified | M0.4 |
| M1 | SFTPKit: session, auth, host keys, file ops, transfers | Sources/SFTPKit/, Tests/SFTPKitTests/ | verified (debug and release, key tests falsified) | M1 |
| M1b | Agent auth, connect path tests, coverage run, x86_64 slice | Tests/SFTPKitTests/, scripts/deps/, scripts/test-x86.sh | verified (falsified, debug, release, x86_64) | M1-cov-rest |
| M2 | FileSource, transfer queue, worker pool | Sources/FileSystemKit/, Sources/TransferKit/, Tests/FileSystemKitTests/, Tests/TransferKitTests/ | verified (78 tests, falsified, debug, release, x86_64, TransferKit coverage 98.76%) | M2-cov-rest |
| M3 | Site store, Keychain, ssh_config import | Sources/SiteStore/, Tests/SiteStoreTests/ | verified (24 tests, falsified, debug, release, x86_64) | M3-include, M3-keychain-signed |
