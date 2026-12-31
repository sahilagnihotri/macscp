# Notes of the worker "edits"

## W-edit-leftovers (2026-12-31)
- Each copy has `<guid>.json` (server, user, path, SHA-256 of what the server is known to have) and `<guid>.lock` beside its folder. The lock is an open file, so Windows takes it away when the app ends in any way. Two running copies of the app do not see each other's edits as leftovers.
- The next start deletes a copy quietly only when its hash matches and nothing else is in its folder. The others are shown once before the login: open folder, delete (asks again, Recycle Bin), keep.
- These always count as changed: no or damaged record, copies above 64 MB (hashing them at each save would hold up the window), another file beside the copy.
- A folder that holds a link is never deleted by the app, only named. A copy folder that is itself a link is neither touched nor shown.
- A version without locks that runs at the same time as this one: its open copies look like leftovers without a record. They are shown and never deleted without an answer.
- Left out on purpose: sending such a copy from the question. The question comes before the login, so there is no server to compare with yet. It would need a second question after the login to the same site. The user opens the folder and uploads the file, and the usual question about replacing comes.
- Not tested: a delete from this question into the real Recycle Bin. The tests use a remover that works only in the test folder. The Recycle Bin itself has its own tests.
- Not tested: the button "Open folder" with the real Explorer, because its window would open on the desktop of the user. A symbolic link to a file in a copy folder is not tested either (it needs special rights), a junction is.

## W-editor-save (2026-12-31)
- `scripts/check-editors.ps1` starts a Visual Studio Code of its own (temporary settings and extensions, on a desktop nobody sees) and presses Ctrl+S through its debugging port, so no key goes to Windows. Version 1.151.1: two saves, both reached the server, 3 of 3 runs. It writes into the same file and does not replace it. Without Ctrl+S the check fails, as it should.
- Notepad was NOT checked. Notepad 11.2609.11.0 is one program for all its windows and opens the earlier tabs of the user again, also unsaved ones. A script cannot keep apart from them safely. To check by hand: F4 on a file of the server, save, look at the server.
- The check is compiled only with EDITOR_CHECK, so the standard tests neither run nor skip it.

## About the tests
- With longer limits all 8 defects that had only "hung" or were unclear were noticed by a named test.
- `falsify.py` counts "the tests hang" as noticed. For EditSyncTests that says little: opening its 300 MB file took 69 s on a busy PC, also without my change, and the limit for the class is 120 s. A second run that ends differently gives "NOT NOTICED (exit -1)", which says as little. For these defects use longer limits and look for the name of a test.
- `OfflineEditTests.A_save_without_a_connection...`: see W-offline-test below.
- A full release run printed "edit-me.txt The system cannot find the path specified." once. No test failed. Origin not looked into.

## W-offline-test (2027-01-01): a defect of the app, fixed
- "Send again" was lost when the queue was ahead of the screen. `EditsModel.SendAgain` only called `Resume`, which does nothing unless the job is paused. When the try was still running, or had failed or been cancelled without the row knowing yet, nothing remembered the wish. The row then said "Not saved to the server", so the user was told, but nothing was sent. The same happened when the queue put the waiting upload aside after the wish.
- What led to it in the test: a save during a paused upload resumed it, but the edited file still remembered the older save as the one being sent. After the failure the copy counted as changed, and a second try started that nobody asked for. That also broke the rule that one save is one try (a refused login repeated can lock an account).
- Fix: the queue is asked for the real state, the wish is kept until the running try has ended, and an upload that goes on remembers the present save. A cancel or a pause by the user after the wish wins.
- `SendAgainTests` forces each order by holding back the news of the queue and each login. Before the fix 5 of its 7 cases failed.
- The old test with the order forced (UI thread held while the second try fails) failed on the old code at the same line, with the same text, after 4 min 32 s. The two failures under load were not recorded in enough detail to prove that they had this order. The text they printed was the state at the BEGINNING of the wait. The test now prints the state at the end.
- Not ruled out for those two failures: `CuttableProxy` stops accepting for good when one connection to the test server fails. Never seen, but it would look similar.
- `TransferQueue.cs` needed no change.
