import Testing
import Foundation
import SFTPKit
import TestSupport
@testable import FileSystemKit

/// Records what would be deleted, and deletes nothing.
final class RemoverRecorder: @unchecked Sendable {
    private let lock = NSLock()
    private var _paths: [String] = []
    func record(_ p: String) { lock.lock(); _paths.append(p); lock.unlock() }
    var paths: [String] { lock.lock(); defer { lock.unlock() }; return _paths }
}

@Suite(.serialized) struct LocalSourceTests {
    @Test func listsWithKindsSizesAndTimes() async throws {
        let l = try LocalScratch.make(); defer { l.cleanup() }
        let when = Date(timeIntervalSince1970: 1_500_000_000)
        let f = try l.write("file.txt", Data(repeating: 1, count: 1234))
        try FileManager.default.setAttributes([.modificationDate: when, .posixPermissions: 0o640], ofItemAtPath: f.path)
        try FileManager.default.createDirectory(at: l.url("dir"), withIntermediateDirectories: false)
        try FileManager.default.createSymbolicLink(atPath: l.url("link").path, withDestinationPath: "file.txt")
        let src = LocalSource()
        let entries = try await src.list(l.dir.path)
        let byName = Dictionary(uniqueKeysWithValues: entries.map { ($0.name, $0) })
        #expect(Set(byName.keys) == ["file.txt", "dir", "link"])
        #expect(byName["file.txt"]?.kind == .file)
        #expect(byName["file.txt"]?.size == 1234)
        #expect(byName["file.txt"]?.permissions == 0o640)
        #expect(byName["file.txt"]?.modified == when)
        #expect(byName["dir"]?.kind == .directory)
        #expect(byName["link"]?.kind == .symlink, "a symlink is reported as a link, never followed")
    }

    @Test func namesWithControlCharactersAreHiddenLikeOnTheRemoteSide() async throws {
        let l = try LocalScratch.make(); defer { l.cleanup() }
        _ = try l.write("fine.txt", Data())
        _ = try l.write("bad\nname", Data())
        #expect(try await LocalSource().list(l.dir.path).map(\.name) == ["fine.txt"])
    }

    @Test func lstatDoesNotFollowSymlinks() async throws {
        let l = try LocalScratch.make(); defer { l.cleanup() }
        _ = try l.write("target", Data(repeating: 1, count: 10))
        try FileManager.default.createSymbolicLink(atPath: l.url("ln").path, withDestinationPath: "target")
        let e = try await LocalSource().lstat(l.url("ln").path)
        #expect(e.kind == .symlink)
        #expect(e.name == "ln")
    }

    @Test func existsMkdirRenameRemove() async throws {
        let l = try LocalScratch.make(); defer { l.cleanup() }
        let src = LocalSource()
        let d = l.url("d").path
        #expect(try await !src.exists(d))
        try await src.mkdir(d)
        #expect(try await src.exists(d))
        try await src.rename(d, to: l.url("e").path)
        #expect(try await !src.exists(d))
        #expect(try await src.exists(l.url("e").path))
        try await src.removeDirectory(l.url("e").path)
        let f = try l.write("f", Data())
        try await src.removeFile(f.path)
        #expect(l.contents.isEmpty)
    }

    @Test func existsIsFalseForNotADirectoryParent() async throws {
        let l = try LocalScratch.make(); defer { l.cleanup() }
        let f = try l.write("f", Data())
        #expect(try await !LocalSource().exists(f.path + "/child"))
    }

    @Test func brokenSymlinkStillExists() async throws {
        let l = try LocalScratch.make(); defer { l.cleanup() }
        try FileManager.default.createSymbolicLink(atPath: l.url("dangling").path, withDestinationPath: "nowhere")
        #expect(try await LocalSource().exists(l.url("dangling").path), "exists uses lstat, so a dangling link counts")
    }

