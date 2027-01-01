# MacSCP for Windows

A native SFTP client with two panes: this PC on the left, one server on the right, the transfers below. Each further
server gets a tab of its own. The layout and the keys follow WinSCP Commander. Written in C# with .NET 11 and WPF. Pre-alpha.

## What it can do

- Log in with a password, a private key file (OpenSSH format) or the keys in the Windows SSH agent.
- Log in on servers that ask for more, such as a one time code. The app shows the question of the server, and saves no answer.
  What a server says without asking, such as the address of a page where you have to log in, is shown while it waits. Copy the address yourself: it is no link, because the server wrote it.
  One answer is enough for the list and the transfers, until the connection breaks.
  A server that allows one session for each login asks once more for the transfers, and once more when you drag files to another program while a transfer runs.
- Save sites in folders, and import them from an OpenSSH config file.
- Open several servers at once, one in each tab.
- Edit files of the server in an editor of your choice, such as Visual Studio Code or Notepad.
- Compare two folders, and synchronise them with everything below.
- Copy and move files and folders both ways. Two transfers run at a time for each server. They can be paused, continued and
  cancelled, and a broken connection is tried again twice.
- Continue an interrupted transfer. The bytes collect in a file ending in `.macscp-part`, which gets the real name only
  when everything has arrived. Transfers that were not finished when the app ended are in the list again after the next
  login to the same server and user. They are paused until you continue them. What you have not gone on with for 30 days,
  and everything after the first 50,000, is left out, and the app says so. The part files stay.
  Older versions of the app gave part files other names. When one of those lies beside a file that has arrived, the list of
  transfers names it. It is never deleted for you, because nobody can prove whose it is.
- Ask when a file exists: replace, keep both, skip or cancel, for one file or for the rest of the transfer.
  An answer for the rest that was given about a file does not count for links. The first link asks again, and that answer counts for the other links.
  "Replace" for a link removes only the link, never what it leads to.
- Create, rename and delete, and change the rights of files on the server.
- Mark every download as coming from the internet, as a browser does, so that Windows checks a program before it runs.
  Files dragged to Explorer are marked too. Another program that takes dragged files decides that itself.
- Drag files between the panes, and to and from Explorer on either side. Explorer fetches files of the server itself and shows its own window with progress and Cancel.
- Move files to another folder on the same side, make empty files, select by name, count the size of folders, and change the rights of everything in a folder.
- Bookmarks for folders, kept for each server.
- Follow the light, dark or high contrast setting of Windows.

What it does to be safe:

- A new server is trusted only after you have seen its fingerprint. A server whose key has changed is refused.
- Files deleted on this PC go to the Recycle Bin. A server has none, so there a delete is final. The app always asks first.
- Deleting a whole folder is refused for your home folder, what lies above it, and most folders at the top of a drive or a server.
  At the top, a folder can go only when nothing of a system is there: on a built-in disk that Windows does not start from, or on a server that shows you only your own folder. The question then shows the full path.
- A name on the server that is not valid UTF-8 is shown, but nothing is done with it, because it could reach another file. The message says so.
- Links are not followed when a folder is copied. They are listed as skipped.
- A link that you pick yourself is copied as what it leads to: the file, or the folder with its contents. The copy has the name of the link.
  It is refused, with the reason in the list, when the link leads nowhere or to a folder that contains it. A link is never moved, because that would delete what it leads to.
- When a folder is copied to where a link is, the app asks. "Replace" removes the link and makes a folder. Nothing is ever written through the link.
- A server file whose name Windows cannot hold, such as `a:b` or `CON`, is refused with the reason and never renamed silently.
- Synchronising changes nothing before you have seen the list of what would happen.

## Tabs

One tab is one server, with its own two panes and its own transfers. Ctrl+N asks for the next server and opens it in a new
tab, or in the current tab when that has no server yet. The row of tabs shows only when there is more than one.

- Transfers go on in tabs you do not see. The tab says how many are to go, or how many failed.
- Ctrl+W, the cross or a click with the middle button closes a tab. The last tab stays and only disconnects.
- When transfers are unfinished or files are open in an editor, the app asks before it closes a tab, disconnects or quits.

Tabs are not opened again at the next start.

