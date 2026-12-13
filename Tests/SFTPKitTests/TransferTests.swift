import Testing
import Foundation
import Darwin
@testable import SFTPKit

/// Local scratch directory, removed by cleanup().
struct LocalScratch {
    let dir: URL
    static func make() throws -> LocalScratch {
        let d = URL(fileURLWithPath: testTemporaryDirectory()).appendingPathComponent("macscp-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: d, withIntermediateDirectories: true)
        return LocalScratch(dir: d)
    }
    func url(_ name: String) -> URL { dir.appendingPathComponent(name) }
    func write(_ name: String, _ data: Data) throws -> URL { let u = url(name); try data.write(to: u); return u }
    func cleanup() { try? FileManager.default.removeItem(at: dir) }
    var contents: [String] { (try? FileManager.default.contentsOfDirectory(atPath: dir.path)) ?? [] }
}

func randomData(_ count: Int) -> Data {
    var g = SystemRandomNumberGenerator()
    return Data((0..<count).map { _ in UInt8.random(in: 0...255, using: &g) })
}

final class Counter: @unchecked Sendable {
    private let lock = NSLock()
    private var _values: [Int64] = []
    func add(_ v: Int64) { lock.lock(); _values.append(v); lock.unlock() }
    var values: [Int64] { lock.lock(); defer { lock.unlock() }; return _values }
}

@Suite(.serialized) struct TransferTests {
    @Test func smallRoundTrip() async throws {
        let sc = try await Scratch.make(); let l = try LocalScratch.make()
        let data = randomData(100_000)
        let src = try l.write("src.bin", data)
        try await sc.session.upload(local: src, to: sc.path("f.bin"))
        #expect(try await sc.session.stat(sc.path("f.bin")).size == 100_000)
        let dst = l.url("dst.bin")
        try await sc.session.download(remote: sc.path("f.bin"), to: dst)
        #expect(try Data(contentsOf: dst) == data)
        #expect(Set(try await sc.session.list(sc.base).map(\.name)) == ["f.bin"], "no part file left behind")
        #expect(!l.contents.contains { $0.hasSuffix(partSuffix) })
        await sc.cleanup(); l.cleanup()
    }

    @Test func emptyFileRoundTrip() async throws {
        let sc = try await Scratch.make(); let l = try LocalScratch.make()
        let src = try l.write("empty", Data())
        try await sc.session.upload(local: src, to: sc.path("empty"))
        try await sc.session.download(remote: sc.path("empty"), to: l.url("empty2"))
        #expect(try Data(contentsOf: l.url("empty2")).isEmpty)
        await sc.cleanup(); l.cleanup()
    }

    @Test func largeFileWithMonotonicProgress() async throws {
        let sc = try await Scratch.make(); let l = try LocalScratch.make()
        let data = randomData(20_000_000)
        let src = try l.write("big", data)
        let ups = Counter()
        try await sc.session.upload(local: src, to: sc.path("big")) { d, t in ups.add(d); #expect(t == 20_000_000); return true }
        let seen = ups.values
        #expect(seen == seen.sorted() && seen.last == 20_000_000, "progress must be monotonic and end at total")
        try await sc.session.download(remote: sc.path("big"), to: l.url("big2"))
        #expect(try Data(contentsOf: l.url("big2")) == data)
        await sc.cleanup(); l.cleanup()
    }

    @Test func cancelledUploadKeepsPartAndResumeCompletes() async throws {
        let sc = try await Scratch.make(); let l = try LocalScratch.make()
        let data = randomData(5_000_000)
        let src = try l.write("src", data)
        await #expect(throws: SFTPError.cancelled) {
            try await sc.session.upload(local: src, to: sc.path("f")) { done, _ in done < 1_000_000 }
        }
        #expect(try await sc.session.exists(sc.path("f")) == false, "final name must not exist after a cancel")
        let partSize = try await sc.session.stat(sc.path("f" + partSuffix)).size
        #expect(partSize >= 1_000_000 && partSize < 5_000_000)
        let first = Counter()
        try await sc.session.upload(local: src, to: sc.path("f"), resume: true) { d, _ in first.add(d); return true }
        #expect(first.values.first == Int64(partSize), "resume must start at the part file size, not zero")
        try await sc.session.download(remote: sc.path("f"), to: l.url("back"))
        #expect(try Data(contentsOf: l.url("back")) == data)
        #expect(try await sc.session.exists(sc.path("f" + partSuffix)) == false)
        await sc.cleanup(); l.cleanup()
    }

