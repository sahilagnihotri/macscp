# MacSCP for the Mac: developer guide

For the whole repository, the test server and the shared test cases, read [docs/ARCHITECTURE.md](../../docs/ARCHITECTURE.md)
first. Paths below are relative to `platform/osx`.

> **Not verified since the move.** The sources were moved to `platform/osx` on a Windows PC. The build and the tests have not been
> run on a Mac since then (`TODO.md`, W1-mac-verify). Test results in `Fixed.md` are from before the move. Before you change
> anything, run `scripts/test.sh` on a Mac and note the result.

## 1. Overview

A Swift package for macOS 14 or later. It has five modules, one C module and a program.

**What does not exist yet: the user interface.** `Sources/MacSCP/main.swift` opens an empty window and uses none of the
modules. There are no panes, no login, no list of transfers, no menus. There is also no app bundle, no signing and no disk
image. See M4, M5 and M-edit-sync-tabs in `TODO.md`.

```mermaid
flowchart TB
    app["MacSCP: program, empty window"] --> TransferKit
    app --> SiteStore
    app --> FileSystemKit
    app --> SFTPKit
    TransferKit["TransferKit: queue and workers"] --> FileSystemKit
    FileSystemKit["FileSystemKit: local disk and server alike"] --> SFTPKit
    SiteStore["SiteStore: saved sites, Keychain, ssh config"] --> SFTPKit
    SFTPKit["SFTPKit: one SSH connection"] --> CSSH
    CSSH["CSSH: C headers of libssh2"] --> libs["libssh2, libssl, libcrypto: static, in Vendor/prefix/lib"]
```

`Package.swift` defines this. `TransferKit` also imports `SFTPKit` directly, which it gets through `FileSystemKit`. The package
offers the library `SFTPKit` and the program `MacSCP`. There are no package dependencies to download.

## 2. Files and types

48 source files of ours: 21 Swift files in `Sources`, 25 Swift files in `Tests`, and `shim.c` and `CSSH.h`. Not counted are the
three `libssh2*.h` headers beside `CSSH.h`. They are copies from libssh2, so do not edit them: `scripts/deps/build-deps.sh`
overwrites them.

### Sources

| File | Main types | Job |
|---|---|---|
| **CSSH** | | |
| `CSSH/include/CSSH.h` | | Includes the three libssh2 headers |
| `CSSH/shim.c` | | Empty. A C target needs a source file |
| **SFTPKit** | | |
| `SFTPKit/Types.swift` | `SFTPConfig`, `SFTPAuth` | Where to connect, and how to log in: password, key file or agent |
| | `HostKeyInfo`, `HostKeyDecision`, `HostKeyPrompter` | The question about an unknown server. The UI implements the prompter |
| | `SFTPError` | The one error type of the lower modules |
| | `SFTPEntry` | A file on the server, with full mode, owner and group |
| `SFTPKit/SFTPSession.swift` | `SFTPSession` (actor) | One connection: `connect`, host key check, login, `disconnect` |
| `SFTPKit/SFTPSession+Files.swift` | extension | `list`, `stat`, `lstat`, `mkdir`, `remove`, `rename`, `chmod`, `symlink`, `removeRecursive` and others |
| `SFTPKit/SFTPSession+Transfer.swift` | extension, `TransferProgress`, `partSuffix` | `upload` and `download` of one file, through a part file |
| `SFTPKit/KnownHosts.swift` | `KnownHosts`, `KnownHostsResult` | Reads, checks and writes `known_hosts` with libssh2 |
| **FileSystemKit** | | |
| `FileSystemKit/FileSource.swift` | `FileSource` (protocol), `FileEntry` | What a pane and the queue see of either side |
| `FileSystemKit/LocalSource.swift` | `LocalSource` | The Mac's disk |
| `FileSystemKit/RemoteSource.swift` | `RemoteSource` | A connected `SFTPSession` |
| `FileSystemKit/PosixPath.swift` | `PosixPath` | Joining and splitting paths, `isSafeName`, `isDeletable` |
| **TransferKit** | | |
| `TransferKit/TransferModel.swift` | `TransferState`, `TransferJob`, `TransferEvent` | States with the table of allowed changes, one job, what observers receive |
| | `ConflictInfo`, `ConflictDecision`, `ConflictPolicy`, `ConflictResolver` | The question about an existing file. The UI implements the resolver |
| `TransferKit/TransferQueue.swift` | `TransferQueue` (actor), `TransferRequest` | The queue, its workers, retries, pause and cancel |
| `TransferKit/TransferRunner.swift` | `TransferRunner`, `RunOutcome`, `JobHooks`, `ChildPlan` | Runs one job on one session. Keeps no state |
| `TransferKit/JobControl.swift` | `JobControl` | Stop flag and speed of a running job, behind a lock |
| `TransferKit/SessionProvider.swift` | `SessionProvider`, `ConfigSessionProvider` | Gives each worker a connected session |
| `TransferKit/SpeedMeter.swift` | `SpeedMeter` | Speed and time left over the last three seconds |
| `TransferKit/ConflictNaming.swift` | `ConflictNaming`, `TransferError` | Names such as `report (2).pdf` |
| **SiteStore** | | |
| `SiteStore/Site.swift` | `Site`, `SiteAuth`, `SiteError` | A saved connection, its rules, and `sftpConfig` |
| `SiteStore/SiteStore.swift` | `SiteStore` (actor) | Reads and writes `sites.json` |
| `SiteStore/SecretStore.swift` | `SecretStore`, `KeychainSecretStore`, `InMemorySecretStore`, `SecretStoreError` | Passwords and passphrases. The one in memory is for tests |
| `SiteStore/SSHConfigImporter.swift` | `SSHConfigImporter` | Turns the text of an OpenSSH config into sites |
| **MacSCP** | | |
| `MacSCP/main.swift` | | The empty window |

