import Testing
import Foundation
import SFTPKit
import TestSupport
@testable import FileSystemKit

@Suite(.serialized) struct RemoteSourceTests {
    @Test func listsAndStatsWithKinds() async throws {
        let sc = try await Scratch.make()
        let src = RemoteSource(session: sc.session, displayName: "test")
        try await src.mkdir(sc.path("dir"))
        try await sc.session.touch(sc.path("file.txt"))
        try await sc.session.symlink(target: "file.txt", at: sc.path("link"))
        let entries = try await src.list(sc.base)
        let byName = Dictionary(uniqueKeysWithValues: entries.map { ($0.name, $0) })
        #expect(Set(byName.keys) == ["dir", "file.txt", "link"])
        #expect(byName["dir"]?.kind == .directory)
        #expect(byName["file.txt"]?.kind == .file)
        #expect(byName["link"]?.kind == .symlink)
        let e = try await src.lstat(sc.path("link"))
        #expect(e.kind == .symlink)
        #expect(e.name == "link")
        await sc.cleanup()
    }

    /// SFTPKit already refuses "/" and NUL. Newlines are legal on a server, but the transfer layer never
    /// joins such a name onto a path, so both sources hide them the same way.
    @Test func namesWithControlCharactersAreHiddenLikeOnTheLocalSide() async throws {
        let sc = try await Scratch.make()
        let src = RemoteSource(session: sc.session, displayName: "test")
        try await sc.session.touch(sc.path("fine.txt"))
        try await sc.session.touch(sc.path("bad\nname"))
        try await sc.session.touch(sc.path("bad\rname"))
        #expect(try await src.list(sc.base).map(\.name) == ["fine.txt"])
        await sc.cleanup()
    }

    @Test func homeExistsRenameRemove() async throws {
        let sc = try await Scratch.make()
        let src = RemoteSource(session: sc.session, displayName: "test")
        #expect(try await src.homeDirectory() == "/home/tester")
        try await src.mkdir(sc.path("d"))
        #expect(try await src.exists(sc.path("d")))
        try await src.rename(sc.path("d"), to: sc.path("e"))
        #expect(try await !src.exists(sc.path("d")))
        try await src.removeDirectory(sc.path("e"))
        try await sc.session.touch(sc.path("f"))
        try await src.removeFile(sc.path("f"))
        #expect(try await src.list(sc.base).isEmpty)
        await sc.cleanup()
    }

    @Test func removeRecursiveDeletesTree() async throws {
        let sc = try await Scratch.make()
        let src = RemoteSource(session: sc.session, displayName: "test")
        try await src.mkdir(sc.path("t"))
        try await src.mkdir(sc.path("t/u"))
        try await sc.session.touch(sc.path("t/u/f"))
        try await src.removeRecursive(sc.path("t"))
        #expect(try await !src.exists(sc.path("t")))
        await sc.cleanup()
    }

    /// The remover is a recorder, so nothing is ever deleted on the server whatever the guard decides.
    @Test func dangerousPathsNeverReachTheRemover() async throws {
        let sc = try await Scratch.make()
        let rec = RemoverRecorder()
        let src = RemoteSource(session: sc.session, displayName: "test") { rec.record($0) }
        for bad in ["/", "/home", "/home/tester", "/home/tester/", "/tmp", "relative", "..", "/home/tester/../x"] {
            await #expect(throws: SFTPError.local("refusing to delete \(bad)")) { try await src.removeRecursive(bad) }
        }
        #expect(rec.paths.isEmpty, "a refused path reached the remover: \(rec.paths)")
        try await src.removeRecursive("/home/tester/data/t-ok")
        #expect(rec.paths == ["/home/tester/data/t-ok"])
        await sc.cleanup()
    }
}
