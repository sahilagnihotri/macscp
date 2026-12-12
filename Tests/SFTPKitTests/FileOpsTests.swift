import Testing
import Foundation
@testable import SFTPKit

/// A connected session plus a unique remote scratch directory that is deleted afterwards.
struct Scratch {
    let session: SFTPSession
    let base: String
    func path(_ name: String) -> String { base + "/" + name }

    static func make() async throws -> Scratch {
        let s = try await TestServer.connected()
        let base = "/home/tester/data/t-\(UUID().uuidString)"
        try await s.mkdir(base)
        return Scratch(session: s, base: base)
    }

    func cleanup() async {
        try? await session.chmodTree(base)
        try? await session.removeRecursive(base)
        await session.disconnect()
    }
}

extension SFTPSession {
    /// Test helper: make every directory under `path` traversable again so cleanup can delete it.
    func chmodTree(_ path: String) throws {
        guard let e = try? lstat(path), e.isDirectory else { return }
        try chmod(path, mode: 0o755)
        for c in (try? list(path)) ?? [] { try chmodTree(path + "/" + c.name) }
    }
}

@Suite(.serialized) struct FileOpsTests {
    @Test func realpathOfDotIsHome() async throws {
        let s = try await TestServer.connected()
        #expect(try await s.realpath(".") == "/home/tester")
        await s.disconnect()
    }

    @Test func listStatAndChmod() async throws {
        let sc = try await Scratch.make()
        let s = sc.session
        try await s.mkdir(sc.path("sub"))
        try await s.touch(sc.path("f.txt"))
        let names = try await s.list(sc.base)
        #expect(Set(names.map(\.name)) == ["sub", "f.txt"])
        #expect(names.first { $0.name == "sub" }?.isDirectory == true)
        let f = try await s.stat(sc.path("f.txt"))
        #expect(f.isRegularFile && f.size == 0)
        try await s.chmod(sc.path("f.txt"), mode: 0o600)
        #expect(try await s.stat(sc.path("f.txt")).permissions == 0o600)
        await sc.cleanup()
    }

    @Test func unicodeAndSpacesInNames() async throws {
        let sc = try await Scratch.make()
        let name = "résumé 日本語 🙂 (final).txt"
        try await sc.session.touch(sc.path(name))
        #expect(try await sc.session.list(sc.base).map(\.name).contains(name))
        #expect(try await sc.session.exists(sc.path(name)))
        await sc.cleanup()
    }

    @Test func missingPathsAreNoSuchFile() async throws {
        let sc = try await Scratch.make()
        await #expect(throws: SFTPError.noSuchFile(sc.path("nope"))) { try await sc.session.stat(sc.path("nope")) }
        await #expect(throws: SFTPError.noSuchFile(sc.path("nope"))) { _ = try await sc.session.list(sc.path("nope")) }
        #expect(try await sc.session.exists(sc.path("nope")) == false)
        await sc.cleanup()
    }

    @Test func existingNamesAreAlreadyExists() async throws {
        let sc = try await Scratch.make()
        try await sc.session.mkdir(sc.path("d"))
        await #expect(throws: SFTPError.alreadyExists(sc.path("d"))) { try await sc.session.mkdir(sc.path("d")) }
        try await sc.session.touch(sc.path("f"))
        await #expect(throws: SFTPError.alreadyExists(sc.path("f"))) { try await sc.session.touch(sc.path("f")) }
        await sc.cleanup()
    }

    @Test func unreadableDirectoryIsPermissionDenied() async throws {
        let sc = try await Scratch.make()
        try await sc.session.mkdir(sc.path("locked"))
        try await sc.session.chmod(sc.path("locked"), mode: 0o000)
        await #expect(throws: SFTPError.permissionDenied(sc.path("locked"))) { _ = try await sc.session.list(sc.path("locked")) }
        await sc.cleanup()
    }

    @Test func renameMovesTheEntry() async throws {
        let sc = try await Scratch.make()
        try await sc.session.touch(sc.path("a"))
        try await sc.session.rename(sc.path("a"), to: sc.path("b"))
        #expect(try await sc.session.exists(sc.path("a")) == false)
        #expect(try await sc.session.exists(sc.path("b")))
        await sc.cleanup()
    }

    @Test func symlinksAreReportedAndReadable() async throws {
        let sc = try await Scratch.make()
        try await sc.session.touch(sc.path("target.txt"))
        try await sc.session.symlink(target: "target.txt", at: sc.path("ln"))
        #expect(try await sc.session.lstat(sc.path("ln")).isSymlink)
        #expect(try await sc.session.stat(sc.path("ln")).isRegularFile)
        #expect(try await sc.session.readlink(sc.path("ln")) == "target.txt")
        #expect(try await sc.session.list(sc.base).first { $0.name == "ln" }?.isSymlink == true)
        await sc.cleanup()
    }

    @Test func removeRecursiveDeletesTreeButNeverFollowsSymlinks() async throws {
        let sc = try await Scratch.make()
        let s = sc.session
        try await s.mkdir(sc.path("keep"))
        try await s.touch(sc.path("keep/precious"))
        try await s.mkdir(sc.path("tree"))
        try await s.mkdir(sc.path("tree/a"))
        try await s.touch(sc.path("tree/a/x"))
        try await s.symlink(target: sc.path("keep"), at: sc.path("tree/link"))
        try await s.removeRecursive(sc.path("tree"))
        #expect(try await s.exists(sc.path("tree")) == false)
        #expect(try await s.exists(sc.path("keep/precious")), "symlink target must survive")
        await sc.cleanup()
    }

    @Test func removingNonEmptyDirectoryFails() async throws {
        let sc = try await Scratch.make()
        try await sc.session.mkdir(sc.path("d"))
        try await sc.session.touch(sc.path("d/f"))
        await #expect(throws: SFTPError.self) { try await sc.session.rmdir(sc.path("d")) }
        #expect(try await sc.session.exists(sc.path("d/f")))
        await sc.cleanup()
    }

    @Test func operationsAfterDisconnectAreNotConnected() async throws {
        let s = try await TestServer.connected()
        await s.disconnect()
        await #expect(throws: SFTPError.notConnected) { _ = try await s.list(".") }
    }

    @Test func unsafeEntryNamesAreRejected() {
        for bad in ["", ".", "..", "../x", "a/b", "/abs", "nul\0byte"] { #expect(!SFTPSession.isSafeEntryName(bad), "\(bad.debugDescription)") }
        for good in ["a", "résumé 🙂.txt", ".hidden", "..x", "x.."] { #expect(SFTPSession.isSafeEntryName(good), "\(good)") }
    }
}
