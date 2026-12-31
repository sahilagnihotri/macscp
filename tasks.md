# tasks.md

## CURRENT (2026-12-31) Windows version
| ID | Goal | Owned paths | Status | TODO |
|----|------|-------------|--------|------|
| W1 | Folder split | platform/osx/, shared/ | awaiting-verification (needs a Mac run) | W1-mac-verify |
| W14 | Deliberate defects for tabs, edit, synchronise (lead) | platform/windows/scripts/falsify.py | in-progress | |
| W15 | README for the new features (worker "readme") | platform/windows/README.md, README.md | in-progress | |
| W16 | Independent review of the new features (worker "final-review") | none, works on a copy | in-progress | |
| W17 | Final gates: release run, coverage, new installer and its test (lead) | platform/windows/ | in-progress | |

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
