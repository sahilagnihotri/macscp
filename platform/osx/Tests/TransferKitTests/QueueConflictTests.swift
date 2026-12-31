import Testing
import Foundation
import SFTPKit
import TestSupport
@testable import TransferKit

@Suite(.serialized) struct QueueConflictTests {
    /// A local "x.txt" with new content and a remote "x.txt" with old content.
    private func clash(_ f: QueueFixture, count: Int = 1) async throws -> [String] {
        var names: [String] = []
        for i in 0..<count {
            let n = count == 1 ? "x.txt" : "x\(i).txt"
            _ = try f.local.write(n, Data("NEW".utf8))
            let old = f.local.url("old-\(n)")
            try Data("OLD".utf8).write(to: old)
            try await f.remote.session.upload(local: old, to: f.remote.path(n))
            names.append(n)
        }
        return names
    }

    @Test func overwritePolicyReplacesTheDestination() async throws {
        let f = try await QueueFixture.make(policy: .overwrite)
        _ = try await clash(f)
        let ids = await f.queue.enqueue([f.upload("x.txt")])
        try await waitIdle(f.queue)
        #expect(await f.queue.job(ids[0])?.state == .done)
        #expect(try await remoteContent(f, "x.txt") == Data("NEW".utf8))
        await f.cleanup()
    }

    @Test func skipPolicyLeavesTheDestinationAlone() async throws {
        let f = try await QueueFixture.make(policy: .skip)
        _ = try await clash(f)
        let ids = await f.queue.enqueue([f.upload("x.txt")])
        try await waitIdle(f.queue)
        #expect(await f.queue.job(ids[0])?.state == .skipped("already exists"))
        #expect(try await remoteContent(f, "x.txt") == Data("OLD".utf8))
        await f.cleanup()
    }

    @Test func keepBothPolicyUploadsUnderANewName() async throws {
        let f = try await QueueFixture.make(policy: .keepBoth)
        _ = try await clash(f)
        let ids = await f.queue.enqueue([f.upload("x.txt")])
        try await waitIdle(f.queue)
        let job = try #require(await f.queue.job(ids[0]))
        #expect(job.state == .done)
        #expect(job.destinationName == "x (2).txt")
        #expect(try await remoteContent(f, "x.txt") == Data("OLD".utf8), "the original is untouched")
        #expect(try await remoteContent(f, "x (2).txt") == Data("NEW".utf8))
        await f.cleanup()
    }

    @Test func keepBothPolicyForADownloadRenamesTheLocalFile() async throws {
        let f = try await QueueFixture.make(policy: .keepBoth)
        let src = f.local.url("seed"); try Data("REMOTE".utf8).write(to: src)
        try await f.remote.session.upload(local: src, to: f.remote.path("d.txt"))
        _ = try f.local.write("d.txt", Data("LOCAL".utf8))
        _ = try f.local.write("d (2).txt", Data("LOCAL2".utf8))
        let ids = await f.queue.enqueue([f.download("d.txt")])
        try await waitIdle(f.queue)
        #expect(await f.queue.job(ids[0])?.destinationName == "d (3).txt", "skips the name that is already taken")
        #expect(try Data(contentsOf: f.local.url("d.txt")) == Data("LOCAL".utf8))
        #expect(try Data(contentsOf: f.local.url("d (3).txt")) == Data("REMOTE".utf8))
        await f.cleanup()
    }

    @Test func askPolicyShowsBothFilesAndFollowsTheAnswer() async throws {
        let resolver = ScriptedResolver([ConflictDecision(.overwrite)])
        let f = try await QueueFixture.make(policy: .ask, resolver: resolver)
        let log = await EventLog(f.queue)
        _ = try await clash(f)
        let ids = await f.queue.enqueue([f.upload("x.txt")])
        try await waitIdle(f.queue)
        #expect(await f.queue.job(ids[0])?.state == .done)
        #expect(try await remoteContent(f, "x.txt") == Data("NEW".utf8))
        let info = try #require(resolver.asked.first)
        #expect(resolver.asked.count == 1)
        #expect(info.name == "x.txt" && info.direction == .upload)
        #expect(info.sourceSize == 3 && info.destinationSize == 3)
        try await waitFor("the waiting state") {
            log.events.contains { if case .changed(let j) = $0 { return j.state == .waitingForDecision }; return false }
        }
        #expect(await f.queue.refusedTransitions == 0)
        log.stop()
        await f.cleanup()
    }

    @Test func applyToAllAnswersTheRestWithoutAsking() async throws {
        let resolver = ScriptedResolver([ConflictDecision(.skip, applyToAll: true)])
        let f = try await QueueFixture.make(maxConcurrent: 2, policy: .ask, resolver: resolver)
        let names = try await clash(f, count: 4)
        let ids = await f.queue.enqueue(names.map { f.upload($0) })
        try await waitIdle(f.queue)
        for id in ids { #expect(await f.queue.job(id)?.state == .skipped("already exists")) }
        #expect(resolver.asked.count == 1, "asked \(resolver.asked.count) times; apply to all must stop the prompts")
        for n in names { #expect(try await remoteContent(f, n) == Data("OLD".utf8)) }
        await f.cleanup()
    }

    @Test func askWithoutAResolverNeverOverwrites() async throws {
        let f = try await QueueFixture.make(policy: .ask, resolver: nil)
        _ = try await clash(f)
        let ids = await f.queue.enqueue([f.upload("x.txt")])
        try await waitIdle(f.queue)
        #expect(await f.queue.job(ids[0])?.state == .skipped("already exists"))
        #expect(try await remoteContent(f, "x.txt") == Data("OLD".utf8))
        await f.cleanup()
    }

    @Test func cancelAnswerCancelsTheJobAndKeepsTheOriginal() async throws {
        let f = try await QueueFixture.make(policy: .ask, resolver: ScriptedResolver([ConflictDecision(.cancel)]))
        _ = try await clash(f)
        let ids = await f.queue.enqueue([f.upload("x.txt")])
        try await waitIdle(f.queue)
        #expect(await f.queue.job(ids[0])?.state == .cancelled)
        #expect(try await remoteContent(f, "x.txt") == Data("OLD".utf8))
        #expect(await f.queue.refusedTransitions == 0)
        await f.cleanup()
    }

    @Test func aFolderInTheWayIsAnErrorNotAConflict() async throws {
        let f = try await QueueFixture.make(policy: .overwrite)
        _ = try f.local.write("thing", Data("x".utf8))
        try await f.remote.session.mkdir(f.remote.path("thing"))
        let ids = await f.queue.enqueue([f.upload("thing")])
        try await waitIdle(f.queue)
        guard case .failed(let m)? = await f.queue.job(ids[0])?.state else { Issue.record("expected failed"); return }
        #expect(m.contains("already exists"))
        #expect(try await f.remote.session.lstat(f.remote.path("thing")).isDirectory, "the folder is untouched")
        await f.cleanup()
    }
}
