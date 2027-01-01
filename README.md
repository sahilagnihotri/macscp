# MacSCP

A native SFTP client with the WinSCP Commander layout, for macOS and Windows. Pre-alpha. In a hurry: [TLDR.md](TLDR.md). Continuing the work, above all on a Mac: [HANDOVER.md](HANDOVER.md).

| Folder | What |
|---|---|
| `platform/osx` | Swift and AppKit. Core done, UI not started. Build: `platform/osx/scripts/build.sh`, test: `platform/osx/scripts/test.sh` |
| `platform/windows` | .NET 11 and WPF. See `platform/windows/README.md` |
| `shared/test-server` | Disposable SFTP server in Docker, used by both test suites |

To work on the code, start with the [guide to the repository](docs/ARCHITECTURE.md): how it is put together, with diagrams, the
files and classes, the build system and how to make common changes. It leads to one guide for each platform.

Designs are in `docs/superpowers/specs/`, plans in `documentation/plans/`.

Existing Mac clone from before the folder split: `platform/osx/scripts/test.sh` rebuilds the vendored libraries
and the test image in their new places. The old untracked `Vendor/` and `scripts/test/.keys` can be removed by hand.
