import Testing
import Foundation
import SFTPKit
import TestSupport
@testable import TransferKit

@Suite(.serialized) struct QueueRetryTests {
    @Test func networkTroubleIsRetriedAutomatically() async throws {
        let f = try await QueueFixture.make(maxConcurrent: 1, maxAutoRetries: 2, provider: CountingProvider(failFirst: 2))
        _ = try f.local.write("a", randomData(1000))
        let ids = await f.queue.enqueue([f.upload("a")])
        try await waitIdle(f.queue)
        let job = try #require(await f.queue.job(ids[0]))
        #expect(job.state == .done)
        #expect(job.attempts == 3, "two failures then success")
        #expect(f.provider.made == 3)
        #expect(await f.queue.refusedTransitions == 0)
        await f.cleanup()
    }

    @Test func givesUpAfterTheRetryLimit() async throws {
        let f = try await QueueFixture.make(maxConcurrent: 1, maxAutoRetries: 1, provider: CountingProvider(failFirst: 10))
        _ = try f.local.write("a", randomData(1000))
        let ids = await f.queue.enqueue([f.upload("a")])
        try await waitIdle(f.queue)
        let job = try #require(await f.queue.job(ids[0]))
        #expect(job.state == .failed("injected"))
        #expect(job.attempts == 2, "the first try plus one retry")
        await f.cleanup()
    }

    @Test func permanentErrorsAreNotRetried() async throws {
        let f = try await QueueFixture.make(maxConcurrent: 1, maxAutoRetries: 5)
        let ids = await f.queue.enqueue([f.upload("does-not-exist")])
        try await waitIdle(f.queue)
        let job = try #require(await f.queue.job(ids[0]))
        guard case .failed(let message) = job.state else { Issue.record("expected failed, got \(job.state)"); return }
        #expect(message.contains("does-not-exist"))
        #expect(job.attempts == 1)
        await f.cleanup()
    }

    @Test func authenticationFailureIsNotRetried() async throws {
        let p = CountingProvider(failFirst: 10, failure: .authenticationFailed("password rejected"))
        let f = try await QueueFixture.make(maxConcurrent: 1, maxAutoRetries: 5, provider: p)
        _ = try f.local.write("a", randomData(10))
        let ids = await f.queue.enqueue([f.upload("a")])
        try await waitIdle(f.queue)
        #expect(await f.queue.job(ids[0])?.state == .failed("password rejected"))
        #expect(p.made == 1, "retrying a wrong password would lock the account")
        await f.cleanup()
    }

    @Test func hostKeyProblemsAreNotRetried() async throws {
        let info = HostKeyInfo(host: "h", port: 22, keyType: "ssh-ed25519", fingerprint: "SHA256:x", rawKey: Data())
        let p = CountingProvider(failFirst: 10, failure: .hostKeyChanged(info))
        let f = try await QueueFixture.make(maxConcurrent: 1, maxAutoRetries: 5, provider: p)
        _ = try f.local.write("a", randomData(10))
        let ids = await f.queue.enqueue([f.upload("a")])
        try await waitIdle(f.queue)
        #expect(await f.queue.job(ids[0])?.state == .failed("host key has changed"))
        #expect(p.made == 1)
        await f.cleanup()
    }

    @Test func manualRetryAfterAFailureWorks() async throws {
        let f = try await QueueFixture.make(maxConcurrent: 1, maxAutoRetries: 0)
        let ids = await f.queue.enqueue([f.upload("late")])
        try await waitIdle(f.queue)
        guard case .failed? = await f.queue.job(ids[0])?.state else { Issue.record("expected failed"); return }
        _ = try f.local.write("late", Data("now it exists".utf8))
        await f.queue.retry(ids[0])
        try await waitIdle(f.queue)
        #expect(await f.queue.job(ids[0])?.state == .done)
        #expect(try await remoteContent(f, "late") == Data("now it exists".utf8))
        #expect(await f.queue.job(ids[0])?.attempts == 1, "a manual retry starts the count again")
        await f.cleanup()
    }

    @Test func aFailedJobDoesNotBlockTheOthers() async throws {
        let f = try await QueueFixture.make(maxConcurrent: 1, maxAutoRetries: 0)
        _ = try f.local.write("good", randomData(1000))
        let ids = await f.queue.enqueue([f.upload("missing"), f.upload("good")])
        try await waitIdle(f.queue)
        guard case .failed? = await f.queue.job(ids[0])?.state else { Issue.record("expected failed"); return }
        #expect(await f.queue.job(ids[1])?.state == .done)
        await f.cleanup()
    }
}
