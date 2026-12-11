# TODO

Last Updated: 2026-12-12. Live version: none (pre-alpha).

## 2026-12-12 Project start
Design approved (docs/superpowers/specs/2026-12-12-macscp-design.md). Plan: documentation/plans/2026-12-12-macscp-v1.md.

## BLOCKERS (2026-12-12)
- [ ] B1 `git init` fails in the Claude sandbox ("Operation not permitted" creating .git). Nothing is committed yet. Run `git init -b master && git add -A && git commit -m "Initial project scaffolding, design and plan"` outside the sandbox.
- [ ] B2 `swift build` fails in the sandbox: the SwiftPM build service cannot write its manifest ("Operation not permitted"), in .build and in $TMPDIR. Package manifest compiles with `--disable-sandbox`. Build and test must be run outside the sandbox (or sandbox settings changed by the user).

## P0
- [x] M0.2 skeleton written (Package.swift, 5 targets, 4 test targets, scripts/build.sh, scripts/test.sh) but NOT yet built or tested (see B2). Do not mark done until `scripts/test.sh` is green.
- [ ] M0.3 SPIKE: vendor libssh2 + crypto sources into Vendor/, offline static build, session test
- [ ] M0.4 Disposable OpenSSH test server script
- [ ] M1 SFTPKit (session, auth, known_hosts, listing, streams, file ops, integration suite)
- [ ] M2 FileSource and transfer engine
- [ ] M3 Site store, Keychain, ssh_config import
- [ ] M4 UI (panes, login window, queue, shortcuts)
- [ ] M5 Tests, security review, notarised DMG

## Open questions
- Does the user need anything beyond browse and transfer in v1 (sync, terminal)? Assumed no.
