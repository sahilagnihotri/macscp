# docs-parity

## 2026-12-31 Shared test vectors (W-parity)

Expected values were written from the Swift sources and then checked by running them: the pure Swift files compile in
`swift:6.2` on Linux (Types, PosixPath, ConflictNaming, SpeedMeter, TransferModel, SSHConfigImporter, Site, SiteStore, and
SecretStore without its Keychain part). NOT run on a Mac.

Measured:
- C# `*VectorTests`: 7 passed, 0 failed, 0 skipped, Debug build only.
- Swift on Linux: 7 passed in 2 suites. Only `SiteVectorTests` (3 tests) is committed. The other 4 need a second file in
  TransferKitTests, because no single Swift test target sees both SiteStore and TransferKit. That was outside the brief.
- Falsified on copies, one case changed in each of the 7 files: C# 7 of 7 failed, Swift 7 of 7 failed. With the original
  files C# passed again.

## Differences between the two versions (probed by running both)

Paths: Swift below `platform/osx/Sources/`, C# below `platform/windows/src/MacSCP.Core/`. None of these is in the vectors.

Windows defects:
1. `{"version":1,"sites":[null]}`: C# throws NullReferenceException out of `All()`, now and on every later call. Swift moves the
   file aside. Sites/SiteStore.cs:141, SiteStore/SiteStore.swift:141.
2. A key given twice at the top level: C# throws ArgumentException, which the filter in Sites/SiteStore.cs:143 does not list.
   Swift reads the file. SiteStore/SiteStore.swift:136.
3. Version 99999999999: C# calls the file damaged and moves it aside, Swift says newer and leaves it alone.
   Sites/SiteStore.cs:139, SiteStore/SiteStore.swift:136.

Mac defects:
4. Quotes around a value stay in it: `HostName "h"`, `User "me too"`, `IdentityFile "~/my key"` keep their quotes, and
   `Port "22"` is not read as a number. C# removes them. SiteStore/SSHConfigImporter.swift:90, Sites/SshConfigImporter.cs:81.
5. A port that is no number becomes 22 without a word. C# skips the site with a warning.
   SiteStore/SSHConfigImporter.swift:61, Sites/SshConfigImporter.cs:55.
6. A name that begins with a combining character: the parent of `/a/` + U+0301 + `b` is `/` in Swift and `/a` in C#, because
   Swift compares whole characters. FileSystemKit/PosixPath.swift:13 and 21, Files/PosixPath.cs:13 and 20. The delete guard
   splits the same way: it refuses `/a/` + U+0301 + `b`, C# allows it.
7. Site rules are looser: `@`, `\` and U+0001 in a host, a tab in a name, a tab or CR in a user name pass.
   SiteStore/Site.swift:50, 53, 57, Sites/Site.cs:38, 41, 45. The import differs with them.

Different, probably harmless:
8. A site without `id`, `notes` and so on: Swift calls the file damaged, C# fills in defaults.
   SiteStore/Site.swift:22 and on, Sites/Site.cs:14 and on.
9. `"auth":"Password"`: C# ignores case, Swift calls it damaged. Sites/SiteStore.cs:28, SiteStore/Site.swift:6.
10. `22.0`, `2.2e1` and version `1.0`: whole numbers for Swift, damaged for C#. SiteStore/SiteStore.swift:141, Sites/SiteStore.cs:139 and 141.
11. A comma after the last item: Swift on Linux accepts it, C# calls it damaged. The Mac may differ.
12. Sort order: C# sorts by the language of Windows (`ä` before `Z`), Swift by code (`Z` before `ä`).
    SiteStore/SiteStore.swift:36, Sites/SiteStore.cs:43.
13. A line that ends in CR alone or in U+2028 is a line for Swift only. SSHConfigImporter.swift:31, SshConfigImporter.cs:30.
14. A line feed after the host is trimmed by C# and refused by Swift. Site.swift:51, Site.cs:39.
15. Time left: Swift gives none for a negative rest, C# a negative time. C# stops at 100 days. SpeedMeter.swift:31, SpeedMeter.cs:28.
16. `ConflictNaming.uniqueName` refuses an unsafe name, C# does not. ConflictNaming.swift:28 (read, not run).
17. Warning texts of the import.

Not known: whether NSString on the Mac splits an ending that holds a space (`a.b c`) as Linux does. Left out.

Update, same day: 2a9c9d7 changed the three Windows cases. Read in the code: 1 is moved aside now and 3 is left alone, both as
on the Mac. 2 no longer throws, but still differs: C# moves the file aside, Swift reads it. The C# vectors passed again on
that version, 7 of 7, Debug.

## 2026-12-31 platform/windows/README.md

- Every claim was read in the code. The app was not started and no key was pressed for it, and the commands under "Build and
  run" and "Test" were not run from the README.
- `check-swift.sh` was run again after its comment changed: 3 of 3 passed on Linux.
- The script is not marked executable in git, so the README calls it through `bash`.
- TODO.md W-remote-move says a move within the server works through Rename. It does not: Rename refuses a slash
  (MainModel.cs:236, PosixPath.cs:29). The README says so.

Update: the lead allowed the second Swift file, so all 7 Swift vector tests are committed. `check-swift.sh`: exit 0, 7 of 7 passed
in 2 suites, on Linux. Still not run on a Mac.
