# Handover

Last Updated: 2027-01-01. Read this first when you start a new session, on any machine.

## Where things stand

| | Windows | Mac |
|---|---|---|
| Can you use it? | Yes, there is an installer | No, there is no window yet, only the core: login, file operations, transfers and saved sites |
| Tested? | Yes: 848 tests in debug and release, 0 skipped, and the installer | **Not confirmed since the move to `platform/osx`** |

**Mac: not confirmed.** The Mac files were moved to `platform/osx` on a Windows PC on 2026-12-31. Nothing has been built or tested
on a Mac since. Until that is done, do not assume that it still works. Before the move the core passed its tests on a Mac.
In a Linux container only these were checked after the move: the package manifest resolves, all 45 Swift files parse, the path to
the test key is right and the scripts have no syntax errors.

## First steps on the Mac

1. `git pull`.
2. Have Xcode in `/Applications/Xcode.app`, CMake and Docker, with Docker running. Versions are in the
   [Mac developer guide](platform/osx/ARCHITECTURE.md). Rosetta is needed for the x86_64 tests.
3. Run `platform/osx/scripts/test.sh`. It builds the libraries, starts the test server, and tests in debug, release and x86_64.
   It stops at the first failure. Without Rosetta it prints `SKIPPED x86_64 tests` and still ends well, so look for that line.
4. If it fails, fix that first. Paths that changed with the move are the first thing to check.
5. If it passes, close `W1-mac-verify` in [TODO.md](TODO.md) and W1 in [tasks.md](tasks.md), and correct this file and
   [TLDR.md](TLDR.md), which also say that the Mac is not confirmed.

## Then, on the Mac

1. Fix the known faults in the core. They are in [TODO.md](TODO.md), in the items that begin with `W-mac`, and in
   `W-picked-links` and `W-delete-near-root`. Most were found by reading the code, so first write a test that shows the fault.
2. Build the window: milestone M4 in the [first plan](documentation/plans/2026-12-12-macscp-v1.md), plus tabs, editing and
   synchronising (`M-edit-sync-tabs`).

## Windows, still to try by hand

- Drag a file from the server to the desktop with the mouse (`W-drag-check`).
- F4 on a server file, save in Notepad, look at the server (`W-notepad-check`).
- The ARM64 setup was never run on an ARM PC (`W-arm64-run`).

Everything else that is open is in [TODO.md](TODO.md). What was done is in [Fixed.md](Fixed.md).