    @Test func errorsAreTyped() async throws {
        let l = try LocalScratch.make(); defer { l.cleanup() }
        let src = LocalSource()
        await #expect(throws: SFTPError.noSuchFile(l.url("nope").path)) { _ = try await src.list(l.url("nope").path) }
        await #expect(throws: SFTPError.noSuchFile(l.url("nope").path)) { _ = try await src.lstat(l.url("nope").path) }
        try await src.mkdir(l.url("d").path)
        await #expect(throws: SFTPError.alreadyExists(l.url("d").path)) { try await src.mkdir(l.url("d").path) }
        _ = try l.write("d/inner", Data())
        await #expect(throws: SFTPError.alreadyExists(l.url("d").path)) { try await src.removeDirectory(l.url("d").path) }
        try FileManager.default.setAttributes([.posixPermissions: 0o000], ofItemAtPath: l.url("d").path)
        defer { try? FileManager.default.setAttributes([.posixPermissions: 0o755], ofItemAtPath: l.url("d").path) }
        await #expect(throws: SFTPError.permissionDenied(l.url("d").path)) { _ = try await src.list(l.url("d").path) }
    }

    @Test func removeRecursiveDeletesTheTreeButNeverFollowsSymlinks() async throws {
        let l = try LocalScratch.make(); defer { l.cleanup() }
        let victim = try l.write("victim.txt", Data("keep me".utf8))
        let outsideDir = l.url("outside")
        try FileManager.default.createDirectory(at: outsideDir, withIntermediateDirectories: false)
        let inner = try l.write("outside/important", Data("keep me too".utf8))
        let tree = l.url("tree")
        try FileManager.default.createDirectory(at: tree.appendingPathComponent("sub/deeper"), withIntermediateDirectories: true)
        _ = try l.write("tree/a", Data(repeating: 1, count: 5))
        _ = try l.write("tree/sub/deeper/b", Data(repeating: 2, count: 5))
        try FileManager.default.createSymbolicLink(atPath: tree.appendingPathComponent("link-to-file").path, withDestinationPath: victim.path)
        try FileManager.default.createSymbolicLink(atPath: tree.appendingPathComponent("sub/link-to-dir").path, withDestinationPath: outsideDir.path)
        try await LocalSource(home: "/nonexistent-home").removeRecursive(tree.path)
        #expect(!FileManager.default.fileExists(atPath: tree.path))
        #expect(FileManager.default.fileExists(atPath: victim.path), "a symlinked file must survive")
        #expect(FileManager.default.fileExists(atPath: inner.path), "a symlinked directory must not be descended into")
    }

    @Test func removeRecursiveOfMissingPathIsNoSuchFile() async throws {
        let l = try LocalScratch.make(); defer { l.cleanup() }
        await #expect(throws: SFTPError.noSuchFile(l.url("gone").path)) {
            try await LocalSource(home: "/nonexistent-home").removeRecursive(l.url("gone").path)
        }
    }

    /// The remover is a recorder, so nothing is ever deleted whatever the guard decides.
    @Test func dangerousPathsNeverReachTheRemover() async throws {
        let rec = RemoverRecorder()
        let src = LocalSource(home: "/Users/someone") { rec.record($0) }
        for bad in ["/", "/Users", "/Users/someone", "/Users/someone/", "/tmp", "relative", "", "..", "/Users/someone/../x", "/a/./b"] {
            await #expect(throws: SFTPError.local("refusing to delete \(bad)")) { try await src.removeRecursive(bad) }
        }
        #expect(rec.paths.isEmpty, "a refused path reached the remover: \(rec.paths)")
    }

    @Test func safePathReachesTheRemoverExactlyOnce() async throws {
        let l = try LocalScratch.make(); defer { l.cleanup() }
        _ = try l.write("f", Data())
        let rec = RemoverRecorder()
        let src = LocalSource(home: "/Users/someone") { rec.record($0) }
        try await src.removeRecursive(l.url("f").path)
        #expect(rec.paths == [l.url("f").path])
        #expect(FileManager.default.fileExists(atPath: l.url("f").path), "the recorder deletes nothing")
    }
}