### Tests

The files hold 159 test functions, counted in the source: 50 in SFTPKitTests, 20 in FileSystemKitTests, 62 in
TransferKitTests and 27 in SiteStoreTests. "Server" means that the test server must be up.

| File in `Tests` | Tests | Server |
|---|---|---|
| `TestSupport/TestServer.swift` | No tests. `TestServer` (address, logins), `Scratch` and `LocalScratch` (temporary folders), `Counter`, `randomData` | |
| `SFTPKitTests/CSSHConnectionTests.swift` | libssh2 called directly, without our code | yes |
| `SFTPKitTests/SessionTests.swift` | Login with password and key, host keys | yes |
| `SFTPKitTests/ConnectTests.swift` | Agent, IPv6, timeouts, silent server | yes |
| `SFTPKitTests/FileOpsTests.swift` | Listing, rights, links, deletes | yes |
| `SFTPKitTests/TransferTests.swift` | Upload, download, resume, cut connection, planted links | yes |
| `FileSystemKitTests/PosixPathTests.swift` | Path rules and the delete guard | no |
| `FileSystemKitTests/LocalSourceTests.swift` | Local disk, in temporary folders | no |
| `FileSystemKitTests/RemoteSourceTests.swift` | Server side of `FileSource` | yes |
| `TransferKitTests/Support.swift` | No tests. `QueueFixture`, `EventLog`, `CountingProvider` (can fail on purpose), `ScriptedResolver`, `waitFor` | |
| `TransferKitTests/QueueBasicsTests.swift` | Copying, number of workers, pause, remove, shutdown | yes |
| `TransferKitTests/QueueApiTests.swift` | `setPolicy`, `waitUntilIdle`, link picked as a folder | yes |
| `TransferKitTests/QueueConflictTests.swift` | Existing files | yes |
| `TransferKitTests/QueueFolderTests.swift` | Whole folders | yes |
| `TransferKitTests/QueueProgressTests.swift` | Late progress of an earlier attempt is ignored | yes |
| `TransferKitTests/QueueResumeTests.swift` | Continuing a part file, changed sources | yes |
| `TransferKitTests/QueueRetryTests.swift` | What is tried again and what is not | yes |
| `TransferKitTests/TransferModelTests.swift` | States and job values | no |
| `TransferKitTests/ConflictNamingTests.swift`, `SpeedMeterTests.swift` | Names, speed | no |
| `TransferKitTests/VectorTests.swift` | Shared cases: names, paths, speed, states | no |
| `SiteStoreTests/SiteStoreTests.swift` | Site list and its file | no |
| `SiteStoreTests/KeychainTests.swift` | The real Keychain, under a throwaway service name | no |
| `SiteStoreTests/SSHConfigImporterTests.swift` | Import | no |
| `SiteStoreTests/SiteVectorTests.swift` | Shared cases: config, site file, site rules | no |

## 3. How it works

### Connecting and host keys

```mermaid
sequenceDiagram
    participant C as Caller
    participant S as SFTPSession
    participant K as KnownHosts
    participant P as HostKeyPrompter
    participant V as Server
    C->>S: connect()
    S->>V: openSocket, tries each address in turn
    S->>K: init, reads known_hosts
    S->>K: recordedKeyTypes(host, port)
    Note over S,K: Ask the server for a key type that is on record, so that the keys can be compared
    S->>V: libssh2_session_handshake
    S->>K: check(host, port, key, type)
    alt same key
        K-->>S: match
    else other key, or the host is on record with other types only
        S-->>C: throws hostKeyChanged, nobody is asked
    else host not on record
        S->>P: decide(for: info)
        P-->>S: reject, trustOnce or trustAndSave
        opt trustAndSave
            S->>K: add(host, port, key, type)
        end
    end
    S->>V: authenticate()
    S->>V: libssh2_sftp_init
    S-->>C: connected
```

