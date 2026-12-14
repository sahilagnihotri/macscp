# Fixed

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
