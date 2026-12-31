import Testing
import Foundation
import SFTPKit
import TestSupport
@testable import TransferKit

@Suite(.serialized) struct QueueFolderTests {
    /// Builds top/{a.txt, sub/{b.bin, deeper/c.txt}, empty/, link -> ../secret.txt} locally.
    private func buildLocalTree(_ l: LocalScratch) throws -> (files: [String: Data], secret: Data) {
        let fm = FileManager.default
        let secret = Data("do not upload me".utf8)
        _ = try l.write("secret.txt", secret)
        try fm.createDirectory(at: l.url("top/sub/deeper"), withIntermediateDirectories: true)
        try fm.createDirectory(at: l.url("top/empty"), withIntermediateDirectories: true)
        let files: [String: Data] = ["a.txt": randomData(1234), "sub/b.bin": randomData(70_000), "sub/deeper/c.txt": Data("deep".utf8)]
        for (p, d) in files { try d.write(to: l.url("top/" + p)) }
        try fm.createSymbolicLink(atPath: l.url("top/link").path, withDestinationPath: l.url("secret.txt").path)
        try fm.createSymbolicLink(atPath: l.url("top/sub/dirlink").path, withDestinationPath: l.dir.path)
        return (files, secret)
    }

    /// Every path under `root`, relative, with "/" suffix for directories.
    private func remoteTree(_ f: QueueFixture, _ root: String) async throws -> Set<String> {
        var out: Set<String> = []
        func walk(_ dir: String, _ prefix: String) async throws {
            for e in try await f.remote.session.list(dir) {
                if e.isDirectory { out.insert(prefix + e.name + "/"); try await walk(dir + "/" + e.name, prefix + e.name + "/") }
                else { out.insert(prefix + e.name) }
            }
        }
        try await walk(root, "")
        return out
    }