- Without a prompter an unknown host is refused with `hostKeyRejected`.
- On any failure `teardown()` closes everything, so `connect()` can be called again.
- A port other than 22 is recorded as `[host]:port`. When looking up such a server, libssh2 also accepts the line of the bare host.
- Only one login method is tried, the one in `SFTPConfig.auth`. With `.agent` each key of the agent is offered in turn.
- "Trust once" is not remembered by `SFTPSession`. The next session to the same server asks again.

### A transfer, from `enqueue` to the finished file

```mermaid
sequenceDiagram
    participant U as Caller
    participant Q as TransferQueue
    participant W as workerLoop
    participant R as TransferRunner
    participant S as SFTPSession
    U->>Q: enqueue(requests)
    Q-->>U: ids, and an added event for each job
    Q->>W: ensureWorkers() and wake()
    W->>Q: tryClaim(), first queued job becomes running
    W->>S: provider.makeSession(), when the worker has none
    W->>R: run(job, session, control, hooks)
    R->>R: lstat of the source, must be a regular file
    R->>R: lstat of the destination
    opt destination exists
        R->>Q: hooks.decide(info)
        Q-->>R: overwrite, skip, keepBoth or cancel
    end
    R->>R: lstat of the part file, decides about resume
    R->>S: upload or download
    loop for each chunk of 64 KB
        S->>R: progress(done, total)
        R-->>S: false when a pause or cancel was asked for
    end
    S->>S: set rights and time, rename the part file
    R-->>W: RunOutcome
    W->>Q: finish(id, outcome)
```

**Workers.** `ensureWorkers` starts `maxConcurrent` tasks (2 by default) at the first `enqueue`. Each has its own session. A worker with
nothing to do disconnects and waits in `waitForWork`. After a failed job it also drops its session.

**Part file.** Bytes go to `<destination>.macscp-part` with rights 0600. Only a complete file gets the real name. An existing
destination is removed just before the rename, so there is a short moment without it. A cancelled or failed transfer keeps
its part file.

**Existing destination.** `decideConflict` follows the policy of the queue. With `.ask` it calls the resolver, for one job at a time. Without
a resolver it skips the file and never overwrites. "Apply to all" changes the policy of the whole queue. A folder at
the place of a file is an error, not a question.

**Resume.** `TransferRunner` continues a part file when the source is not newer than the part file, compared in whole
seconds. `upload` and `download` then check the part file themselves. A local one must be a regular file, ours, with a
single hard link. One on the server must be a regular file that still has the same size when it is open. A part file
that is larger than the source is started again.

**Folders.** A job for a folder creates the destination folder, lists the source, and ends as done. Each entry becomes a job
of its own (`.expanded` in `finish`), with no link back to the folder. Symbolic links and special files appear as skipped.
A pause or cancel while the folder is being listed has no effect: the jobs for its entries are added and run.

**Retries.** `isRetryable` accepts `connectionFailed`, `handshakeFailed` and `ssh`. Such a job goes back to the queue after `retryDelay`
(2 seconds), at most `maxAutoRetries` times (2). Everything else fails at once.

### States of a job

`TransferState.allowed` in `TransferModel.swift` is the table. `TransferQueue.transition` is the only way to change a
state. It refuses anything else and counts it in `refusedTransitions`, which must stay 0.

```mermaid
stateDiagram-v2
    [*] --> queued: enqueue
    queued --> running: tryClaim
    queued --> paused: pause
    queued --> cancelled: cancel
    running --> waitingForDecision: decideConflict asks
    waitingForDecision --> running: answered
    waitingForDecision --> skipped: allowed, not used
    waitingForDecision --> cancelled: allowed, not used
    running --> queued: automatic retry
    running --> paused: pause or shutdown
    running --> done: finished
    running --> skipped: skip
    running --> cancelled: cancel
    running --> failed: error
    paused --> queued: resume
    paused --> cancelled: cancel
    failed --> queued: retry
    failed --> cancelled: cancel
    cancelled --> queued: retry
    done --> [*]
    skipped --> [*]
```

"Allowed, not used" means that the table permits it, but the queue always returns to `running` first. So a pause or
cancel during a question takes effect only after the question has been answered. An entry of a folder that is not followed
starts as `skipped`. Nothing leaves `done` or `skipped`.

### Sites and secrets

```mermaid
flowchart LR
    ui["UI, not written"] -->|"add, update, remove, all"| store["SiteStore (actor)"]
    ssh["Text of an ssh config"] --> imp["SSHConfigImporter.parse"] -->|"addImported"| store
    store -->|"sites, never a password"| file["sites.json, rights 0600"]
    store -->|"secret, under the id of the site"| key["SecretStore: Keychain"]
    store -->|"Site and secret(for:)"| cfg["Site.sftpConfig(secret:)"] --> conf["SFTPConfig for SFTPSession"]
```

