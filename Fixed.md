# Fixed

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
