# TODO

Last Updated: 2026-12-12. Live version: none (pre-alpha).

## 2026-12-12 Project start
Design approved (docs/superpowers/specs/2026-12-12-macscp-design.md). Plan: documentation/plans/2026-12-12-macscp-v1.md.

## Security follow-ups
- [ ] S0 sandbox: scripts must NOT be in sandbox.excludedCommands (agent-writable). User to remove `scripts/build.sh`, `scripts/test.sh`, `scripts/test/sftp-server.sh` from .claude/settings.json. (from automated review, 2026-12-12)
- [ ] S1 DEFER(M0.3-provenance): vendored OpenSSL archive is a repack (trimmed for size), so its checksum does not prove it matches upstream. Add `scripts/deps/revendor.sh` that re-downloads upstream openssl-3.5.10.tar.gz, checks it against the published sha256 (809c73022dfbda5dc7c6c6908cb838d59cbbace61c02f4e6b5cbf0b3c456ca03), applies the documented trim, and confirms the result matches the committed file's per-file hashes. Alternative: vendor the untouched tarball via Git LFS.
- [ ] S2 DEFER(M0.3-gpg): verify libssh2-1.11.1.tar.gz against its .asc with the maintainer's key (needs gpg outside the sandbox) and record the hash from the upstream announcement, not first fetch.
- [ ] S3 CI job that re-downloads both upstream archives and confirms they match the vendored bytes.

## P0
- [ ] M2 FileSource protocol, transfer queue and worker pool (next). M1 SFTPKit is done: 36 tests green in debug and release, 0 skipped (see Fixed.md).
- [ ] M1.2b DEFER(M1.2b): ssh-agent auth is implemented but has no test. Spawn a private `ssh-agent -a <tmp sock>`, `ssh-add` the test key, set SSH_AUTH_SOCK, connect with .agent; also test 'agent holds no keys'.
- [ ] M1-cov DEFER(M1-cov): no line coverage run yet for SFTPKit. Run `swift test --enable-code-coverage`, report uncovered lines in Sources/SFTPKit, add tests or TODO IDs. Known untested: ssh-agent auth, IPv6 and DNS failure in openSocket, connect timeout.
- [ ] M1-rmrf-race DEFER(M1-rmrf-race): removeRecursive re-checks the path after listing, but SFTP v3 cannot close the lstat/opendir race. Not safe on directories other users can write to. The UI should warn.
- [ ] M1-part-race DEFER(M1-part-race): resuming a remote upload re-checks the part file on the open handle (regular, expected size) but SFTP v3 cannot refuse a symlink at open time, so a swap between lstat and open is narrowed, not closed. Fresh uploads are safe (unlink then create exclusively). Local side is fully safe (O_NOFOLLOW, O_EXCL, owner check, single link, device and inode compared on the opened descriptor). REMOTE HARD LINKS cannot be detected at all: SFTP v3 reports no link count or inode, and a hard link to a file the account owns passes a uid check. The only complete fix is to never resume remote uploads. Decision for the user: keep remote resume (default today) or make it opt-in per site.
- [ ] S0 still open: your settings still list scripts/build.sh, scripts/test.sh, scripts/test/sftp-server.sh in sandbox.excludedCommands (agent-writable scripts). Remove them from .claude/settings.json.
- [ ] T1 Tooling: scripts/test.sh runs inside the sandbox. Run `swift test --disable-sandbox` bare (never chained with another command or a pipe, or the sandbox exclusion no longer matches), and `docker start macscp-test-sftp` if the server is down.
- [ ] M3 Site store, Keychain, ssh_config import
- [ ] M4 UI (panes, login window, queue, shortcuts)
- [ ] M5 Tests, security review, notarised DMG

## Open questions
- Does the user need anything beyond browse and transfer in v1 (sync, terminal)? Assumed no.