- `SiteStore.defaultURL()` is `~/Library/Application Support/MacSCP/sites.json`. The file is read on first use.
- `save()` writes a temporary file and then puts it in place.
- A file that cannot be decoded is renamed to `sites.corrupt-<seconds>.json`, and `recoveredFrom` holds its place. The list is then empty.
- A file with a higher `version` than `formatVersion` is left alone. Reading gives an empty list, and every change throws `newerFormat`.
- In `update`, `secret: nil` keeps the saved secret, `""` deletes it, and any other text replaces it. A switch to agent login deletes it.

## 4. Concurrency

| Piece | Runs on | Rule |
|---|---|---|
| `SFTPSession` (actor) | Its own `DispatchSerialQueue`, through `unownedExecutor` | libssh2 blocks and is not thread safe. One session runs one call at a time |
| `TransferQueue` (actor) | The shared Swift thread pool | Only short work. It never touches the network itself |
| Workers | One task each | One session each, never shared |
| `JobControl`, `InMemorySecretStore` | Any thread, with a lock | For code that cannot use `await` |
| `SiteStore` (actor) | The shared Swift thread pool | Short file and Keychain calls |
| `LocalSource` | The shared Swift thread pool | Its functions are `async` but use blocking disk calls |

What follows from this:

- **A transfer occupies its session until it ends.** `upload` and `download` have no `await` inside. `list` or `disconnect()` on
  the same session wait for them. So give each pane its own session, and never hand it to the queue.
- To stop a transfer, return `false` from its progress callback or cancel its task. The queue does the first through `JobControl`.
- The progress callback runs on the queue of the session, between two chunks. Do not block in it.
- The main thread must never wait for a session. Always call it with `await` from a task.
- `connect()` has one real pause: while the prompter waits for the user. Another call can run on the session at that moment.
  Do not call `disconnect()` or `connect()` on a session whose question is still open.
- `TransferQueue` can also be entered while one of its functions waits. Read `jobs[id]` again after each `await`.
- Progress reaches the queue through a separate task and can be late. `applyProgress` compares the number of the attempt.

## 5. Safety rules

Do not weaken these. A change to one needs a test that fails when the rule is broken.

| Rule | Enforced in | Tests |
|---|---|---|
| A changed host key is refused and never offered to the user. Only a host without any record leads to a question. For a gap with wildcard lines see section 8 | `SFTPSession.verifyHostKey`, `KnownHosts.recordedKeyTypes`, `hostHasAnyEntry` | `SessionTests` (`HostKeyTests`) |
| A `known_hosts` file that cannot be read stops the connection | `KnownHosts.init` | none |
| An unfinished transfer never has the final name | `SFTPSession+Transfer.swift` | `TransferTests` |
| A local part file is never opened through a link and never written when someone else owns it or it has a second hard link | `resumableLocalSize`, `openLocalPart` in `SFTPSession+Transfer.swift` | `TransferTests`, the `planted...` tests |
| A fresh part file on the server is created exclusively. A resumed one is checked again when open | `SFTPSession.upload` | `TransferTests` |
| A name from the server is one path part: no slash, not `..` | `SFTPSession.isSafeEntryName`, then `PosixPath.isSafeName`, which also refuses line breaks | `PosixPathTests`, `RemoteSourceTests` |
| Deleting a tree is refused for the root, top level folders, the home folder and what is above it | `PosixPath.isDeletable`, called by `LocalSource` and `RemoteSource` | `PosixPathTests`, `LocalSourceTests`, `RemoteSourceTests` |
| Links are deleted as links and never followed | `SFTPSession.removeRecursive`, `LocalSource.removeRecursive` | `FileOpsTests`, `LocalSourceTests` |
| Links are not followed in a transfer | `TransferRunner.transferFile`, `expand` | `QueueFolderTests` |
| Nothing is overwritten without an answer or a policy | `TransferQueue.decideConflict` | `QueueConflictTests` |
| Old and new versions of a file are not mixed on resume | `TransferRunner.transferFile` | `QueueResumeTests` |
| Passwords never reach `sites.json` | `Site` has no field for them, `SiteStore.storeSecret` | `SiteStoreTests` |
| A damaged site file is kept, one from a newer version is not touched | `SiteStore.loadIfNeeded`, `refuseIfNewer` | `SiteStoreTests` |

`SFTPSession.removeRecursive` has **no** guard for the path. The guard is in `RemoteSource.removeRecursive`, so the UI must
delete through `RemoteSource`.

`SFTPSession.download` removes whatever is at the destination, a folder with its contents included. `TransferRunner` checks
for a folder before the transfer, `download` does not. So start downloads through the queue.

