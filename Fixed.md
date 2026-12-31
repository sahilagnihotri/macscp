# Fixed

## 2026-12-31 Windows version
- Folders: the Mac sources moved unchanged to `platform/osx`, the Windows version is in `platform/windows`, both use `shared/test-server` and `shared/test-vectors` (b1accba, e3e7485, d8b0a39).
- Core, .NET 11 with Tmds.Ssh 0.91.0 (40272ee, a1c10e7, a3abb6f, 55943c3, 7fed01a): password, key file and agent, host keys that fail closed, transfers with private part files and resume, queue with two sessions, saved sites with the secrets in Windows Credential Manager, ssh_config import. Moves delete an original only when it is still the file that was copied, in the folder that was listed (d54bbd2, 4149694, 5a384ce, 2e1a947, 3f9dc0a).
- App, WPF (28f3452, f364565, cc7974a, 438fee7, 35adf97, d1117c6): two panes, function keys, transfers, login, conflict and host key questions, properties, drops from Explorer. Deletes on this PC go to the Recycle Bin. Commands work on the folder that was listed, also when it was swapped for a link meanwhile.
- Installer (1edb1fc, 4cf4864, 5d48e7f): Inno Setup, per user, .NET included, signed with a self-signed certificate that is never put into a trust store. `scripts/test-installer.ps1` installs, runs the end to end test on the installed program, upgrades, removes, and with `-Falsify` must refuse 9 broken installers.
- Site list: an empty site, a key given twice and a very large version no longer break it (2a9c9d7).
- Review of the finished app, core half (8462ad8, c3263aa): a cancel at the end of an upload could leave the server without the file; local names that end with a dot or space acted on another file; a server that refuses times or rights, or a date outside 1970 to 2106, failed a finished upload; a read only or open target was noticed only after the download; long names failed; retries were counted over the whole transfer; an outage failed the whole queue; the overwrite question came again after a cut; "cancel" for all asked again; folders did not say what they left out; two running copies overwrote each other's site list.
- Kept on purpose: a file replaced on the server keeps its rights but not setuid, setgid and sticky. Overwriting a link replaces the link. SFTP v3 cannot rename over a file and the library lacks OpenSSH's extension, so there is a short moment without the file, which a cancel no longer interrupts but a lost connection can. The complete part file then stays on the server.
- Differences between the two versions that do no harm and stay: Windows fills in fields missing in `sites.json` and ignores the case of `auth`, the Mac calls both damaged; the Mac takes `22.0` as a whole number and reads a file with a key given twice, Windows calls both damaged; Windows sorts sites by the language of the system; only the Mac takes a lone CR or U+2028 as the end of a line in ssh_config; Windows trims a line feed after a host, the Mac refuses it; the time left is empty on the Mac and negative on Windows for a negative rest; warning texts of the import.
- Review of the finished app, window half: a click could take the wrong row (0b18129), a refresh with 20,000 selected files took up to 93 s (e8203ec), a late answer filled a disconnected pane (2041194), a disconnect did not end a connection that was being made (cd3fe36), paused transfers were left without a question (0b29c84), commands did nothing on the row with the cursor (051a317), screen readers heard nothing of errors and transfers (04f656f), a selected row could not be told apart with a contrast theme (30644ba), a transfer paused for a reason did not say why (91e6a96).
- Tabs, one server each (cde518f). Those in the background go on, a question brings its tab to the front, closing one with work left asks first.
- Edit files of the server in an editor of this PC, Visual Studio Code, Notepad or any other program (f7029df, 8b4cdc0). The first F4 asks which one, Shift+F4 asks again. Each save goes to the server, and a file that someone else changed meanwhile is not replaced without a question.
- Compare and synchronise folders (f7029df, 8b4cdc0). Nothing changes before the list was seen, and what changed since the comparison is left alone.
- Transfers check that the folder they write to is still the one on screen (69bc560).
- Every safety rule has a deliberate defect in `scripts/falsify.py` that the tests must notice.

## 2026-12-14 M3 site store, Keychain, ssh_config import
- SiteStore (actor): saved sites in one JSON file, owner only (0600), atomic writes, unique names per folder, validation (empty host, host starting with a dash, bad port, missing key path, bad folder), `Site.sftpConfig(secret:)` builds the SFTPKit settings. A damaged file is moved aside (kept, `recoveredFrom` set) instead of overwritten; a file from a newer format version is never overwritten.
- Secrets: `SecretStore` protocol with `KeychainSecretStore` (generic password, WhenUnlockedThisDeviceOnly) and an in-memory fake. Passwords and passphrases never reach the JSON file; removing a site or switching it to agent auth removes the saved secret.
- `SSHConfigImporter`: Host blocks, first value wins across matching blocks, `Host *` defaults, wildcard and negated patterns, several aliases per line, `Key=value` form, quotes, comments, `%h`, `IdentityFile none`. Match and Include are skipped with a warning; hostile values (HostName starting with a dash, bad port) are skipped.
- 24 tests (real Keychain tests use a throwaway service name and clean up). Falsified (each turned exactly its own test red): file mode 0644, secret kept on remove, duplicate names allowed, newer format ignored, host dash allowed, damaged file deleted instead of moved aside, agent switch keeping the secret, duplicate imports allowed, first-value-wins reversed. A first attempt at the last one changed the wrong thing and survived, then a correct mutation went red.
- Green in debug, release and x86_64 with all suites (58 TransferKit, 20 FileSystemKit, 50 SFTPKit, 24 SiteStore), 0 skipped.

