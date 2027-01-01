# Windows, third round: the smaller open items

> **Status:** DONE

Goal: close the small Windows items in TODO.md that can be done on the Windows PC. Each item is one commit with its tests. Paths are below platform/windows.

## Decisions
- W-delete-near-root: on a server, a folder directly below the root can be deleted only when the folder after login is `/` itself and the root has none of `etc`, `usr`, `bin`, `var`, `proc` (so it is a root of the user's own, a chroot). When that cannot be read, it stays refused. On this PC, a folder directly below a drive can be moved to the Recycle Bin when the drive is not the system drive and the folder is not marked as a system folder. On the system drive it stays refused. The root itself is never deleted. The question names the full path.
- W-picked-links: a link that is picked by itself is copied as what it points to (a file, or a folder with its contents). Links inside a folder are still left out and named. A link that points nowhere, or to a folder that contains it, is refused with a reason. Moving never deletes the target of a link: a move of a picked link is refused with a reason. Uploading a folder onto a link to a folder asks like for any other taken name, and never writes through the link without that answer.
- W-link-target-all: "the same for the rest" given for a plain file does not count for links; the first link asks again, and its answer counts for later links.
- W-kept-limits: entries older than 30 days and more than 50,000 entries are not kept, and the user is told. A failed last save is told at the end.
- W-edit-leftovers-rest: after the login to the same server and user, left copies that changed are offered again, and can be sent through the normal path with its check for changes on the server.
- W-part-orphans-old: part files with the older name are only named to the user, never deleted without an answer, because their owner cannot be proven.
- W-arm64: a second installer is built for ARM64. It cannot be run here, which is said in the README.

## Queues
| Worker | Items in this order | Owned paths |
|---|---|---|
| transfers | W-link-target-all, W-picked-links, W-recheck-test, W-part-orphans-old | src/MacSCP.Core/Transfers except KeptTransfers.cs and Offered*.cs, App/Models/TransfersModel.cs, their tests |
| server | W-delete-near-root, W-bad-utf8, W-otp-real (Google Authenticator in the container), W-otp-info, W-otp-sessions | src/MacSCP.Core/Sftp, src/MacSCP.Core/Files, shared/test-server, their tests |
| window | W-kept-limits, W-edit-leftovers-rest, W-drop-first-move, W-drag-limits, W-drag-leave | Core/Transfers/KeptTransfers.cs and Offered*.cs, Core/Editing, App/Shell, App/Models/EditsModel.cs, LeftoversModel.cs, MainModel.Queue.cs, MainModel.DragOut.cs, their tests |
| checks | W-falsify-hang, W-arm64, a file over 4 GB and a second process in W-drag-check | scripts, installer, only the tests named in W-falsify-hang |

Not possible here: Mac items, Windows 10, SmartScreen (sends data to Microsoft), a real Duo server, a FAT disk or network drive without administrator rights. W-target-swap stays: SFTP v3 has no way to close that moment.

## Rules for every worker
1. Never mention AI in commits, no attribution lines, never `--no-verify`. No dashes as punctuation in any text. Simple English.
2. Work on master, no branches, no worktrees. One item, one commit, at once: `git add <paths> && git commit -m "..." -- <paths>`, never `git add -A`. Check `git diff` of your paths before the commit: two workers never hold uncommitted edits in one file. Do not push; the main session does.
3. Shared files (MainModel.cs, MainModel.Commands.cs, SessionView.xaml*, Dialogs.cs, IDialogs.cs, PaneView.xaml*, PaneModel.cs, Ui.cs, falsify.py, the guides) only while you hold `mkdir artifacts/claims/shared`. Short edits, commit, `rmdir`. Need a file of another worker? Message that worker, or leave it and report.
4. Build and test with `python scripts/test-own.py [--core|--app] LABEL PATH... [-- test args]`, only the test classes you need. Do not run the whole suite; the main session does. Split slow commands. At most one build or suite at a time for each worker. Stop only processes you started, by id.
5. Every fix has a test that failed without it, and an entry in scripts/falsify.py that you ran from your own copy (`scripts/falsify.py "name"`) and saw noticed by a named test. Debug and release where native calls are involved. Report skip counts.
6. Destructive input only reaches a fake or a folder made by the test itself below %TEMP% or in the test container. Falsifying never switches off a guard while something real is in reach: give it a fake first. Never delete real files, never format or mount disks, never change system settings.
7. Never guess: look at the source or the documentation, or run it. When an item is impossible or unsafe, say why in TODO.md words and go to the next. No questions that block you: take the safest choice and report it.
8. Update README or ARCHITECTURE in the same commit when behaviour changes. Do not edit TODO.md, Fixed.md, tasks.md; append what you measured to `agent-notes/<name>.md` and commit it with the item.
9. Nothing about the user or the project goes to outside services.
10. End with a short report: for each item the commit, tests that failed without it, what is left.