A test with a dangerous path must never reach a real disk. Pass a recorder as `removeItem` to `LocalSource` or as `removeTree` to
`RemoteSource`, as the `dangerousPathsNeverReachTheRemover` tests do.

## 6. Build system

SwiftPM builds the Swift code. A shell script builds the two C libraries before that, from archives in the repo. There is no
Xcode project: open `Package.swift` in Xcode if you want to work there. The first design planned an app target made with XcodeGen,
but that does not exist.

```mermaid
flowchart TB
    subgraph deps["scripts/deps/build-deps.sh"]
        arch["Vendor/archives: two source archives"] --> sums{"SHA256SUMS correct?"}
        sums -->|no| stop["stops with an error"]
        sums -->|yes| a64["arm64: OpenSSL, then libssh2"]
        sums -->|yes| x86["x86_64: OpenSSL, then libssh2"]
        a64 --> pa["Vendor/prefix-arm64"]
        x86 --> px["Vendor/prefix-x86_64"]
        pa --> lipo["lipo joins each library"]
        px --> lipo
        lipo --> prefix["Vendor/prefix: include and lib"]
        prefix --> headers["Sources/CSSH/include: three headers"]
    end
    headers --> cssh["CSSH target"]
    prefix -->|"-L Vendor/prefix/lib"| cssh
    cssh --> spm["swift build or swift test"]
    swift["Package.swift, Sources, Tests"] --> spm
    spm --> out[".build: program and test bundles"]
```

### What to install

| Tool | Version | Needed for |
|---|---|---|
| macOS | 14 or later to run the result (`platforms` in `Package.swift`, `MIN_MACOS` in `build-deps.sh`) | All |
| Xcode | With Swift 6.0 or later, because of `swift-tools-version:6.0`. The project was developed with Xcode 27.2 and Swift 6.4, as the first design says. An older version was not tried | Compiler, `make`, `lipo`, the Keychain and AppKit |
| Xcode in `/Applications/Xcode.app` | | `test-x86.sh`, which has this path written into it |
| CMake | 3.7 or later, asked for by libssh2 1.11.1 | libssh2 |
| Perl | 5.10 or later, asked for by OpenSSL | The `Configure` script of OpenSSL |
| Docker | No version is fixed | The test server |
| Rosetta | | x86_64 tests on a Mac with Apple silicon: `softwareupdate --install-rosetta` |

You do not need OpenSSL or libssh2 from Homebrew. The build does not download anything. The first start of the test server does,
because Docker fetches Alpine Linux and its OpenSSH packages.

### From a fresh clone

Run these in `platform/osx`, in this order:

```bash
scripts/deps/build-deps.sh   # once, and with --force after a change of the libraries
scripts/build.sh             # debug build
scripts/test.sh              # all tests, starts the test server when it is down
```

The other scripts call `build-deps.sh` themselves, so you can also start with `scripts/build.sh`.

### Package.swift

| Target | Kind | Depends on |
|---|---|---|
| `CSSH` | C library | The static libraries in `Vendor/prefix/lib` |
| `SFTPKit` | Swift library, also a product | `CSSH` |
| `FileSystemKit` | Swift library | `SFTPKit` |
| `TransferKit` | Swift library | `FileSystemKit` |
| `SiteStore` | Swift library | `SFTPKit` |
| `MacSCP` | Program, also a product | The four Swift libraries |
| `TestSupport` | Swift library in `Tests/TestSupport` | `SFTPKit` |
| `SFTPKitTests`, `FileSystemKitTests`, `TransferKitTests`, `SiteStoreTests` | Tests | Their module and `TestSupport` |

- Tools version 6.0 means the Swift 6 language mode. The compiler treats unsafe sharing between threads as an error.
- There are no package dependencies, so there is no `Package.resolved`.
- `unsafeFlags` carries the `-L` option. SwiftPM does not accept a package with such flags as a dependency with a version. That
  does not matter while this is the main package.

### The archives

| File in `Vendor/archives` | What | Checksum |
|---|---|---|
| `libssh2-1.11.1.tar.gz` | libssh2 as published, byte for byte | Of the published file, which its author signed |
| `openssl-3.5.10-trimmed.tar.gz` | OpenSSL without `test/`, `fuzz/`, `demos/` and `doc/`, to save space. Every `build.info` in them is still there, because `Configure` reads them | Of the trimmed file. The checksum of the original is in a comment in `SHA256SUMS` |
| `SHA256SUMS` | The checksums that `build-deps.sh` compares | |

The checksums show that a file is the one that was committed. That it came from the authors is
what `scripts/deps/check-origin.py` shows, see below. The licences are inside the
archives, as `COPYING` (libssh2) and `LICENSE.txt` (OpenSSL).

### Where the archives come from