    @Test func cancelledDownloadKeepsPartAndResumeCompletes() async throws {
        let sc = try await Scratch.make(); let l = try LocalScratch.make()
        let data = randomData(5_000_000)
        try await sc.session.upload(local: try l.write("src", data), to: sc.path("f"))
        let dst = l.url("dst")
        await #expect(throws: SFTPError.cancelled) {
            try await sc.session.download(remote: sc.path("f"), to: dst) { done, _ in done < 1_000_000 }
        }
        #expect(!FileManager.default.fileExists(atPath: dst.path))
        let partSize = (try FileManager.default.attributesOfItem(atPath: dst.path + partSuffix)[.size] as! NSNumber).int64Value
        #expect(partSize >= 1_000_000 && partSize < 5_000_000)
        let first = Counter()
        try await sc.session.download(remote: sc.path("f"), to: dst, resume: true) { d, _ in first.add(d); return true }
        #expect(first.values.first == partSize)
        #expect(try Data(contentsOf: dst) == data)
        await sc.cleanup(); l.cleanup()
    }

    @Test func uploadReplacesExistingFileOnlyWithNewContent() async throws {
        let sc = try await Scratch.make(); let l = try LocalScratch.make()
        let v2 = randomData(50_000)
        try await sc.session.upload(local: try l.write("v1", randomData(10_000)), to: sc.path("f"))
        try await sc.session.upload(local: try l.write("v2", v2), to: sc.path("f"))
        try await sc.session.download(remote: sc.path("f"), to: l.url("out"))
        #expect(try Data(contentsOf: l.url("out")) == v2)
        await sc.cleanup(); l.cleanup()
    }

    @Test func droppedConnectionFailsCleanlyAndAnotherSessionCanResume() async throws {
        let sc = try await Scratch.make(); let l = try LocalScratch.make()
        let data = randomData(8_000_000)
        let src = try l.write("src", data)
        let fd = await sc.session.socketDescriptor
        do {
            try await sc.session.upload(local: src, to: sc.path("f")) { done, _ in
                if done > 1_000_000 { shutdown(fd, SHUT_RDWR) }
                return true
            }
            Issue.record("upload must fail when the connection is cut")
        } catch let e as SFTPError {
            #expect(e != .cancelled)
        }
        await sc.session.disconnect()
        let again = try await TestServer.connected()
        #expect(try await again.exists(sc.path("f")) == false, "final name must not exist after a drop")
        try await again.upload(local: src, to: sc.path("f"), resume: true)
        try await again.download(remote: sc.path("f"), to: l.url("back"))
        #expect(try Data(contentsOf: l.url("back")) == data)
        try? await again.removeRecursive(sc.base); await again.disconnect(); l.cleanup()
    }

