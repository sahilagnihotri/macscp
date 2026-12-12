# tasks.md

## CURRENT (2026-12-12)
| ID | Goal | Owned paths | Status | TODO |
|----|------|-------------|--------|------|
| M0.1 | Repo, TODO, tasks, README | repo root | verified | M0 |
| M0.2 | Package skeleton, scripts | Package.swift, Sources/, Tests/, scripts/ | verified | M0.2 |
| M0.3 | libssh2 static build + CSSH | scripts/deps/, Vendor/, Sources/CSSH/ | verified | M0.3 |
| M0.4 | OpenSSH test container script | scripts/test/ | verified | M0.4 |
| M1 | SFTPKit: session, auth, host keys, file ops, transfers | Sources/SFTPKit/, Tests/SFTPKitTests/ | verified (debug and release, key tests falsified) | M1 |
| M2 | FileSource, transfer queue, worker pool | Sources/FileSystemKit/, Sources/TransferKit/, Tests/ | queued | M2 |