`python3 scripts/deps/check-origin.py` downloads both releases again, checks the signatures of the authors, and compares file by file. Result
of 2026-12-31, on a Windows PC:

| | libssh2 1.11.1 | OpenSSL 3.5.10 |
|---|---|---|
| Release from | libssh2.org | The releases of openssl/openssl on GitHub |
| SHA-256 of the release | `d9ec76cb...b658f7` | `809c7302...56ca03`, the same as in the published `.sha256` file |
| Signed by | Daniel Stenberg, `27ED EAF2 2F3A BCEB 50DB 9A12 5CC9 08FD B71E 12C2` | OpenSSL, `B146 647E 45A7 B339 47AB 226B 2A2C 87D1 6169 2D40` |
| Key confirmed at | daniel.haxx.se/address.html and curl.se/docs/verify.html | openssl-library.org/source and `doc/fingerprints.txt` in the source |
| Our archive | Identical | 2526 files, all identical. 3259 files are left out, all of them in the four folders |

Our OpenSSL archive also has 2726 small files `._NAME`. `tar` on a Mac adds them for attributes of files. All are the same 163 bytes and
hold only `com.apple.provenance`. The script refuses any other content. It also compares the headers in `Sources/CSSH/include`.
To avoid the `._` files in the next archive, set `COPYFILE_DISABLE=1` before `tar`.

Run it after each change in `Vendor/archives`. `--falsify` changes copies of the archives and checks that each one is refused.

### What build-deps.sh does

1. With `--force` it deletes `Vendor/prefix`, `Vendor/build`, and `Vendor/prefix-<arch>` for each architecture in `ARCHES`.
2. If `Vendor/prefix/lib` has all three libraries for exactly the architectures in `ARCHES`, it stops here. **It does not
   notice that an archive or a build option has changed.**
3. It compares the archives with `SHA256SUMS`.
4. For each architecture without finished libraries, it unpacks both archives into `Vendor/build/<arch>`. It then builds OpenSSL
   with `Configure` and `make`, and libssh2 with CMake against that OpenSSL. Both are static and without tests. libssh2 is
   built without zlib. The results go to `Vendor/prefix-<arch>`.
5. `lipo` joins `libcrypto.a`, `libssl.a` and `libssh2.a` of all architectures into universal files in `Vendor/prefix/lib`. The
   headers of the first architecture go to `Vendor/prefix/include`.
6. It copies `libssh2.h`, `libssh2_sftp.h` and `libssh2_publickey.h` to `Sources/CSSH/include`.

| Variable | Default | Effect |
|---|---|---|
| `ARCHES` | `arm64 x86_64` | `ARCHES=arm64` is quicker for local work, but `test-x86.sh` then builds the other one |
| `MIN_MACOS` | `14.0` | Oldest macOS for the libraries. Keep it equal to `platforms` in `Package.swift` |

Git ignores `Vendor/prefix`, `Vendor/prefix-*` and `Vendor/build`. The archives and the copied headers are committed.

### How CSSH links

- `CSSH.h` includes the three copied headers. SwiftPM makes a module of the folder `include`, so Swift code can write `import CSSH`.
- `shim.c` is empty. It is there because a C target needs a source file.
- The linker settings add the folder `Vendor/prefix/lib` and the libraries `ssh2`, `ssl` and `crypto`. `Package.swift` works out
  the folder from its own place, so the repo can be anywhere.
- That folder holds only static libraries. Their code becomes part of the program, and there is no library file to ship beside it.
- A target that depends on `CSSH`, directly or not, gets these settings. No other target needs its own.

### Every script

| Script | Needs | Does, in this order | Leaves |
|---|---|---|---|
| `scripts/deps/build-deps.sh` | `Vendor/archives`, CMake, Perl | See above | `Vendor/prefix*`, `Vendor/build`, headers in `Sources/CSSH/include` |
| `python3 scripts/deps/check-origin.py` | Python 3, curl, gpg, the internet | See above | Nothing. With `--downloads FOLDER`, the downloads |
| `scripts/build.sh` | `Vendor/archives`, CMake, Perl | `build-deps.sh`, then `swift build --disable-sandbox` with your arguments, such as `-c release` | `.build` |
| `scripts/test.sh` | Docker | 1. `build-deps.sh` 2. starts the test server when it is down 3. debug tests 4. release tests 5. `test-x86.sh`. Stops at the first failure | `.build`, the running test server |
| `scripts/test-x86.sh` | The test server running, Rosetta, Xcode | 1. checks for Rosetta 2. `build-deps.sh` 3. builds the tests for x86_64 4. checks that each bundle is x86_64 and runs it | `.build` |
| `../../shared/test-server/sftp-server.sh` | Docker | Starts and stops the test server, see [docs/ARCHITECTURE.md](../../docs/ARCHITECTURE.md) | Image, container, keys |

