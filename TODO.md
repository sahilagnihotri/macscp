# TODO

Last Updated: 2026-12-31. Live version: none (pre-alpha).

Paths in older entries are from before the folder split: read `Sources/`, `Tests/`, `Vendor/` and `scripts/` as `platform/osx/...`, and `scripts/test/` as `shared/test-server/`.

## 2026-12-31 Windows version
Design: docs/superpowers/specs/2026-12-31-windows-version-design.md. Plan: documentation/plans/2026-12-31-windows-version.md.
- [ ] W1-mac-verify DEFER(W1-mac-verify): the Mac files were moved to platform/osx on a Windows PC. Checked in a Linux container: manifest resolves, all 45 Swift files parse, test key path resolves, scripts pass a syntax check. NOT run: the Mac build and test suite. Run `platform/osx/scripts/test.sh` on the Mac.
- [ ] W-mac-apply-all DEFER(W-mac-apply-all): on the Mac, "apply to all" in a conflict lasts for the whole queue, so it also answers later, unrelated transfers (platform/osx/Sources/TransferKit/TransferQueue.swift:274). Fixed on Windows. Needs a Mac to test.
- [ ] W-mac-parity DEFER(W-mac-parity): differences found by running both versions, to fix on the Mac: quotes stay in ssh_config values, a port that is no number silently becomes 22 (SSHConfigImporter.swift:61, 90), host and user name rules are looser (Site.swift:50 to 57), names that begin with a combining character confuse PosixPath.swift:13 and 21. Harmless differences are listed in Fixed.md. The Swift vector tests must also be run on a Mac.
- [ ] W-mac-part-mode DEFER(W-mac-part-mode): the Mac continues a part file on the server that other users can read or write (platform/osx/Sources/SFTPKit/SFTPSession+Transfer.swift:131, 153), so a planted one can expose the upload. Windows refuses it: check mode & 077 before opening and on the open handle. Older code, found by an automated review on 2026-12-31. Needs a Mac to test.
- [ ] W-target-swap DEFER(W-target-swap): an upload does not check that the folder on the server is still the one the pane showed. Whoever can write next to it can swap it for a link and so choose where the file lands. SFTP v3 cannot prevent that during the upload either, so a check at the start would only shorten the window. The source side is checked.
- [ ] W-mac-review DEFER(W-mac-review): the review of the Windows app read the Mac core too and found the same faults there, fixed on Windows only: a folder transfer does not say that it left out names with a line break, two running copies overwrite each other's site list, a server that refuses times or rights makes a finished upload fail, retries are counted over the whole transfer and not since the last progress. A file dated before 1970 would even end the app: SFTPSession+Transfer.swift:191 converts a negative number to UInt. Read in the code, not run. Needs a Mac to test.
- [ ] M-edit-sync-tabs DEFER(M-edit-sync-tabs): the Mac has no window yet, and its first design left out editing and synchronising. The user wants both versions alike, so its UI (plan M4) needs tabs, editing in a local editor and compare and synchronise too, as in docs/superpowers/specs/2026-12-31-windows-edit-sync-tabs-design.md. Needs a Mac.
- [ ] W-picked-links DEFER(W-picked-links): a link that is picked by itself is skipped (its target is not copied), and uploading a folder onto a link to a folder says it already exists. Same on the Mac.
- [ ] W-bad-utf8 DEFER(W-bad-utf8): names on the server that are not UTF-8 are shown but cannot be downloaded, renamed or deleted, and a folder with one cannot be deleted. Same on the Mac.
- [ ] W-delete-near-root DEFER(W-delete-near-root): folders directly below the root of a drive or server cannot be deleted. The guard is on purpose, but it also hits servers whose root is the user's own folder (chroot), and the message does not say why. Same on the Mac.
- [ ] W-queue-speed DEFER(W-queue-speed): the work per transfer grows with the length of the queue. Measured: 20,000 transfers cost 7.3 s in total beside the copying. Look up entries by id and keep the finished ones apart.
- [ ] W-link-target DEFER(W-link-target): overwriting a link on the server replaces the link with a file. Writing to its target would let whoever made the link choose the file, so this stays, but the question should say it.
- [ ] W-missing DEFER(W-missing): what a WinSCP user will miss, most wanted first: the size of a folder, rights for a whole tree, select by pattern, new empty file, cancel while connecting, bookmarks, the Hidden attribute of files on the PC counts (now only a name that begins with a dot is hidden), drops from Explorer onto the pane of the PC, `[::1]:2222` as an address, a warning that ProxyJump in an imported ssh config is not used.
- [ ] W-tabs: tabs, one server each. In progress. Design: docs/superpowers/specs/2026-12-31-windows-edit-sync-tabs-design.md. DEFER(W-tabs)
- [ ] W-edit: edit files of the server in Visual Studio Code or another editor of this PC. In progress, same design.
- [ ] W-sync: compare and synchronise folders. In progress, same design.
- [ ] W-drag-out DEFER(W-drag-out): files of the server cannot be dragged to Explorer. Needs a virtual file data object.
- [ ] W-remote-move DEFER(W-remote-move): files cannot be moved to another folder on the server (Shift+F6 in WinSCP). Rename refuses a slash, so it only changes the name.
- [ ] W-otp DEFER(W-otp): servers that ask for a one time code (keyboard interactive with more than a password) cannot be used.
- [ ] W-queue-kept DEFER(W-queue-kept): the queue is not kept between runs. Part files stay and are continued when the same transfer is started again.
- [ ] W-part-orphans DEFER(W-part-orphans): when the source changed, its old part file is not used and not removed.
- [ ] W-motw DEFER(W-motw): downloads do not get the mark of the web, so SmartScreen does not check programs that were downloaded over SFTP.
- [ ] W-arm64 DEFER(W-arm64): only x64 is built. It should run emulated on ARM PCs, which is not tested.
- [ ] W-upgrade-busy DEFER(W-upgrade-busy): not tried: an upgrade while a transfer runs. The app then asks whether to stop the transfer. The installer never ends it by force.
- [ ] W-installer-seen DEFER(W-installer-seen): only the silent installation was tested. Not seen yet: the wizard, the desktop icon, the SmartScreen warning on a downloaded copy, Windows 10, `installer.ps1 -Timestamp`.
- [ ] W-inno-licence DEFER(W-inno-licence): Inno Setup asks for a paid licence when it is used commercially (https://jrsoftware.org/isorder.php). Decide before MacSCP is used or sold commercially.
- [ ] W-recheck-test DEFER(W-recheck-test): the second check of a picked folder after its list was read (TransferRunner.cs) has no test, because the swap cannot be timed reliably.

## 2026-12-12 Project start
Design approved (docs/superpowers/specs/2026-12-12-macscp-design.md). Plan: documentation/plans/2026-12-12-macscp-v1.md.

## Security follow-ups
- [ ] S0 sandbox: scripts must NOT be in sandbox.excludedCommands (agent-writable). User to remove `scripts/build.sh`, `scripts/test.sh`, `scripts/test/sftp-server.sh` from .claude/settings.json. (from automated review, 2026-12-12)
- [ ] S1 DEFER(M0.3-provenance): vendored OpenSSL archive is a repack (trimmed for size), so its checksum does not prove it matches upstream. Add `scripts/deps/revendor.sh` that re-downloads upstream openssl-3.5.10.tar.gz, checks it against the published sha256 (809c73022dfbda5dc7c6c6908cb838d59cbbace61c02f4e6b5cbf0b3c456ca03), applies the documented trim, and confirms the result matches the committed file's per-file hashes. Alternative: vendor the untouched tarball via Git LFS.
- [ ] S2 DEFER(M0.3-gpg): verify libssh2-1.11.1.tar.gz against its .asc with the maintainer's key (needs gpg outside the sandbox) and record the hash from the upstream announcement, not first fetch.
- [ ] S3 CI job that re-downloads both upstream archives and confirms they match the vendored bytes.

## P0
- [ ] M2-integrity DEFER(M2-resume-integrity): a kept part file is continued when the source mtime (whole seconds) is not newer than the part file's. A change inside the same second as the last write, or a clock that is behind, is not detected. A content checksum of the already transferred prefix would close it.
- [ ] M4-hidden-names DEFER(M4-hidden-names): LocalSource and RemoteSource hide entries whose names contain control characters (newline, CR, NUL). The UI should show an "n entries hidden" notice so they are not silently invisible.
- [ ] M2-cov-rest DEFER(M2-cov-rest): TransferKit line coverage is 98.76% (measured; 96.45% before the API and progress tests). The one line never run is TransferQueue.swift 322, a failure that arrives together with a pause or cancel request. Needs a fault-injecting provider; do it with the M5 fake server.
- [ ] M1-cov-rest DEFER(M1-cov-rest): SFTPKit line coverage is 96.57% (18 uncovered lines, all defensive error branches): libssh2 session or sftp init failure (SFTPSession.swift 35, 54), server sends no host key or hashing fails (95, 99), agent identity listing fails (163), local part file replaced or changed while resuming (Transfer 33, 34, 40, 155), remote open or read failure mid transfer (73, 92), local write failure such as disk full (101), directory listing failures and a hostile server entry name (Files 93, 121, 138, 148, 172), and the delete race guard (188). Reaching them needs fault injection or a fake SFTP server that misbehaves on purpose. Build that fake server in M5 and cover these.
- [ ] M0.3-x86-deprec DEFER(M0.3-x86-deprec): the macOS 27 SDK warns that x86_64 is deprecated. Universal builds work and the x86_64 slice passes 50 of 50 tests under Rosetta (scripts/test-x86.sh), but Xcode 27's own toolchain is arm64 only, so x86_64 tests need Rosetta and the universal xctest. Revisit whether to keep shipping an Intel slice before M5.
- [ ] M1-rmrf-race DEFER(M1-rmrf-race): removeRecursive re-checks the path after listing, but SFTP v3 cannot close the lstat/opendir race. Not safe on directories other users can write to. The UI should warn.
- [ ] M1-part-race DEFER(M1-part-race): resuming a remote upload re-checks the part file on the open handle (regular, expected size) but SFTP v3 cannot refuse a symlink at open time, so a swap between lstat and open is narrowed, not closed. Fresh uploads are safe (unlink then create exclusively). Local side is fully safe (O_NOFOLLOW, O_EXCL, owner check, single link, device and inode compared on the opened descriptor). REMOTE HARD LINKS cannot be detected at all: SFTP v3 reports no link count or inode, and a hard link to a file the account owns passes a uid check. The only complete fix is to never resume remote uploads. Decision for the user: keep remote resume (default today) or make it opt-in per site.
- [ ] S0 still open: your settings still list scripts/build.sh, scripts/test.sh, scripts/test/sftp-server.sh in sandbox.excludedCommands (agent-writable scripts). Remove them from .claude/settings.json.
- [ ] T1 Tooling: scripts/test.sh runs inside the sandbox. Run `swift test --disable-sandbox` bare (never chained with another command or a pipe, or the sandbox exclusion no longer matches), and `docker start macscp-test-sftp` if the server is down.
- [ ] M3-include DEFER(M3-include): the ssh_config importer skips `Include` lines (with a warning) and `Match` blocks. Add Include support (relative to ~/.ssh, globs) if users need it.
- [ ] M3-keychain-signed DEFER(M3-keychain-signed): KeychainSecretStore uses the login keychain (unsigned test runs work). Before release (M5) check the signed, hardened build: access prompts, and whether the data protection keychain with an entitlement is wanted.
- [ ] M3-ui: the UI must call SiteStore (login window, import button, "recovered from a damaged sites file" notice via `recoveredFrom`, newerFormat error). Part of M4.4.
- [ ] M4 UI (panes, login window, queue, shortcuts)
- [ ] M5 Tests, security review, notarised DMG

## Open questions
- Does the user need anything beyond browse and transfer in v1 (sync, terminal)? Assumed no.