## Edit a file of the server

Press F4 on the file. The first time, the app asks which editor to use. It lists those it finds of Visual Studio Code
(also Insiders), Notepad++, Sublime Text and Notepad, and "Choose a program..." takes any other `.exe`. With "Always use this
editor" ticked, F4 no longer asks. Shift+F4 asks again, for one file or, with the box ticked, for good.

The file is downloaded and the copy opens in the editor. **Each save goes to the server by itself**, a second or two later, as
a normal upload in the list of transfers. Above that list is a line for each open file, which says whether the last save
arrived:

- **Save again** appears when a save did not arrive, and sends the copy once more. The next save in the editor does so too.
  This also holds when the connection was gone.
- **Show editor** opens the copy in the editor again. F4 on the same file does the same.
- **Stop editing** ends it. The copy is deleted when the server has it, so save and close the file in the editor first. What
  you save there later does not reach the server any more.

**When someone else changed the file** since you opened or last saved it, your save does not simply replace it. The app asks:
replace, keep both (yours arrives under another name), skip or cancel. After skip or cancel your changes are only in the
copy. A change is noticed by size and time. One within the same second that keeps the size is not.

**The copies** are in `%LOCALAPPDATA%\MacSCP\edit`, each in a folder of its own. When you stop editing, disconnect, close the
tab or quit, a copy the server has is deleted, so close the file in the editor first. A copy stays when the server does not
have your last changes, and the app tells you where it is before you leave. It also stays when it is still in use, or when
the app ends unexpectedly.

**The next start looks at the copies that stayed.** It quietly deletes those that are exactly what the server got. The others
it shows once, before the login: open the folder, delete the copy (it goes to the Recycle Bin), or keep it. Copies above 64 MB,
copies of older versions and copies with another file beside them always count as changed.

**After the login** to the same server, port and user the app shows the copies from there once more, also those you kept at the
start. "Send" puts a copy back where it came from. When the file there has changed since you opened it, you are asked as above.
A copy that arrived is deleted. Nothing is sent by itself. What you keep now stays until you delete it yourself. Copies of very
old versions, for which the app does not know the server, are not offered.

Good to know:

- F4 on this PC opens the file itself, not a copy.
- For a link, the file it leads to is edited and the link stays.
- Above 20 MB the app asks first, because each save sends the whole file.
- The file is only ever handed to the editor and never run. The copy is marked as coming from the internet, so some programs
  ask before they trust it.
- A save puts a new file in the place of the old one. It keeps the rights, and the owner and group where the server allows
  that. Usually only root may give a file to another owner. The list of transfers says when something was not kept.

## Compare and synchronise folders

**Compare** (Shift+F2) selects in both panes what the other side does not have or has differently. It changes nothing. It looks
only at the names on screen, and at folders only by name. F5 then copies the selected ones of the active pane.

**Synchronise** (Ctrl+S) works on the two folders on screen:

1. Choose the direction: bring the server up to date, bring this PC up to date, or copy what is newer both ways. Choose
   also whether to include subfolders.
2. **Compare** reads both sides and lists each difference, what would happen and why. Nothing has changed yet.
3. Tick what you want. Space changes the selected lines.
4. **Synchronise** does what is ticked. The copies go to the list of transfers.

Files are the same when they have the same size and their times differ by two seconds at most. The content is not read.

| Difference | What the list offers |
|---|---|
| Only on the side that is copied from | Copy it, ticked. A folder is one line and goes with everything in it |
| Newer on the side that is copied from | Copy it, ticked |
| Older there, or the same time and another size | Copy it, not ticked, because it could replace the better file |
| Both ways, the same time and another size | Nothing. Decide yourself |
| Links, special files, names that differ only in upper and lower case, a file against a folder | Nothing |
| Names Windows cannot hold, when copying to this PC | Nothing |

**What it can delete.** Nothing, unless you tick "Delete what the other side does not have". Then what exists only on the side
that is brought up to date is listed for deletion too, and ticked. A folder is one line and goes with everything in it. The
app asks once more before it deletes. On this PC things go to the Recycle Bin, on the server they are gone for good. Both ways
never deletes, because a new file cannot be told from one that was deleted on the other side.