- `--disable-sandbox` turns off SwiftPM's own sandbox. It cannot start inside another sandbox.
- Without Rosetta, `test-x86.sh` prints `SKIPPED` and still succeeds. Read its output before you say that x86_64 was tested.
- `scripts/build.sh` builds for the architecture of your Mac. `swift build --show-bin-path` prints where the program is.
- The release tests matter. Mistakes at the border between Swift and C can stay hidden in a debug build.
- One group of tests, with the server up: `swift test --disable-sandbox --filter QueueResumeTests`.

**Coverage** has no script. `swift test --disable-sandbox --enable-code-coverage` is the option of SwiftPM, and
`swift test --show-codecov-path` prints where the result is. Neither was tried for this guide. The last figures and the
lines without a test are in `TODO.md` under M1-cov-rest and M2-cov-rest.

**There is no CI.** Nothing builds or tests a commit by itself, so run `scripts/test.sh` before you push.

### Updating libssh2 or OpenSSL

1. Download the new version from its authors, and check it with their checksum or signature.
2. For OpenSSL, remove `test/`, `fuzz/`, `demos/` and `doc/` except each `build.info` in them, and pack it again with `COPYFILE_DISABLE=1`. The top folder must be called `openssl-<version>`,
   because the script changes into it. libssh2 stays as it is.
3. Put the archive into `Vendor/archives` and delete the old one. Update `SHA256SUMS` with its comments. Put the new
   names, checksums and, if they changed, keys into `check-origin.py` and run it.
4. Change the version in `build-deps.sh`. It is in the names of the archives and of the folders below `Vendor/build`. For libssh2,
   change the comment in `CSSH.h` too.
5. Run `scripts/deps/build-deps.sh --force` **without** `ARCHES`. With only one architecture, the old libraries of the other one stay
   and are joined with the new ones later.
6. Look at the changes in `Sources/CSSH/include`. Read the release notes for changes in `known_hosts` handling and in the error codes, because
   `KnownHosts.swift` and `failure(_:)` depend on them.
7. Run `scripts/test.sh`. Commit the archive, the checksums, the script and the headers together.
8. Tell others to run `build-deps.sh --force` after they pull. Otherwise they keep the old libraries without a warning.

### What a release still needs

There is no way to release the Mac version yet. `swift build` makes a bare program, not an app. Missing, as M5 in `TODO.md` and in the
[plan](../../documentation/plans/2026-12-12-macscp-v1.md) says in short:

- the user interface (M4)
- an app bundle with `Info.plist`, icon and version number, and a script that builds it for both architectures
- signing with a Developer ID and the hardened runtime. Test the Keychain with the signed app (M3-keychain-signed)
- notarising by Apple, and a disk image (DMG)
- the security review, and a decision whether Intel Macs stay supported (M0.3-x86-deprec)

## 7. Common changes

**A new file operation on the server**

1. Add a method in `SFTPSession+Files.swift`. Start with `let ch = try channel()`, and turn failures into errors with
   `failure(path)`. Pass lengths as `utf8.count`, never `count`.
2. If both panes need it, add it to `FileSource`, `LocalSource` and `RemoteSource`. Local errors go through `LocalSource.map`.
3. Test it in `FileOpsTests` with `Scratch`, and in the two source tests.

**A new state of a transfer**

1. Add it to `TransferState`, its `Kind`, and the `allowed` table. Check `isTerminal` and `isActive`.
2. Change it only through `transition`.
3. Update `shared/test-vectors/transfer-states.json`, both vector tests, and the Windows version.

**A new field of a site**

1. Add it to `Site`. The decoder is generated, so a new field that is not optional makes old files count as damaged.
   Make it optional, or write the decoder by hand. Raise `formatVersion` only when an older app must not touch the file.
2. Add rules to `validationError` and use the field in `sftpConfig` if it matters for connecting.
3. Update the vectors and the Windows version. Both read the same file format. Never add a secret here.

**A new way to log in:** add a case to `SFTPAuth`, handle it in `SFTPSession.authenticate`, add it to `SiteAuth` and `sftpConfig`, and test it in
`SessionTests` or `ConnectTests`.

**A new keyword of the ssh config:** read it in `SSHConfigImporter.parse` with `first("keyword")`, in lower case, and add a case to `ssh-config.json`.

**An error that should be tried again:** `TransferQueue.isRetryable`, with a test in `QueueRetryTests`.

### What the UI needs to call

