# Shared test vectors

The core logic exists twice, in Swift and in C#. These files hold cases with the answer both must give, so the two
cannot drift apart unnoticed.

| File | What | C# | Swift |
|---|---|---|---|
| `ssh-config.json` | import of an OpenSSH config, user name `me` | yes | yes |
| `sites-file.json` | reading `sites.json`: `sites`, `damaged` (moved aside) or `newer` (left alone, no changes) | yes | yes |
| `site-rules.json` | what a site may hold. `change` is applied to a valid site: name `n`, host `h`, port 22, user `u`, agent | yes | yes |
| `conflict-names.json` | "keep both" names | yes | yes |
| `posix-paths.json` | joining and splitting server paths, safe names, the delete guard | yes | yes |
| `speed-meter.json` | speed and time left. A sample is `[seconds, bytes]` | yes | yes |
| `transfer-states.json` | which state a transfer may move to | yes | yes |

Read by `platform/windows/tests/MacSCP.Core.Tests/VectorTests.cs`, `platform/osx/Tests/TransferKitTests/VectorTests.swift` and
`platform/osx/Tests/SiteStoreTests/SiteVectorTests.swift`.

`lines` are joined with a line feed. For `ssh-config.json`, `warnings` is only their number, because the texts differ.

## Rules

- The expected value is what the Swift version does. A new case goes in only when both versions agree.
- Where they differ, fix one of them first. Do not bend the case.
- No Mac at hand: `bash shared/test-vectors/check-swift.sh` runs the Swift side in Docker. That is Linux, so the Mac test run still counts.