When something changed after the list was made, a copy asks before it replaces the file. A file that changed is not deleted,
and neither is anything that exists on both sides by then.

Good to know:

- Names that start with a dot are included, even when the panes hide them.
- When the server is brought up to date with deleting on, a name Windows cannot hold is listed for deletion but not ticked,
  because this PC could never have it.
- A folder that cannot be read is listed and left alone. Unfinished `.macscp-part` files are left out.
- A server that does not keep the time of an upload makes files look newer there the next time.

## Keys

| Key | Does |
|---|---|
| Tab | Other pane |
| Enter | Open the folder. On a file: copy it to the other side |
| Backspace, Alt+Up | Parent folder |
| Ctrl+\\ | Root folder |
| Ctrl+H | Home folder |
| Alt+Left, Alt+Right | Back, forward |
| Ctrl+L | Type a path. Enter goes there, Esc returns to the list |
| Ctrl+B | Bookmarks: go to a folder you remembered, or remember this one |
| Ins | Mark the row and go to the next |
| Ctrl+A | Select all |
| Num +, Num -, or Ctrl+Plus, Ctrl+Minus | Select or deselect by name, for example `*.log; *.txt`. `old*/` with a slash means folders |
| Num *, or Ctrl+I | Invert the selection |
| F2 | Rename |
| Shift+F2 | Compare the two folders on screen |
| F4 | Edit in your editor |
| Shift+F4 | Edit, and choose the editor |
| F5 | Copy to the other pane |
| F6 | Move to the other pane |
| Shift+F6 | Move to another folder on the same side. Never replaces a file |
| F7 | New folder |
| Shift+F7 | New empty file |
| F8, Del | Delete |
| F9, Alt+Enter | Properties and rights |
| F10 | Quit |
| Ctrl+R | Refresh |
| Ctrl+Alt+H | Show or hide names that start with a dot, and files that Windows marks as hidden |
| Ctrl+F3 to Ctrl+F7 | Sort by name, extension, date, size, rights. Again: the other way round |
| Ctrl+S | Synchronise the two folders |
| Ctrl+N | New session. When one is open, the next server gets its own tab |
| Ctrl+Tab, Ctrl+Shift+Tab | Next tab, previous tab |
| Ctrl+W | Close the tab. The last one only disconnects |
| Ctrl+Shift+D | Disconnect |
| Esc | Stop connecting |
| Ctrl+Q | Go to the transfers. There Del cancels the selected ones, and Tab returns to the files |

F5, F6, F8 and F9 act on the selected rows, or on the row with the cursor when none is selected.

While you type in a text box, these keys belong to the text box.

## Where things are kept

| What | Where |
|---|---|
| Sites | `%APPDATA%\MacSCP\sites.json`, the same format as on the Mac. It never holds a password |
| Window position, last folder on this PC, hidden files on or off, your editor | `%APPDATA%\MacSCP\state.json` |
| Bookmarks | `%APPDATA%\MacSCP\bookmarks.json` |
| Transfers that are not finished: server, user and paths, no password | `%APPDATA%\MacSCP\transfers` |
| Copies of files that are open in an editor | `%LOCALAPPDATA%\MacSCP\edit` |
| Passwords and passphrases you chose to save | Windows Credential Manager, as `MacSCP/<site id>` |
| Keys of known servers | `%USERPROFILE%\.ssh\known_hosts`, shared with `ssh`. `%ProgramData%\ssh\ssh_known_hosts` is read too, never written |

A damaged `sites.json` is moved aside as `sites.corrupt-<number>.json`. One from a newer version is left as it is, and
sites cannot be changed then.

Two switches:

- `MacSCP.exe --profile FOLDER` keeps sites, settings, transfers, known servers and the copies for the editor in that folder, and
  passwords under a name of their own in Credential Manager. Good for trying things out.
- `MacSCP.exe --dark` shows the dark colours whatever Windows is set to.

## Installer

`MacSCP-<version>-setup.exe` installs for one user into `%LOCALAPPDATA%\Programs\MacSCP`, without administrator rights and
with .NET included. Uninstalling keeps your sites, settings and saved passwords. An upgrade during a transfer does not cut it off:
MacSCP asks you first.

