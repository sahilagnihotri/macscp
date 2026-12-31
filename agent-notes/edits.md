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
