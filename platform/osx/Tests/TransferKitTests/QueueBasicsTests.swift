import Testing
import Foundation
import SFTPKit
import TestSupport
@testable import TransferKit

/// Reads a remote file through the fixture's own session.
func remoteContent(_ f: QueueFixture, _ name: String) async throws -> Data {
    let tmp = f.local.url("readback-\(UUID().uuidString)")
    try await f.remote.session.download(remote: f.remote.path(name), to: tmp)
    defer { try? FileManager.default.removeItem(at: tmp) }
    return try Data(contentsOf: tmp)
}

@Suite(.serialized) struct QueueBasicsTests {
    @Test func uploadsAndDownloadsAFile() async throws {
        let f = try await QueueFixture.make()
        let data = randomData(300_000)
        _ = try f.local.write("a.bin", data)
        let ids = await f.queue.enqueue([f.upload("a.bin")])
        try await waitIdle(f.queue)
        let up = try #require(await f.queue.job(ids[0]))
        #expect(up.state == .done)
        #expect(up.bytesDone == 300_000 && up.totalBytes == 300_000)
        #expect(up.fractionDone == 1)
        #expect(try await remoteContent(f, "a.bin") == data)

        let back = await f.queue.enqueue([TransferRequest(direction: .download, localPath: f.local.url("back.bin").path,
                                                          remotePath: f.remote.path("a.bin"))])
        try await waitIdle(f.queue)
        #expect(await f.queue.job(back[0])?.state == .done)
        #expect(try Data(contentsOf: f.local.url("back.bin")) == data)
        #expect(Set(try await f.remote.session.list(f.remote.base).map(\.name)) == ["a.bin"], "no part file left behind")
        #expect(await f.queue.refusedTransitions == 0)
        await f.cleanup()
    }

    @Test func neverRunsMoreThanMaxConcurrent() async throws {
        let f = try await QueueFixture.make(maxConcurrent: 2)
        let log = await EventLog(f.queue)
        for i in 0..<6 { _ = try f.local.write("f\(i)", randomData(2_000_000)) }
        let ids = await f.queue.enqueue((0..<6).map { f.upload("f\($0)") })
        try await waitIdle(f.queue)
        for id in ids { #expect(await f.queue.job(id)?.state == .done) }
        #expect(log.maxConcurrentRunning == 2, "two workers must overlap, and never three")
        #expect(f.provider.made <= 2, "one session per worker, reused across jobs: \(f.provider.made)")
        log.stop()
        await f.cleanup()
    }

    @Test func oneWorkerRunsJobsInOrder() async throws {
        let f = try await QueueFixture.make(maxConcurrent: 1)
        let log = await EventLog(f.queue)
        for i in 0..<4 { _ = try f.local.write("f\(i)", randomData(50_000)) }
        let ids = await f.queue.enqueue((0..<4).map { f.upload("f\($0)") })
        try await waitIdle(f.queue)
        var started: [UUID] = []
        for case .changed(let j) in log.events where j.state == .running && !started.contains(j.id) { started.append(j.id) }
        #expect(started == ids)
        #expect(log.maxConcurrentRunning == 1)
        #expect(f.provider.made == 1)
        log.stop()
        await f.cleanup()
    }

    @Test func idleQueueHoldsNoConnections() async throws {
        let f = try await QueueFixture.make(maxConcurrent: 1)
        _ = try f.local.write("a", randomData(1000))
        _ = await f.queue.enqueue([f.upload("a")])
        try await waitIdle(f.queue)
        try await Task.sleep(for: .milliseconds(200))
        // A second batch needs a new session, because the worker let go of the first when it ran dry.
        _ = try f.local.write("b", randomData(1000))
        _ = await f.queue.enqueue([f.upload("b")])
        try await waitIdle(f.queue)
        #expect(f.provider.made == 2)
        await f.cleanup()
    }

    @Test func progressEventsCarrySpeedAndTotals() async throws {
        let f = try await QueueFixture.make(maxConcurrent: 1)
        let log = await EventLog(f.queue)
        _ = try f.local.write("big", randomData(8_000_000))
        let ids = await f.queue.enqueue([f.upload("big")])
        try await waitIdle(f.queue)
        let running = log.events.compactMap { e -> TransferJob? in
            if case .changed(let j) = e, j.id == ids[0], j.state == .running, j.bytesDone > 0 { return j }
            return nil
        }
        #expect(!running.isEmpty, "no progress events were published")
        #expect(running.allSatisfy { $0.totalBytes == 8_000_000 })
        #expect(running.map(\.bytesDone) == running.map(\.bytesDone).sorted(), "progress never goes backwards")
        #expect(running.contains { $0.bytesPerSecond > 0 })
        log.stop()
        await f.cleanup()
    }

    @Test func pausedQueuedJobDoesNotRunUntilResumed() async throws {
        let f = try await QueueFixture.make(maxConcurrent: 1)
        _ = try f.local.write("first", randomData(6_000_000)); _ = try f.local.write("second", randomData(1000))
        let ids = await f.queue.enqueue([f.upload("first"), f.upload("second")])
        await f.queue.pause(ids[1])
        try await waitForState(f.queue, ids[0]) { $0 == .done }
        #expect(await f.queue.job(ids[1])?.state == .paused)
        #expect(try await !f.remote.session.exists(f.remote.path("second")))
        await f.queue.resume(ids[1])
        try await waitIdle(f.queue)
        #expect(await f.queue.job(ids[1])?.state == .done)
        #expect(await f.queue.refusedTransitions == 0)
        await f.cleanup()
    }

    @Test func removeRefusesActiveJobsAndClearFinishedKeepsTheRest() async throws {
        let f = try await QueueFixture.make(maxConcurrent: 1)
        let log = await EventLog(f.queue)
        _ = try f.local.write("big", randomData(20_000_000)); _ = try f.local.write("small", randomData(10))
        let ids = await f.queue.enqueue([f.upload("small"), f.upload("big")])
        try await waitForState(f.queue, ids[0]) { $0 == .done }
        try await waitForState(f.queue, ids[1]) { $0 == .running }
        #expect(await f.queue.remove(ids[1]) == false, "a running job cannot be removed")
        await f.queue.clearFinished()
        #expect(await f.queue.job(ids[0]) == nil, "finished job cleared")
        #expect(await f.queue.job(ids[1]) != nil, "running job kept")
        await f.queue.cancel(ids[1])
        try await waitForState(f.queue, ids[1]) { $0 == .cancelled }
        #expect(await f.queue.remove(ids[1]) == true)
        try await waitFor("the removed event") { log.events.contains(.removed(ids[1])) }
        log.stop()
        await f.cleanup()
    }

    @Test func shutdownPausesRunningWorkKeepsItsPartAndRefusesNewWork() async throws {
        let f = try await QueueFixture.make(maxConcurrent: 1)
        _ = try f.local.write("big", randomData(30_000_000))
        let ids = await f.queue.enqueue([f.upload("big")])
        try await waitFor("some progress") { (await f.queue.job(ids[0])?.bytesDone ?? 0) > 1_000_000 }
        await f.queue.shutdown()
        #expect(await f.queue.job(ids[0])?.state == .paused)
        let part = try await f.remote.session.lstat(f.remote.path("big" + partSuffix))
        #expect(part.size > 0 && part.size < 30_000_000, "the part file is kept for a later resume")
        #expect(await f.queue.enqueue([f.upload("big")]).isEmpty, "a shut down queue takes no new work")
        await f.cleanup()
    }
}
