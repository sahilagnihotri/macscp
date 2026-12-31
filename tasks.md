# tasks.md

## CURRENT (2026-12-31) Windows version
| ID | Goal | Owned paths | Status | TODO |
|----|------|-------------|--------|------|
| W1 | Folder split | platform/osx/, shared/ | awaiting-verification (needs a Mac run) | W1-mac-verify |
| D1a | Developer guide for Windows: architecture, files, build system (worker "docs-windows") | platform/windows/ARCHITECTURE.md | in-progress | |
| D1b | Guides for the repo and the Mac (worker "docs-mac") | docs/ARCHITECTURE.md, platform/osx/ARCHITECTURE.md | in-progress | |
| W17 | Final gates: open defects, one test that failed once, release run, coverage, installer test (lead) | platform/windows/ except ARCHITECTURE.md | in-progress | |

## 2026-12-13
| ID | Goal | Owned paths | Status | TODO |
|----|------|-------------|--------|------|
| M0.1 | Repo, TODO, tasks, README | repo root | verified | M0 |
| M0.2 | Package skeleton, scripts | Package.swift, Sources/, Tests/, scripts/ | verified | M0.2 |
| M0.3 | libssh2 static build + CSSH | scripts/deps/, Vendor/, Sources/CSSH/ | verified | M0.3 |
| M0.4 | OpenSSH test container script | scripts/test/ | verified | M0.4 |
| M1 | SFTPKit: session, auth, host keys, file ops, transfers | Sources/SFTPKit/, Tests/SFTPKitTests/ | verified (debug and release, key tests falsified) | M1 |
| M1b | Agent auth, connect path tests, coverage run, x86_64 slice | Tests/SFTPKitTests/, scripts/deps/, scripts/test-x86.sh | verified (falsified, debug, release, x86_64) | M1-cov-rest |
| M2 | FileSource, transfer queue, worker pool | Sources/FileSystemKit/, Sources/TransferKit/, Tests/FileSystemKitTests/, Tests/TransferKitTests/ | verified (78 tests, falsified, debug, release, x86_64, TransferKit coverage 98.76%) | M2-cov-rest |
| M3 | Site store, Keychain, ssh_config import | Sources/SiteStore/, Tests/SiteStoreTests/ | verified (24 tests, falsified, debug, release, x86_64) | M3-include, M3-keychain-signed |
