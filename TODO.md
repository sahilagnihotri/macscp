# TODO

Last Updated: 2026-12-12. Live version: none (pre-alpha).

## 2026-12-12 Project start
Design approved (docs/superpowers/specs/2026-12-12-macscp-design.md). Plan: documentation/plans/2026-12-12-macscp-v1.md.

## BLOCKERS (2026-12-12)

## Security follow-ups
- [ ] S0 sandbox: scripts must NOT be in sandbox.excludedCommands (agent-writable). User to remove `scripts/build.sh`, `scripts/test.sh`, `scripts/test/sftp-server.sh` from .claude/settings.json. (from automated review, 2026-12-12)
- [ ] S1 DEFER(M0.3-provenance): vendored OpenSSL archive is a repack (trimmed for size), so its checksum does not prove it matches upstream. Add `scripts/deps/revendor.sh` that re-downloads upstream openssl-3.5.10.tar.gz, checks it against the published sha256 (809c73022dfbda5dc7c6c6908cb838d59cbbace61c02f4e6b5cbf0b3c456ca03), applies the documented trim, and confirms the result matches the committed file's per-file hashes. Alternative: vendor the untouched tarball via Git LFS.
- [ ] S2 DEFER(M0.3-gpg): verify libssh2-1.11.1.tar.gz against its .asc with the maintainer's key (needs gpg outside the sandbox) and record the hash from the upstream announcement, not first fetch.
- [ ] S3 CI job that re-downloads both upstream archives and confirms they match the vendored bytes.

## P0
- [ ] M1.2b DEFER(M1.2b): ssh-agent auth is implemented but has no test. Spawn a private `ssh-agent -a <tmp sock>`, `ssh-add` the test key, set SSH_AUTH_SOCK, connect with .agent; also test 'agent holds no keys'.
- [ ] S0 still open: your settings still list scripts/build.sh, scripts/test.sh, scripts/test/sftp-server.sh in sandbox.excludedCommands (agent-writable scripts). Remove them from .claude/settings.json.
- [ ] M1.1 SFTPSession actor (next). M0.3 and M0.4 done: CSSH target links vendored libssh2, real connection test green in debug and release and seen failing with server down (see Fixed.md).
- [ ] T1 scripts/test.sh no longer runs in the sandbox (script exclusions removed on purpose). Run `swift test --disable-sandbox` bare, start the server with `docker start macscp-test-sftp` or `scripts/test/sftp-server.sh start` outside the sandbox.
- [ ] T2 libssh2_sftp_open_ex returned nil once with literal args, then worked with an explicit UInt32 length. Cause not established; revisit when writing SFTPKit listing (M1.4).
- [x] M0.2 skeleton built and `scripts/test.sh` green in debug and release (4 placeholder tests, 0 skipped; they only prove targets load).
- [ ] M1 SFTPKit (session, auth, known_hosts, listing, streams, file ops, integration suite)
- [ ] M2 FileSource and transfer engine
- [ ] M3 Site store, Keychain, ssh_config import
- [ ] M4 UI (panes, login window, queue, shortcuts)
- [ ] M5 Tests, security review, notarised DMG

## Open questions
- Does the user need anything beyond browse and transfer in v1 (sync, terminal)? Assumed no.