`MacSCP-<version>-setup-arm64.exe` is the same for PCs with an ARM processor and Windows 11. **It was never run on such a PC**,
because there was none: checked is only that all its files are for that processor and that it refuses on any other PC. If it
gives trouble, take the usual setup, which Windows 11 on ARM should run too, more slowly. That was not tried either.

It is signed with a self-signed certificate, so Windows does not know the publisher and SmartScreen can warn about a
downloaded copy. Choose "More info" and then "Run anyway", after comparing the file with `SHA256SUMS.txt`. The installer
adds no certificate to Windows.

```powershell
scripts/installer.ps1        # builds and signs both setups in artifacts/installer
scripts/test-installer.ps1   # installs the usual one into a temporary folder, tests it there, upgrades it and removes it
scripts/check-editors.ps1    # saves in the real VS Code of this PC and checks that the file reaches the server
scripts/check-large-drag.ps1 # drags a file of 4.3 GB from the window to another program and compares all of it (minutes)
```

What it does in detail, and what the signature is worth: [installer/README.md](installer/README.md).

## What it does not do yet

- Recognise files that were deleted on one side when synchronising both ways. They are copied back.
- Synchronise by itself when something changes.
- Continue or list a copy that Explorer makes of server files. It is not in the list of transfers, paths over 259 characters do not go
  that way (Windows has no room for more in a drag, so the app counts them and you copy such a folder to the other pane),
  and closing the app or disconnecting ends such a copy, after a question.
- Show what a server says without a question when the transfers have to log in again by themselves. At your own login it is shown.
- Drag a link from the server to Explorer. F5 copies what it leads to.
- `Include` and `Match` in an OpenSSH config. They are skipped with a warning.
- PuTTY keys (`.ppk`). Convert them with PuTTYgen first.
- Notice a change on the server that happens within the same second and keeps the size, when a transfer is continued.
- Automatic updates.

Not planned for the first version: FTP and other protocols, a text editor of its own, a terminal, scripting.

How the code is put together, its files and classes, and how to change and release it is in
[ARCHITECTURE.md](ARCHITECTURE.md). Open work is in [TODO.md](../../TODO.md), the reasons behind the design in the
[design document](../../docs/superpowers/specs/2026-12-31-windows-version-design.md) and the one for
[editing, synchronising and tabs](../../docs/superpowers/specs/2026-12-31-windows-edit-sync-tabs-design.md).

## Build and run

Needs the .NET SDK 11. In this folder:

```powershell
dotnet run --project src/MacSCP.App -- --profile C:\Temp\macscp
```

| Folder | What |
|---|---|
| `src/MacSCP.Core` | Everything without a window: SFTP, files, transfers, sites |
| `src/MacSCP.App` | The app: `Models` hold the behaviour, `Views` the windows |
| `tests` | One test program for each of the two |

## Test

Needs also PowerShell 7, Git for Windows and Docker. The tests talk to a disposable SFTP server in a container on
127.0.0.1, port 2222, which the script starts when it is not up.

```powershell
scripts/test.ps1                        # build and run everything
scripts/test.ps1 -Release               # the same with the optimised build
scripts/test.ps1 -Coverage              # also writes artifacts/coverage-<test program>.xml
scripts/test.ps1 -Filter "*Transfer*"   # only the classes that match
```

A skipped test counts as a failure.

`python scripts/falsify.py` checks the tests themselves. It puts one deliberate defect at a time into a copy of the
sources below `artifacts/falsify` and reports whether a test notices. Give it part of a defect's name to run only that one.
The container must be up.

**The app tests open real windows, but you do not see them.** The test program starts itself again on a second, invisible
Windows desktop. So its windows cannot take the focus while you work, and what you type cannot reach them. Variables:

| Variable | Effect |
|---|---|
| `MACSCP_VISIBLE=1` | Stay on the normal desktop |
| `MACSCP_PICTURES=FOLDER` | The end to end test saves pictures of the windows there |
| `MACSCP_EXE=PATH` | The end to end test uses this build, for example the installed one |

`VectorTests` reads the cases in [shared/test-vectors](../../shared/test-vectors/README.md), which the Mac version reads
too, so that both give the same answers.
