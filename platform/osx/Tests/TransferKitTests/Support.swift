import Foundation
import SFTPKit
import TestSupport
@testable import TransferKit

/// Polls until `condition` holds. Fails loudly on timeout instead of hanging the suite.
func waitFor(_ what: String, timeout: TimeInterval = 20, _ condition: () async -> Bool) async throws {
    let deadline = Date().addingTimeInterval(timeout)
    while Date() < deadline {
        if await condition() { return }
        try await Task.sleep(for: .milliseconds(20))
    }
    throw WaitTimeout(what: what)
}

struct WaitTimeout: Error, CustomStringConvertible {
    let what: String
    var description: String { "timed out waiting for \(what)" }
}

func waitIdle(_ q: TransferQueue, timeout: TimeInterval = 30) async throws {
    do { try await waitFor("queue to become idle", timeout: timeout) { await q.isIdle } }
    catch {
        let states = await q.snapshot().map { "\($0.name): \($0.state) attempts=\($0.attempts)" }
        throw WaitTimeout(what: "queue to become idle; jobs: \(states)")
    }
}

func waitForState(_ q: TransferQueue, _ id: UUID, timeout: TimeInterval = 20, _ ok: @escaping @Sendable (TransferState) -> Bool) async throws {
    do {
        try await waitFor("job state", timeout: timeout) { await q.job(id).map { ok($0.state) } ?? false }
    } catch {
        let now = await q.job(id).map { "\($0.state) at \($0.bytesDone)/\($0.totalBytes)" } ?? "gone"
        throw WaitTimeout(what: "job state; job is \(now)")
    }
}

/// Collects every event from the moment it is created.
final class EventLog: @unchecked Sendable {
    private let lock = NSLock()
    private var _events: [TransferEvent] = []
    private var task: Task<Void, Never>?

    init(_ q: TransferQueue) async {
        let stream = await q.events()
        task = Task { [weak self] in for await e in stream { self?.append(e) } }
    }
    private func append(_ e: TransferEvent) { lock.lock(); _events.append(e); lock.unlock() }
    var events: [TransferEvent] { lock.lock(); defer { lock.unlock() }; return _events }
    func stop() { task?.cancel() }

    /// The highest number of jobs that were `.running` at the same time.
    var maxConcurrentRunning: Int {
        var state: [UUID: TransferState] = [:]
        var peak = 0
        for e in events {
            switch e {
            case .added(let j), .changed(let j): state[j.id] = j.state
            case .removed(let id): state[id] = nil
            }
            peak = max(peak, state.values.filter { $0 == .running }.count)
        }
        return peak
    }
}

/// Counts sessions handed out and can fail the first few attempts.
final class CountingProvider: SessionProvider, @unchecked Sendable {
    private let lock = NSLock()
    private var _made = 0
    private var failuresLeft: Int
    private let failure: SFTPError
    private let inner: SessionProvider

    init(failFirst: Int = 0, failure: SFTPError = .connectionFailed("injected"),
         inner: SessionProvider = ConfigSessionProvider(config: TestServer.config())) {
        self.failuresLeft = failFirst; self.failure = failure; self.inner = inner
    }
    var made: Int { lock.lock(); defer { lock.unlock() }; return _made }
    func makeSession() async throws -> SFTPSession {
        let fail: Bool = lock.withLock {
            _made += 1
            let f = failuresLeft > 0
            if f { failuresLeft -= 1 }
            return f
        }
        if fail { throw failure }
        return try await inner.makeSession()
    }
}

/// Scripted answers to conflict prompts.
final class ScriptedResolver: ConflictResolver, @unchecked Sendable {
    private let lock = NSLock()
    private var answers: [ConflictDecision]
    private var _asked: [ConflictInfo] = []
    init(_ answers: [ConflictDecision]) { self.answers = answers }
    var asked: [ConflictInfo] { lock.lock(); defer { lock.unlock() }; return _asked }
    func resolve(_ info: ConflictInfo) async -> ConflictDecision {
        lock.withLock {
            _asked.append(info)
            return answers.isEmpty ? ConflictDecision(.skip) : answers.removeFirst()
        }
    }
}

/// A queue against the test server, with a remote scratch directory and a local one.
struct QueueFixture {
    let queue: TransferQueue
    let remote: Scratch
    let local: LocalScratch
    let provider: CountingProvider

    static func make(maxConcurrent: Int = 2, policy: ConflictPolicy = .overwrite, resolver: ConflictResolver? = nil,
                     maxAutoRetries: Int = 2, provider: CountingProvider = CountingProvider()) async throws -> QueueFixture {
        let remote = try await Scratch.make()
        let local = try LocalScratch.make()
        let q = TransferQueue(provider: provider, maxConcurrent: maxConcurrent, policy: policy, resolver: resolver,
                              maxAutoRetries: maxAutoRetries, retryDelay: .milliseconds(50))
        return QueueFixture(queue: q, remote: remote, local: local, provider: provider)
    }

    func cleanup() async {
        await queue.shutdown()
        await remote.cleanup()
        local.cleanup()
    }

    func upload(_ name: String, to remoteName: String? = nil) -> TransferRequest {
        TransferRequest(direction: .upload, localPath: local.url(name).path, remotePath: remote.path(remoteName ?? name))
    }
    func download(_ name: String, to localName: String? = nil) -> TransferRequest {
        TransferRequest(direction: .download, localPath: local.url(localName ?? name).path, remotePath: remote.path(name))
    }
}