| For | Call |
|---|---|
| Login window | `SiteStore(url: SiteStore.defaultURL(), secrets: KeychainSecretStore())`, then `all`, `add`, `update`, `remove`. Show `recoveredFrom` and the error `newerFormat` |
| Import button | Read `~/.ssh/config` yourself, `SSHConfigImporter.parse(text)`, show `warnings`, then `addImported` |
| Connect | `store.secret(for: site)`, `site.sftpConfig(secret:prompter:)`, `SFTPSession(config:)`, `connect()` |
| Unknown server | A type that implements `HostKeyPrompter`. Show the fingerprint. Remember "trust once" for the run of the app, because each worker makes its own connection and asks again. Two can ask at the same time |
| Panes | `LocalSource()` and `RemoteSource(session:displayName:)`: `homeDirectory`, `list`, `mkdir`, `rename`, `removeFile`, `removeRecursive`. Ask before deleting |
| Rights | `SFTPSession.chmod`. It is not part of `FileSource`. Owner and group are only in `SFTPEntry`, not in `FileEntry` |
| Copy | One `TransferQueue(provider: ConfigSessionProvider(config: config), resolver: resolver)` for each connection, then `enqueue` |
| Existing file | A type that implements `ConflictResolver`. It is asked once at a time |
| List of transfers | `events()` and `snapshot()`. The stream keeps the newest 5000 events and drops older ones, so take a fresh `snapshot()` when in doubt |
| Buttons | `pause`, `resume`, `cancel`, `retry`, `remove`, `clearFinished` |
| Closing | `await queue.shutdown()`, then `disconnect()` of the pane. `shutdown` waits for the workers, so answer an open question first. Jobs still waiting in the queue stay `queued`, and `waitUntilIdle` does not return for them |

Not there yet, and needed below the UI: moving (F6), because the queue only copies, and everything for editing and
synchronising. The Windows version is the model for these.

## 8. Known faults and gaps

`TODO.md` has the details. Read these before you trust the behaviour of a part:

| Area | IDs |
|---|---|
| Not run on a Mac | W1-mac-verify |
| Faults fixed on Windows only | W-mac-apply-all, W-mac-parity, W-mac-part-mode, W-mac-review, W-mac-final-review |
| Faults found while this guide was written | W-mac-guide-review |
| Host keys, see below | W-mac-known-hosts |
| Limits of the SFTP protocol | M1-rmrf-race, M1-part-race, M2-integrity, W-target-swap |
| Origin and update of the libraries | S3, W-mac-deps-stale |
| Without a test | M1-cov-rest, M2-cov-rest |
| Import and Keychain | M3-include, M3-keychain-signed |
| Intel Macs | M0.3-x86-deprec |
| UI and release | M3-ui, M4, M4-hidden-names, M5, M-edit-sync-tabs |

Three limits of `known_hosts` follow from how libssh2 1.11.1 handles the file. They were read in its source and not tried:

- **Wildcards are not understood.** The name is compared as plain text. A server that is on record only through a line such as
  `*.example.com` counts as unknown, and the user is asked, even when its key differs.
- **Markers are not understood.** `@revoked` and `@cert-authority` are taken for host names.
- **Saving a key writes the whole file again.** Comments and empty lines are lost, and the file is not replaced in one step.

## 9. Troubleshooting

| What you see | Reason and remedy |
|---|---|
| The linker does not find `ssh2`, `ssl` or `crypto` | `Vendor/prefix` is missing. Run `scripts/deps/build-deps.sh` |
| `build-deps.sh` stops at the checksums | An archive was changed or not fully fetched. Restore it from git. Do not edit `SHA256SUMS` to make it pass |
| Linking fails for one architecture | The libraries were built with `ARCHES=arm64`. Run the script without it |
| Many tests fail with "cannot connect" | The test server is down: `../../shared/test-server/sftp-server.sh start`. These tests fail and never skip |
| Only tests with key files fail | The image was built with other keys. Run `sftp-server.sh reset`, then `start` |
| Changes to the `Dockerfile` have no effect | See "The test server" in [docs/ARCHITECTURE.md](../../docs/ARCHITECTURE.md) |
| Tests cannot write temporary files | Set `MACSCP_TEST_TMP` to a folder that is allowed |
| `hostKeyChanged` for a server you just set up again | Expected. Check the new key, then `ssh-keygen -R <host>`, or `-R "[host]:port"` |
| `hostKeyChanged` for a second server on another port of the same host | The line of the bare host also counts for other ports. Add a `[host]:port` line with the right key, for example with `ssh` |
| "cannot read known_hosts" | libssh2 could not parse a line, and one bad line is enough. Find and correct it |
| "cannot reach ssh-agent (SSH_AUTH_SOCK)" | No agent, or the program was started without that variable |
| A transfer starts from the beginning | The source is newer than the part file, or the part file is larger or not ours |
| A `.macscp-part` file stays | The transfer was paused, cancelled or failed. Retry continues it. Delete it if you do not need it |
| `refusedTransitions` is not 0 | A fault in the queue: some code asked for a change that the table forbids |
| The site list is empty | Look for `sites.corrupt-*.json` beside `sites.json`, and check whether the file has a higher `version` |
