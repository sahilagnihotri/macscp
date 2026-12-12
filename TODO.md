# TODO

Last Updated: 2026-12-12. Live version: none (pre-alpha).

## 2026-12-12 Project start
Design approved (docs/superpowers/specs/2026-12-12-macscp-design.md). Plan: documentation/plans/2026-12-12-macscp-v1.md.

## BLOCKERS (2026-12-12)
- [ ] B2 `swift build` fails in the sandbox: the SwiftPM build service cannot write its manifest ("Operation not permitted"), in .build and in $TMPDIR. Package manifest compiles with `--disable-sandbox`. Build and test must be run outside the sandbox (or sandbox settings changed by the user).

## Security follow-ups (from automated review, 2026-12-12)
- [ ] S1 DEFER(M0.3-provenance): vendored OpenSSL archive is a repack (trimmed for size), so its checksum does not prove it matches upstream. Add `scripts/deps/revendor.sh` that re-downloads upstream openssl-3.5.10.tar.gz, checks it against the published sha256 (809c73022dfbda5dc7c6c6908cb838d59cbbace61c02f4e6b5cbf0b3c456ca03), applies the documented trim, and confirms the result matches the committed file's per-file hashes. Alternative: vendor the untouched tarball via Git LFS.
- [ ] S2 DEFER(M0.3-gpg): verify libssh2-1.11.1.tar.gz against its .asc with the maintainer's key (needs gpg outside the sandbox) and record the hash from the upstream announcement, not first fetch.
- [ ] S3 CI job that re-downloads both upstream archives and confirms they match the vendored bytes.

## P0
- [x] M0.2 skeleton written (Package.swift, 5 targets, 4 test targets, scripts/build.sh, scripts/test.sh) but NOT yet built or tested (see B2). Do not mark done until `scripts/test.sh` is green.
- [ ] M0.3 SPIKE, partly done: sources vendored in Vendor/archives (libssh2 1.11.1, OpenSSL 3.5.10 trimmed, 9 MB) and `scripts/deps/build-deps.sh` builds static arm64 libs offline in ~22 s; C smoke test links and creates a session. Remaining: `CSSH` SwiftPM system-library target + Swift test (blocked by B2), real connection test (needs M0.4), GPG verification of libssh2 .asc (hash currently trust-on-first-fetch, DEFER(M0.3-gpg)), x86_64 slice if wanted (DEFER(M0.3-x86)).
- [ ] M0.4 Disposable OpenSSH test server: scripts/test/sftp-server.sh + Dockerfile written, syntax checked only. NOT yet run (Docker blocked in sandbox). Verify: `scripts/test/sftp-server.sh start`, then `sftp -P 2222 tester@127.0.0.1`.
- [ ] M1 SFTPKit (session, auth, known_hosts, listing, streams, file ops, integration suite)
- [ ] M2 FileSource and transfer engine
- [ ] M3 Site store, Keychain, ssh_config import
- [ ] M4 UI (panes, login window, queue, shortcuts)
- [ ] M5 Tests, security review, notarised DMG

## Open questions
- Does the user need anything beyond browse and transfer in v1 (sync, terminal)? Assumed no.
