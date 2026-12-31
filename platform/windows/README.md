# MacSCP for Windows

A native SFTP client with two panes: this PC on the left, one server on the right, the transfers below. The layout and
the keys follow WinSCP Commander. Written in C# with .NET 11 and WPF. Pre-alpha.

## What it can do

- Log in with a password, a private key file (OpenSSH format) or the keys in the Windows SSH agent.
- Save sites in folders, and import them from an OpenSSH config file.
- Copy and move files and folders both ways. Two transfers run at a time. They can be paused, continued and
  cancelled, and a broken connection is tried again twice.
- Continue an interrupted transfer. The bytes collect in a file ending in `.macscp-part`, which gets the real name only
  when everything has arrived.
- Ask when a file exists: replace, keep both, skip or cancel, for one file or for the rest of the transfer.
- Create, rename and delete, and change the rights of files on the server.
- Drag files between the panes, from Explorer to the server, and from the PC pane to Explorer.
- Follow the light, dark or high contrast setting of Windows.

What it does to be safe:

- A new server is trusted only after you have seen its fingerprint. A server whose key has changed is refused.
- Files deleted on this PC go to the Recycle Bin. A server has none, so there a delete is final. The app always asks first.
- Deleting a whole folder is refused for top level folders, your home folder and what lies above it.
- Links are not followed when a folder is copied. They are listed as skipped.
- A server file whose name Windows cannot hold, such as `a:b` or `CON`, is refused with the reason and never renamed silently.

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
| Ins | Mark the row and go to the next |
| Ctrl+A | Select all |
| F2 | Rename |
| F5 | Copy to the other pane |
| F6 | Move to the other pane |
| F7 | New folder |
| F8, Del | Delete |
| F9, Alt+Enter | Properties and rights |
| F10 | Quit |
| Ctrl+R | Refresh |
| Ctrl+Alt+H | Show or hide names that start with a dot |
| Ctrl+F3 to Ctrl+F7 | Sort by name, extension, date, size, rights. Again: the other way round |
| Ctrl+N | New session. When one is open, the next server gets its own window |
| Ctrl+Shift+D | Disconnect |
| Ctrl+Q | Go to the transfers. There Del cancels the selected ones, and Tab returns to the files |

While you type in a text box, these keys belong to the text box.

## Where things are kept

| What | Where |
|---|---|
| Sites | `%APPDATA%\MacSCP\sites.json`, the same format as on the Mac. It never holds a password |
| Window position, last folder on this PC, hidden files on or off | `%APPDATA%\MacSCP\state.json` |
| Passwords and passphrases you chose to save | Windows Credential Manager, as `MacSCP/<site id>` |
| Keys of known servers | `%USERPROFILE%\.ssh\known_hosts`, shared with `ssh`. `%ProgramData%\ssh\ssh_known_hosts` is read too, never written |

A damaged `sites.json` is moved aside as `sites.corrupt-<number>.json`. One from a newer version is left as it is, and
sites cannot be changed then.

Two switches:

- `MacSCP.exe --profile FOLDER` keeps sites, settings and known servers in that folder, and passwords under a name of
  their own in Credential Manager. Good for trying things out.
- `MacSCP.exe --dark` shows the dark colours whatever Windows is set to.

## Installer

`MacSCP-<version>-setup.exe` installs for one user into `%LOCALAPPDATA%\Programs\MacSCP`, without administrator rights and
with .NET included. Uninstalling keeps your sites, settings and saved passwords.

It is signed with a self-signed certificate, so Windows does not know the publisher and SmartScreen can warn about a
downloaded copy. Choose "More info" and then "Run anyway", after comparing the file with `SHA256SUMS.txt`. The installer
adds no certificate to Windows.

```powershell
scripts/installer.ps1        # builds and signs artifacts/installer/MacSCP-<version>-setup.exe
scripts/test-installer.ps1   # installs it into a temporary folder, tests it there, upgrades it and removes it
```

What it does in detail, and what the signature is worth: [installer/README.md](installer/README.md).

## What it does not do yet

- Several servers in one window. Each gets its own window.
- Drag files from the server to Explorer.
- Move files to another folder on the same server. Rename only changes the name.
- Servers that ask for a one time code.
- `Include` and `Match` in an OpenSSH config. They are skipped with a warning.
- PuTTY keys (`.ppk`). Convert them with PuTTYgen first.
- Notice a change on the server that happens within the same second and keeps the size, when a transfer is continued.
- ARM64 builds and automatic updates.

Not planned for the first version: FTP and other protocols, synchronising folders, a text editor, a terminal, scripting.

Open work is in [TODO.md](../../TODO.md), the reasons behind the design in the
[design document](../../docs/superpowers/specs/2026-12-31-windows-version-design.md).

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
