import Testing
import Foundation
import SFTPKit
import TestSupport
@testable import TransferKit

@Suite(.serialized) struct QueueResumeTests {
    /// First progress value of the new attempt. A retried job still carries the byte count of the previous
    /// attempt until its first real update, so that stale value is skipped.
    private func firstProgress(after index: Int, of log: EventLog, job id: UUID, carried: Int64) -> Int64? {
        let events = log.events
        guard index < events.count else { return nil }
        for e in events[index...] {
            if case .changed(let j) = e, j.id == id, j.state == .running, j.bytesDone > 0, j.bytesDone != carried { return j.bytesDone }
        }
        return nil
    }

    @Test func cancelledUploadKeepsItsPartAndRetryContinuesFromIt() async throws {
        let f = try await QueueFixture.make(maxConcurrent: 1)
        let log = await EventLog(f.queue)
        let data = randomData(30_000_000)
        _ = try f.local.write("big", data)
        let ids = await f.queue.enqueue([f.upload("big")])
        try await waitFor("some progress") { (await f.queue.job(ids[0])?.bytesDone ?? 0) > 2_000_000 }
        await f.queue.cancel(ids[0])
        try await waitForState(f.queue, ids[0]) { $0 == .cancelled }
        let partSize = Int64(try await f.remote.session.lstat(f.remote.path("big" + partSuffix)).size)
        #expect(partSize > 0 && partSize < 30_000_000)
        #expect(try await !f.remote.session.exists(f.remote.path("big")), "no half file under the real name")

        let mark = log.events.count
        let carried = await f.queue.job(ids[0])?.bytesDone ?? 0
        await f.queue.retry(ids[0])
        try await waitForState(f.queue, ids[0]) { $0 == .done }
        #expect(try await remoteContent(f, "big") == data)
        let first = try #require(firstProgress(after: mark, of: log, job: ids[0], carried: carried))
        #expect(first >= partSize, "restarted at \(first), part was \(partSize): resume did not happen")
        #expect(await f.queue.refusedTransitions == 0)
        log.stop()
        await f.cleanup()
    }

    @Test func pausedDownloadResumesFromItsPart() async throws {
        let f = try await QueueFixture.make(maxConcurrent: 1)
        let log = await EventLog(f.queue)
        let data = randomData(150_000_000)
        let seed = f.local.url("seed"); try data.write(to: seed)
        try await f.remote.session.upload(local: seed, to: f.remote.path("big"))
        try FileManager.default.removeItem(at: seed)
        let ids = await f.queue.enqueue([f.download("big")])
        try await waitFor("some progress") { (await f.queue.job(ids[0])?.bytesDone ?? 0) > 1_000_000 }
        await f.queue.pause(ids[0])
        try await waitForState(f.queue, ids[0]) { $0 == .paused }
        let partURL = f.local.url("big" + partSuffix)
        let partSize = (try FileManager.default.attributesOfItem(atPath: partURL.path)[.size] as? NSNumber)?.int64Value ?? 0
        #expect(partSize > 0 && partSize < 150_000_000)
        #expect(!FileManager.default.fileExists(atPath: f.local.url("big").path))

        let mark = log.events.count
        let carried = await f.queue.job(ids[0])?.bytesDone ?? 0
        await f.queue.resume(ids[0])
        try await waitForState(f.queue, ids[0]) { $0 == .done }
        #expect(try Data(contentsOf: f.local.url("big")) == data)
        let first = try #require(firstProgress(after: mark, of: log, job: ids[0], carried: carried))
        #expect(first >= partSize, "restarted at \(first), part was \(partSize)")
        log.stop()
        await f.cleanup()
    }

    @Test func aChangedUploadSourceRestartsInsteadOfMixingVersions() async throws {
        let f = try await QueueFixture.make(maxConcurrent: 1)
        let v1 = randomData(30_000_000)
        let url = try f.local.write("big", v1)
        let ids = await f.queue.enqueue([f.upload("big")])
        try await waitFor("some progress") { (await f.queue.job(ids[0])?.bytesDone ?? 0) > 2_000_000 }
        await f.queue.cancel(ids[0])
        try await waitForState(f.queue, ids[0]) { $0 == .cancelled }

        // Same size, different bytes, modified after the part file was written.
        let v2 = randomData(30_000_000)
        try v2.write(to: url)
        try FileManager.default.setAttributes([.modificationDate: Date().addingTimeInterval(120)], ofItemAtPath: url.path)
        await f.queue.retry(ids[0])
        try await waitForState(f.queue, ids[0]) { $0 == .done }
        #expect(try await remoteContent(f, "big") == v2, "the result must be the new version only, not old bytes then new")
        await f.cleanup()
    }

    @Test func aChangedDownloadSourceRestartsInsteadOfMixingVersions() async throws {
        let f = try await QueueFixture.make(maxConcurrent: 1)
        let v1 = randomData(150_000_000)
        let seed = f.local.url("seed"); try v1.write(to: seed)
        try await f.remote.session.upload(local: seed, to: f.remote.path("big"))
        let ids = await f.queue.enqueue([f.download("big")])
        try await waitFor("some progress") { (await f.queue.job(ids[0])?.bytesDone ?? 0) > 1_000_000 }
        await f.queue.cancel(ids[0])
        try await waitForState(f.queue, ids[0]) { $0 == .cancelled }

        let v2 = randomData(150_000_000)
        try v2.write(to: seed)
        try FileManager.default.setAttributes([.modificationDate: Date().addingTimeInterval(120)], ofItemAtPath: seed.path)
        try await f.remote.session.upload(local: seed, to: f.remote.path("big"))   // keeps the future mtime
        await f.queue.retry(ids[0])
        try await waitForState(f.queue, ids[0]) { $0 == .done }
        #expect(try Data(contentsOf: f.local.url("big")) == v2)
        await f.cleanup()
    }

    @Test func cancelWhileQueuedNeverStartsTheJob() async throws {
        let f = try await QueueFixture.make(maxConcurrent: 1)
        _ = try f.local.write("first", randomData(6_000_000)); _ = try f.local.write("second", randomData(1000))
        let ids = await f.queue.enqueue([f.upload("first"), f.upload("second")])
        await f.queue.cancel(ids[1])
        try await waitIdle(f.queue)
        #expect(await f.queue.job(ids[1])?.state == .cancelled)
        #expect(await f.queue.job(ids[1])?.attempts == 0)
        #expect(try await !f.remote.session.exists(f.remote.path("second")))
        await f.cleanup()
    }
}
