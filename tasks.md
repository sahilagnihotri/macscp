# tasks.md

## CURRENT (2026-12-31) Windows version
| ID | Goal | Owned paths | Status | TODO |
|----|------|-------------|--------|------|
| W1 | Folder split | platform/osx/, shared/ | awaiting-verification (needs a Mac run) | W1-mac-verify |
| W2 to W5 | Core, sites, app, end to end test | platform/windows/src/, tests/ | verified (see Fixed.md) | |
| W6 | Full falsification, release run, security review | platform/windows/tests/, scripts/falsify.py | in-progress | |
| W7 | Signed installer (worker "installer") | platform/windows/installer/, scripts/{publish,certificate,installer,test-installer}.ps1 | awaiting-verification | |
| W8 | Independent review (worker "reviewer") | none, works on a copy | in-progress | |
| W9 | README, shared test vectors (worker "docs-parity") | platform/windows/README.md, shared/test-vectors/ | awaiting-verification | W-mac-parity |
| W10 | Fixes from the review: core (lead), window (worker "reviewer") | src/MacSCP.Core, tests/MacSCP.Core.Tests (lead); src/MacSCP.App without Views/Dialogs.cs, tests/MacSCP.App.Tests without EndToEndTests.cs and OwnDesktop.cs (reviewer) | in-progress | |
| W11 | Edit, core and model (lead) | src/MacSCP.Core/Editing, src/MacSCP.App/Models/EditModel.cs | in-progress | W-edit |
| W12 | Compare and synchronise, core (lead) | src/MacSCP.Core/Sync | in-progress | W-sync |
| W13 | Tabs, after W10 | src/MacSCP.App/Views/MainWindow*, SessionView* | queued | W-tabs |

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
