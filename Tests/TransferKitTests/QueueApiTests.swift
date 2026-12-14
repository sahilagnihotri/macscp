import Testing
import Foundation
import SFTPKit
import TestSupport
@testable import TransferKit

@Suite(.serialized) struct QueueApiTests {
    @Test func aSymlinkSelectedAsAFolderIsRefusedAndNothingIsCreated() async throws {
        let f = try await QueueFixture.make(maxConcurrent: 1)
        try FileManager.default.createDirectory(at: f.local.url("realdir"), withIntermediateDirectories: false)
        _ = try f.local.write("realdir/inner.txt", Data("x".utf8))
        try FileManager.default.createSymbolicLink(atPath: f.local.url("dirln").path, withDestinationPath: f.local.url("realdir").path)
        let req = TransferRequest(direction: .upload, localPath: f.local.url("dirln").path,
                                  remotePath: f.remote.path("dirln"), isDirectory: true)
        let ids = await f.queue.enqueue([req])
        try await waitIdle(f.queue)
        guard case .failed(let m)? = await f.queue.job(ids[0])?.state else { Issue.record("expected failed"); return }
        #expect(m.contains("symbolic link"))
        #expect(try await !f.remote.session.exists(f.remote.path("dirln")))
        await f.cleanup()
    }

    @Test func setPolicyChangesWhatHappensToLaterConflicts() async throws {
        let f = try await QueueFixture.make(maxConcurrent: 1, policy: .skip)
        _ = try f.local.write("a", Data("new".utf8))
        try await f.remote.session.upload(local: f.local.write("seed", Data("old".utf8)), to: f.remote.path("a"))
        let first = await f.queue.enqueue([f.upload("a")])
        try await waitIdle(f.queue)
        guard case .skipped? = await f.queue.job(first[0])?.state else { Issue.record("expected skipped"); return }
        #expect(try await remoteContent(f, "a") == Data("old".utf8))

        await f.queue.setPolicy(.overwrite)
        let second = await f.queue.enqueue([f.upload("a")])
        try await waitIdle(f.queue)
        #expect(await f.queue.job(second[0])?.state == .done)
        #expect(try await remoteContent(f, "a") == Data("new".utf8))
        await f.cleanup()
    }

    @Test func waitUntilIdleReturnsOnlyWhenTheWorkIsDone() async throws {
        let f = try await QueueFixture.make(maxConcurrent: 1)
        let data = randomData(20_000_000)
        _ = try f.local.write("big", data)
        let ids = await f.queue.enqueue([f.upload("big")])
        await f.queue.waitUntilIdle()
        #expect(await f.queue.job(ids[0])?.state == .done, "waitUntilIdle returned while the job was unfinished")
        #expect(try await remoteContent(f, "big") == data)
        await f.queue.waitUntilIdle()   // already idle: returns at once
        await f.cleanup()
    }
}
