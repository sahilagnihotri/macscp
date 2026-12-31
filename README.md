# MacSCP

A native SFTP client with the WinSCP Commander layout, for macOS and Windows. Pre-alpha.

| Folder | What |
|---|---|
| `platform/osx` | Swift and AppKit. Core done, UI not started. Build: `platform/osx/scripts/build.sh`, test: `platform/osx/scripts/test.sh` |
| `platform/windows` | .NET 11 and WPF. See `platform/windows/README.md` |
| `shared/test-server` | Disposable SFTP server in Docker, used by both test suites |

Designs are in `docs/superpowers/specs/`, plans in `documentation/plans/`.

Existing Mac clone from before the folder split: `platform/osx/scripts/test.sh` rebuilds the vendored libraries
and the test image in their new places. The old untracked `Vendor/` and `scripts/test/.keys` can be removed by hand.
