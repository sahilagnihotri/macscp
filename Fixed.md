# Fixed

Nothing yet.

## 2026-12-12
- M0.2 package skeleton builds, tests green debug+release.
- M0.3 vendored libssh2 1.11.1 + OpenSSL 3.5.10 static build (scripts/deps/build-deps.sh), CSSH target, libssh2ListsHomeOverSFTP test: password auth + SFTP opendir against the container, green debug and release, red with server stopped.
- M0.4 scripts/test/sftp-server.sh verified with a real sftp client (key login, upload, ls).
