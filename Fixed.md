# Fixed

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
