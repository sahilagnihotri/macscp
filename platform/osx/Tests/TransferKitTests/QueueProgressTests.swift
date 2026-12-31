import Testing
import Foundation
import SFTPKit
import TestSupport
@testable import TransferKit

@Suite(.serialized) struct QueueProgressTests {
    /// Progress reaches the queue through a detached task, so an update from an earlier attempt can arrive
    /// after the next attempt began. It must not overwrite the new attempt's numbers.
    @Test func progressFromAnEarlierAttemptIsIgnored() async throws {
        let f = try await QueueFixture.make(maxConcurrent: 1)
        _ = try f.local.write("big", randomData(60_000_000))
        let ids = await f.queue.enqueue([f.upload("big")])
        try await waitFor("running with progress") { (await f.queue.job(ids[0])?.bytesDone ?? 0) > 0 }
        let live = try #require(await f.queue.job(ids[0]))
        #expect(live.state == .running)

        await f.queue.applyProgress(ids[0], attempt: live.attempts - 1, done: 7, total: 7, speed: 1, eta: nil)
        let after = try #require(await f.queue.job(ids[0]))
        #expect(after.bytesDone != 7, "an update tagged with a previous attempt was applied")

        await f.queue.applyProgress(ids[0], attempt: after.attempts, done: 7, total: 7, speed: 1, eta: nil)
        let now = try #require(await f.queue.job(ids[0]))
        #expect(now.bytesDone == 7 || now.state != .running, "an update for the current attempt must be applied while running")
        await f.queue.cancel(ids[0])
        try await waitIdle(f.queue)
        await f.cleanup()
    }
}
