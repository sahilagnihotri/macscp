import Testing
@testable import TransferKit

@Suite struct ConflictNamingTests {
    @Test func insertsTheNumberBeforeTheExtension() {
        #expect(ConflictNaming.candidate("report.pdf", number: 2) == "report (2).pdf")
        #expect(ConflictNaming.candidate("report.final.pdf", number: 3) == "report.final (3).pdf")
        #expect(ConflictNaming.candidate("README", number: 2) == "README (2)")
    }

    @Test func tarArchivesKeepBothExtensions() {
        #expect(ConflictNaming.candidate("backup.tar.gz", number: 2) == "backup (2).tar.gz")
        #expect(ConflictNaming.candidate("BACKUP.TAR.GZ", number: 2) == "BACKUP (2).TAR.GZ")
        #expect(ConflictNaming.candidate("a.tar.xz", number: 4) == "a (4).tar.xz")
        #expect(ConflictNaming.candidate(".tar.gz", number: 2) == ".tar (2).gz", "no stem, so only the last extension is split")
    }

    @Test func dotfilesAreNotSplit() {
        #expect(ConflictNaming.candidate(".bashrc", number: 2) == ".bashrc (2)")
        #expect(ConflictNaming.candidate(".config.json", number: 2) == ".config (2).json")
    }

    @Test func uniqueNameSkipsTakenNames() async throws {
        let taken: Set<String> = ["a.txt", "a (2).txt", "a (3).txt"]
        let n = try await ConflictNaming.uniqueName(for: "a.txt") { taken.contains($0) }
        #expect(n == "a (4).txt")
    }

    @Test func uniqueNameGivesUp() async throws {
        await #expect(throws: TransferError.noFreeName("a.txt")) {
            _ = try await ConflictNaming.uniqueName(for: "a.txt", limit: 5) { _ in true }
        }
    }

    @Test func unsafeResultIsRefused() async throws {
        // The base name itself is hostile; the candidate must never be joined onto a path.
        await #expect(throws: TransferError.unsafeName("a/b (2)")) {
            _ = try await ConflictNaming.uniqueName(for: "a/b") { _ in false }
        }
    }
}
