# Worker "window": what was measured

## W-kept-limits
- The list (file format 2) has a date for each transfer. A login that only looks at it does not change the date. Lists of format 1 take the date of their file.
- 50,001 transfers in the queue: the question on leaving names the limit and the rest. The list that is written holds the first 50,000 and the number of the others.
- A last save that fails is told after the sessions have ended. With the real window: the message stayed open for more than 9 seconds, longer than the 8 seconds the window waits for its sessions.
- Lists of a server that nobody logs in to again stay on the disk, because there is nobody to tell.

## W-edit-leftovers-rest
- After a login the app looks again at the copies of earlier runs, but only at those whose record has the same host, port and user. "Send" makes an edited file out of the record, and its first check sends it with the recorded size and time. So the question about a file that changed on the server is the same one as for every save.
- With the real program: a copy that was changed after a forced end was kept at the next start, sent after the login of the third start, and was gone from this PC after that.
- Two copies of one file: both uploads start together, and the queue still asks, because it looks at the file once more before it replaces it. A lock of its own in EditsModel changed nothing in the test, so there is none.
- Copies of versions that did not write down the rights: a file that is gone on the server by then comes back with 600.
- scripts/falsify.py kept a test file in its copy that was no longer in the tree it was started from, and then said "proves nothing" about it.

## W-drop-first-move
- Reproduced: a drop event on a folder row without a move before it went to the open folder. A drop on another row than the last move went to the row of the move.
- Now `PaneView.OnDrop` looks at the row under the drop itself.

## W-drag-limits
- Microsoft's page on FILEDESCRIPTORW: `cFileName[MAX_PATH]`, "null-terminated". So 259 characters are all there is. A longer path cannot be dragged, and the queue (other pane) is the way for it.
- The pane now counts such paths in one sentence and names the other pane, in place of one message for each name.
- When the list of files cannot be had, the other program shows nothing. Now a message says so, once for each drag, not after a login the user cancelled and not after a disconnect.

## W-drag-leave
- There is a safe signal. `StartOperation` arrives as a call of the process that copies, and Windows tells its process id (`I_RpcBindingInqLocalClientPID`, documented). MacSCP keeps that process open and asks Windows whether it still runs. Measured with the shell of Windows in a second process: after a forced end, the copy no longer counts at once. It was up to two minutes before.
- The same signal covers a shell that waits for an answer (replace the file?): it counts as copying without any request, and its connection may close meanwhile.
- With the real window: closing during such a copy asks, "no" keeps window and copy, "Quit" ends both.
- Not tried: a crash of the user's own Explorer (it would take the taskbar away) and a real upgrade by the installer during a copy. The upgrade uses the same `MustAsk`.

## W-motw-drag
- Cause: ours. `ZoneIdentifier` is an array with one number for each item of the list, and we gave one number for all. Microsoft's page about the clipboard formats does not name the format, so this was measured on Windows 11 with a log of every call of the shell.
- The shell asks for it once, with lindex -1, after the list. With one number the first item was marked and nothing else, in four orders of the same files. With one number for each item every file was marked in all four, also below folders.
- Before and after each file the shell asks our object for `IObjectWithSite` and `IInternetSecurityManager`. Offered as a trial, the second one only got a site (`SetSecuritySite`) and was never asked for a zone. So it does not matter here. The order of files and folders does not matter either.
- The gap after the drop: a copy counts from `StartOperation` on. With another process that was so since W-drag-leave. Now it is so too when Windows does not give the process.
- Not tried: the real Explorer with a real mouse, and Windows 10.
