# tasks.md

## CURRENT (2026-12-31) Windows version
| ID | Goal | Owned paths | Status | TODO |
|----|------|-------------|--------|------|
| W1 | Folder split | platform/osx/, shared/ | awaiting-verification (needs a Mac run) | W1-mac-verify |

## CURRENT (2027-01-01) Windows version, third round: smaller open items
Plan, decisions, owned paths and rules: documentation/plans/2027-01-01-windows-small-items.md.
| ID | Goal | Owned paths | Status | TODO |
|----|------|-------------|--------|------|
| R3.transfers | Links, older part files | see plan | in-progress: last item, Replace for a local link to a folder. The rest is read and waits for the final runs | W-link-target-all, W-picked-links, W-recheck-test, W-part-orphans-old |
| R3.server | Delete near the root, names that are not UTF-8, one time codes | see plan | awaiting-verification (code read, final runs to come) | W-delete-near-root, W-bad-utf8, W-otp-real, W-otp-info, W-otp-sessions |
| R3.window | Kept list, left copies, drag and drop | see plan | awaiting-verification (code read, final runs to come) | W-kept-limits, W-edit-leftovers-rest, W-drop-first-move, W-drag-limits, W-drag-leave |
| R3.checks | Defects seen only by a hang, ARM64 (worker checks) | see plan | in-progress: ARM64. W-falsify-hang done (d1b0377) | W-falsify-hang, W-arm64 |
| R3.checks-2 | Large drag, second process (worker checks-2) | tests/MacSCP.App.Tests/DragOutProcessTests.cs | awaiting-verification (5a0a3c4, script read; lines for the shared files in agent-notes/checks-2.md) | W-drag-check |

## 2027-01-01 Windows version, second round
N1 to N4 are verified on 4cdebe1 and closed: 516 Core and 188 App tests in debug and release, installer test passed. Results are in Fixed.md, what is left is in TODO.md. Nobody is working on anything now.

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