    @Test func uploadsAFolderTreeAndSkipsSymlinks() async throws {
        let f = try await QueueFixture.make(maxConcurrent: 2)
        let (files, _) = try buildLocalTree(f.local)
        let ids = await f.queue.enqueue([TransferRequest(direction: .upload, localPath: f.local.url("top").path,
                                                         remotePath: f.remote.path("top"), isDirectory: true)])
        try await waitIdle(f.queue)
        #expect(await f.queue.job(ids[0])?.state == .done)
        let tree = try await remoteTree(f, f.remote.path("top"))
        #expect(tree == ["a.txt", "sub/", "sub/b.bin", "sub/deeper/", "sub/deeper/c.txt", "empty/"],
                "symlinks must not appear, the empty folder must: \(tree.sorted())")
        for (p, d) in files { #expect(try await remoteContent(f, "top/" + p) == d, "\(p) differs") }
        let skipped = await f.queue.snapshot().filter { if case .skipped = $0.state { return true }; return false }
        #expect(Set(skipped.map(\.name)) == ["link", "dirlink"])
        for j in skipped { #expect(j.state == .skipped("symbolic link, not followed")) }
        #expect(try await !f.remote.session.exists(f.remote.path("secret.txt")))
        #expect(await f.queue.refusedTransitions == 0)
        await f.cleanup()
    }

    @Test func downloadsAFolderTreeAndSkipsRemoteSymlinks() async throws {
        let f = try await QueueFixture.make(maxConcurrent: 2)
        let s = f.remote.session
        try await s.mkdir(f.remote.path("top")); try await s.mkdir(f.remote.path("top/sub")); try await s.mkdir(f.remote.path("top/empty"))
        let data = randomData(5000)
        let seed = f.local.url("seed"); try data.write(to: seed)
        try await s.upload(local: seed, to: f.remote.path("top/a.bin"))
        try await s.upload(local: seed, to: f.remote.path("top/sub/b.bin"))
        try await s.symlink(target: "/etc/passwd", at: f.remote.path("top/passwd-link"))
        let dest = f.local.url("out").path
        let ids = await f.queue.enqueue([TransferRequest(direction: .download, localPath: dest,
                                                         remotePath: f.remote.path("top"), isDirectory: true)])
        try await waitIdle(f.queue)
        #expect(await f.queue.job(ids[0])?.state == .done)
        let fm = FileManager.default
        #expect(try Data(contentsOf: URL(fileURLWithPath: dest + "/a.bin")) == data)
        #expect(try Data(contentsOf: URL(fileURLWithPath: dest + "/sub/b.bin")) == data)
        var isDir: ObjCBool = false
        #expect(fm.fileExists(atPath: dest + "/empty", isDirectory: &isDir) && isDir.boolValue)
        #expect(!fm.fileExists(atPath: dest + "/passwd-link"))
        #expect((try? fm.destinationOfSymbolicLink(atPath: dest + "/passwd-link")) == nil)
        let skipped = await f.queue.snapshot().filter { if case .skipped = $0.state { return true }; return false }
        #expect(skipped.map(\.name) == ["passwd-link"])
        await f.cleanup()
    }

    @Test func mergesIntoAnExistingFolderWithoutTouchingOtherFiles() async throws {
        let f = try await QueueFixture.make(maxConcurrent: 1, policy: .overwrite)
        let fm = FileManager.default
        try fm.createDirectory(at: f.local.url("top"), withIntermediateDirectories: true)
        _ = try f.local.write("top/new.txt", Data("new".utf8))
        try await f.remote.session.mkdir(f.remote.path("top"))
        let keep = f.local.url("keep"); try Data("keep".utf8).write(to: keep)
        try await f.remote.session.upload(local: keep, to: f.remote.path("top/keep.txt"))
        let ids = await f.queue.enqueue([TransferRequest(direction: .upload, localPath: f.local.url("top").path,
                                                         remotePath: f.remote.path("top"), isDirectory: true)])
        try await waitIdle(f.queue)
        #expect(await f.queue.job(ids[0])?.state == .done)
        #expect(try await remoteContent(f, "top/keep.txt") == Data("keep".utf8))
        #expect(try await remoteContent(f, "top/new.txt") == Data("new".utf8))
        await f.cleanup()
    }

    @Test func fileConflictsInsideAFolderFollowThePolicy() async throws {
        let f = try await QueueFixture.make(maxConcurrent: 1, policy: .skip)
        try FileManager.default.createDirectory(at: f.local.url("top"), withIntermediateDirectories: true)
        _ = try f.local.write("top/x.txt", Data("NEW".utf8)); _ = try f.local.write("top/y.txt", Data("NEW".utf8))
        try await f.remote.session.mkdir(f.remote.path("top"))
        let old = f.local.url("old"); try Data("OLD".utf8).write(to: old)
        try await f.remote.session.upload(local: old, to: f.remote.path("top/x.txt"))
        _ = await f.queue.enqueue([TransferRequest(direction: .upload, localPath: f.local.url("top").path,
                                                   remotePath: f.remote.path("top"), isDirectory: true)])
        try await waitIdle(f.queue)
        #expect(try await remoteContent(f, "top/x.txt") == Data("OLD".utf8), "skipped")
        #expect(try await remoteContent(f, "top/y.txt") == Data("NEW".utf8), "no clash, uploaded")
        await f.cleanup()
    }

    @Test func aFileInPlaceOfTheDestinationFolderFailsTheFolder() async throws {
        let f = try await QueueFixture.make(maxConcurrent: 1)
        try FileManager.default.createDirectory(at: f.local.url("top"), withIntermediateDirectories: true)
        _ = try f.local.write("top/x.txt", Data("x".utf8))
        let blocker = f.local.url("blocker"); try Data("b".utf8).write(to: blocker)
        try await f.remote.session.upload(local: blocker, to: f.remote.path("top"))
        let ids = await f.queue.enqueue([TransferRequest(direction: .upload, localPath: f.local.url("top").path,
                                                         remotePath: f.remote.path("top"), isDirectory: true)])
        try await waitIdle(f.queue)
        guard case .failed(let m)? = await f.queue.job(ids[0])?.state else { Issue.record("expected failed"); return }
        #expect(m.contains("already exists"))
        #expect(await f.queue.snapshot().count == 1, "no children were queued")
        await f.cleanup()
    }

    @Test func aSymlinkSelectedDirectlyIsRefused() async throws {
        let f = try await QueueFixture.make(maxConcurrent: 1)
        _ = try f.local.write("real", Data("x".utf8))
        try FileManager.default.createSymbolicLink(atPath: f.local.url("ln").path, withDestinationPath: f.local.url("real").path)
        let ids = await f.queue.enqueue([f.upload("ln")])
        try await waitIdle(f.queue)
        guard case .failed(let m)? = await f.queue.job(ids[0])?.state else { Issue.record("expected failed"); return }
        #expect(m.contains("symbolic link"))
        #expect(try await !f.remote.session.exists(f.remote.path("ln")))
        await f.cleanup()
    }
}