## 2026-12-13 M2 file sources and transfer queue
- FileSystemKit: FileSource protocol with LocalSource and RemoteSource, PosixPath rules and a removal guard (never root, the user's home, a parent of home, or shallower than depth 2). Falsified with the guard off: a recorder showed `/`, `/Users` and `/tmp` would have been removed, and nothing real was.
- TransferKit: job state machine, speed meter, conflict naming ("name (2).ext"), SessionProvider, TransferQueue actor with a worker pool (one session per worker), pause, resume, cancel, retry, conflict policy with apply to all, recursive folders (symlinks and special files are listed as skipped, never followed), automatic retry of network errors only.
- Bugs found by the queue tests and fixed: the transition table refused running to queued, so an auto retry left the job stuck running; stale progress from an earlier attempt could land on the next one (progress is now tagged with the attempt); a local source stamped 12:00:00.7 never resumed against a remote part file stamped 12:00:00 (resume compares whole seconds now).
- Remote names with a newline or CR are hidden (found by the security review, red first).
- Falsified: resume forced true (both changed-source tests red), resume forced false (both resume tests red), one extra worker (both concurrency tests red).
- Later the same day: three more mutations falsified (symlink skip in folder expansion, apply to all, the attempt guard on progress). The attempt guard SURVIVED at first, so a direct test was added (applyProgress is now internal for it) and seen red without the guard, green with it. Added tests for a symlink selected as a folder (falsified), setPolicy and waitUntilIdle.
- TransferKit line coverage measured: 98.76%.
- Result: 58 TransferKit, 20 FileSystemKit and 50 SFTPKit tests; green in debug, release and x86_64, 0 skipped.

## 2026-12-13 M1 gaps closed
- ssh-agent auth (M1.2b): tests start a private `ssh-agent -D -a <tmp sock>`, add the test key and connect with `.agent`. Also covered: agent with no keys, agent holding only a key the server does not know, unreachable agent socket. Falsified: inverting the success check turns the connect and unauthorised-key tests red, dropping the attempt counter turns the unauthorised-key test red.
- Connect paths: IPv6 loopback (asserts the socket really is AF_INET6), fall back to the next address when `localhost` resolves to `::1` first, DNS failure, connect timeout against TEST-NET-1 (asserts it ends near the configured limit), silent server fails the handshake within the operation timeout. Each falsified: forcing IPv4 only, stopping after the first address, a 10x poll timeout and a fixed 8 s operation timeout each turn exactly the matching test red.
- Uploading a directory is refused and leaves no remote part file (without the guard it left one behind). Falsified.
- Removed the unused `dropConnectionForTesting` hook (dead code, the test uses `socketDescriptor`).
- Line coverage of SFTPKit measured: 96.57% (was 92.39%); the rest is tracked as M1-cov-rest.
- M0.3-x86: `scripts/deps/build-deps.sh` builds OpenSSL and libssh2 per architecture (`Vendor/prefix-arm64`, `Vendor/prefix-x86_64`) and lipos them into the universal `Vendor/prefix/lib`. `scripts/test-x86.sh` runs all test bundles built for x86_64 under Rosetta; `scripts/test.sh` runs it after the debug and release passes. Result: 50 of 50 SFTPKit tests pass in debug, release and x86_64, 0 skipped.
- Tests honour `MACSCP_TEST_TMP` for scratch files, because xctest resets TMPDIR to a path the sandbox does not allow.

## 2026-12-12 M1 SFTPKit
- SFTPSession actor on its own serial queue: password, key file with passphrase and agent auth, known_hosts verification, listing, stat, mkdir, rmdir, remove, rename, chmod, symlink, readlink, touch, recursive delete, upload and download with progress, cancel, resume, timestamps and part files.
- Host key bug found by a test and fixed: a changed key of a different type than the recorded one was treated as a new host. Key types now come from libssh2's own entries, and any recorded entry for the host (including unparseable types such as DSS) turns a mismatch into a hard hostKeyChanged. Each changed-key test fails with the lookup disabled.
- Upload and download resume tests falsified: with resume disabled, the "starts at part size" assertion fails.
- Directory entry names that contain a slash, dot-dot or NUL from the server are rejected.
- M0.2 to M0.4: package skeleton, vendored libssh2 and OpenSSL offline static build, CSSH target, SFTP test container script.

## 2026-12-12
- M0.2 package skeleton builds, tests green debug+release.
- M0.3 vendored libssh2 1.11.1 + OpenSSL 3.5.10 static build (scripts/deps/build-deps.sh), CSSH target, libssh2ListsHomeOverSFTP test: password auth + SFTP opendir against the container, green debug and release, red with server stopped.
- M0.4 scripts/test/sftp-server.sh verified with a real sftp client (key login, upload, ls).