    @Test func errorsAreTyped() async throws {
        let sc = try await Scratch.make(); let l = try LocalScratch.make()
        await #expect(throws: SFTPError.noSuchFile(sc.path("nope"))) {
            try await sc.session.download(remote: sc.path("nope"), to: l.url("x"))
        }
        #expect(l.contents.isEmpty, "a failed download must leave no files")
        try await sc.session.mkdir(sc.path("d"))
        await #expect(throws: SFTPError.self) { try await sc.session.download(remote: sc.path("d"), to: l.url("y")) }
        try await sc.session.mkdir(sc.path("locked"))
        try await sc.session.chmod(sc.path("locked"), mode: 0o500)
        let src = try l.write("src", randomData(10))
        await #expect(throws: SFTPError.permissionDenied(sc.path("locked/f" + partSuffix))) {
            try await sc.session.upload(local: src, to: sc.path("locked/f"))
        }
        await #expect(throws: SFTPError.self) { try await sc.session.upload(local: l.url("missing"), to: sc.path("z")) }
        await sc.cleanup(); l.cleanup()
    }

    @Test func uploadingADirectoryIsRefusedAndCreatesNothingRemote() async throws {
        let sc = try await Scratch.make(); let l = try LocalScratch.make()
        let dir = l.url("adir")
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        await #expect(throws: SFTPError.local("\(dir.path) is not a regular file")) {
            try await sc.session.upload(local: dir, to: sc.path("d"))
        }
        #expect(try await sc.session.list(sc.base).isEmpty, "a refused upload must leave no part file")
        await sc.cleanup(); l.cleanup()
    }

    @Test func timestampsAndModesAreKept() async throws {
        let sc = try await Scratch.make(); let l = try LocalScratch.make()
        let when = Date(timeIntervalSince1970: 1_500_000_000)
        let src = try l.write("src", randomData(1000))
        try FileManager.default.setAttributes([.modificationDate: when, .posixPermissions: 0o640], ofItemAtPath: src.path)
        try await sc.session.upload(local: src, to: sc.path("f"))
        let e = try await sc.session.stat(sc.path("f"))
        #expect(e.modified == when && e.permissions == 0o640)
        try await sc.session.download(remote: sc.path("f"), to: l.url("back"))
        let back = try FileManager.default.attributesOfItem(atPath: l.url("back").path)[.modificationDate] as? Date
        #expect(back == when)
        try await sc.session.upload(local: src, to: sc.path("g"), preserveTimestamp: false)
        #expect(try await sc.session.stat(sc.path("g")).modified != when)
        await sc.cleanup(); l.cleanup()
    }

    /// A symlink planted at the predictable part path must never be written through, fresh or resumed.
    @Test func plantedLocalSymlinkAtPartPathIsNeverFollowed() async throws {
        let sc = try await Scratch.make(); let l = try LocalScratch.make()
        let data = randomData(5000)
        try await sc.session.upload(local: try l.write("src", data), to: sc.path("f"))
        let victim = try l.write("victim", Data("precious".utf8))
        for resume in [false, true] {
            let dst = l.url("dst-\(resume)")
            try FileManager.default.createSymbolicLink(atPath: dst.path + partSuffix, withDestinationPath: victim.path)
            try await sc.session.download(remote: sc.path("f"), to: dst, resume: resume)
            #expect(try Data(contentsOf: victim) == Data("precious".utf8), "victim was written through the symlink (resume=\(resume))")
            #expect(try Data(contentsOf: dst) == data)
        }
        await sc.cleanup(); l.cleanup()
    }

    @Test func plantedRemoteSymlinkAtPartPathIsNeverFollowed() async throws {
        let sc = try await Scratch.make(); let l = try LocalScratch.make()
        let data = randomData(5000)
        let src = try l.write("src", data)
        try await sc.session.upload(local: try l.write("victim-src", Data("precious".utf8)), to: sc.path("victim"))
        for (i, resume) in [false, true].enumerated() {
            let target = sc.path("g\(i)")
            try await sc.session.symlink(target: sc.path("victim"), at: target + partSuffix)
            try await sc.session.upload(local: src, to: target, resume: resume)
            try await sc.session.download(remote: sc.path("victim"), to: l.url("victim-back-\(i)"))
            #expect(try Data(contentsOf: l.url("victim-back-\(i)")) == Data("precious".utf8), "remote victim written through symlink (resume=\(resume))")
            try await sc.session.download(remote: target, to: l.url("g-back-\(i)"))
            #expect(try Data(contentsOf: l.url("g-back-\(i)")) == data)
        }
        await sc.cleanup(); l.cleanup()
    }

    @Test func downloadedFileIsNotLeftPrivateOnly() async throws {
        let sc = try await Scratch.make(); let l = try LocalScratch.make()
        try await sc.session.upload(local: try l.write("src", randomData(100)), to: sc.path("f"))
        try await sc.session.chmod(sc.path("f"), mode: 0o644)
        try await sc.session.download(remote: sc.path("f"), to: l.url("out"))
        let mode = (try FileManager.default.attributesOfItem(atPath: l.url("out").path)[.posixPermissions] as! NSNumber).intValue
        #expect(mode == 0o644, "got \(String(mode, radix: 8))")
        await sc.cleanup(); l.cleanup()
    }

    /// A hard link planted at the part path (to a file the user owns) must not be resumed into.
    @Test func plantedLocalHardlinkAtPartPathIsNeverWrittenThrough() async throws {
        let sc = try await Scratch.make(); let l = try LocalScratch.make()
        let data = randomData(5000)
        try await sc.session.upload(local: try l.write("src", data), to: sc.path("f"))
        let victim = try l.write("victim", Data("precious".utf8))
        let dst = l.url("dst")
        #expect(Darwin.link(victim.path, dst.path + partSuffix) == 0, "test setup: hard link")
        try await sc.session.download(remote: sc.path("f"), to: dst, resume: true)
        #expect(try Data(contentsOf: victim) == Data("precious".utf8), "victim was written through the hard link")
        #expect(try Data(contentsOf: dst) == data)
        await sc.cleanup(); l.cleanup()
    }
}
