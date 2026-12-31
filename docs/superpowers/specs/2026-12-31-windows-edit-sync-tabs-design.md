# Edit, synchronise and tabs on Windows

Status: PROCEEDING 2026-12-31. The user asked for all three and for local editors such as Visual Studio Code. The
details below are my call.

## Edit a file of the server (F4)

1. The file is downloaded by the queue into a new private folder below `%LOCALAPPDATA%\MacSCP\edit`.
2. The editor starts with that file. Each save is sent back by the queue, so it is visible, repeated after a lost
   connection, and written through a part file like every upload.
3. A save replaces the file on the server without a question only while that file still has the size and time it had
   when it was opened or last saved. Otherwise the normal conflict question comes.
4. For a link the file it leads to is edited. An upload would otherwise replace the link.
5. F4 on this PC opens the file itself.

Editors: Visual Studio Code, Notepad++, Sublime Text, Visual Studio and Notepad when found, or any program the user picks.
The user chooses the default: the first F4 asks and remembers it. "Edit with..." (Shift+F4) takes another one for one file or
changes the default. The file is always given to a chosen editor as an argument and never opened "as Windows would": for a
script or program from the server that would run it.

On leaving, copies that were sent back are deleted. A copy with changes that did not arrive is kept and its place is shown.

Rejected: an editor of our own (worse than what is installed, much code), and a file system watcher (editors save in
several ways, some by renaming, and the watcher drops events; looking at size and time once a second does not).

## Compare and synchronise

- Compare (Shift+F2): marks in both panes what is missing on the other side or differs. Changes nothing.
- Synchronise (Ctrl+S): compares both folders with everything below, shows a list of what would happen, and does what is
  ticked. Directions: to the server, to this PC, both ways (the newer one wins).
- Equal means the same size and the same time to two seconds. Same time with another size, or both ways without a clear
  winner, is shown and not ticked.
- Deleting what exists only on the target is off, is never offered both ways, and needs a second yes.
- Links, special files and names one side cannot hold are listed and left alone.
- Everything is checked again when it happens: a file that changed after the list was made is asked about or kept.

Rejected: a database of the last run to recognise deletions both ways. It can be added later.

## Tabs

One tab is one server with its own two panes and queue, as WinSCP has it. Ctrl+N with a connected tab opens the next tab,
Ctrl+Tab and Ctrl+Shift+Tab change, Ctrl+W closes. Transfers go on in tabs that are not shown, and the tab says so.
