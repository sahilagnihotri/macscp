import Foundation
import SFTPKit
import FileSystemKit

public struct TransferRequest: Sendable, Equatable {
    public let direction: TransferDirection
    public let localPath: String
    public let remotePath: String
    public let isDirectory: Bool
    public init(direction: TransferDirection, localPath: String, remotePath: String, isDirectory: Bool = false) {
        self.direction = direction; self.localPath = localPath; self.remotePath = remotePath; self.isDirectory = isDirectory
    }
}

/// The transfer queue and its worker pool.
///
/// `maxConcurrent` workers each own one SSH session and run one job at a time, so sessions are never
/// shared between concurrent transfers. Workers drop their session when there is nothing to do.
/// Call `shutdown()` before releasing the queue: workers keep it alive until then.
public actor TransferQueue {
    private let provider: SessionProvider
    public let maxConcurrent: Int
    private var policy: ConflictPolicy
    private let resolver: ConflictResolver?
    private let maxAutoRetries: Int
    private let retryDelay: Duration

    private var order: [UUID] = []
    private var jobs: [UUID: TransferJob] = [:]
    private var controls: [UUID: JobControl] = [:]
    private var notBefore: [UUID: ContinuousClock.Instant] = [:]
    private var subscribers: [UUID: AsyncStream<TransferEvent>.Continuation] = [:]
    private var workers: [Task<Void, Never>] = []
    private var workWaiters: [CheckedContinuation<Void, Never>] = []
    private var idleWaiters: [CheckedContinuation<Void, Never>] = []
    private var promptBusy = false
    private var promptWaiters: [CheckedContinuation<Void, Never>] = []
    private var shuttingDown = false

    /// Counts state changes the state machine refused. Always zero unless there is a bug.
    public private(set) var refusedTransitions = 0

    public init(provider: SessionProvider, maxConcurrent: Int = 2, policy: ConflictPolicy = .ask,
                resolver: ConflictResolver? = nil, maxAutoRetries: Int = 2, retryDelay: Duration = .seconds(2)) {
        self.provider = provider
        self.maxConcurrent = max(1, maxConcurrent)
        self.policy = policy
        self.resolver = resolver
        self.maxAutoRetries = max(0, maxAutoRetries)
        self.retryDelay = retryDelay
    }

    // MARK: observing

    public func events() -> AsyncStream<TransferEvent> {
        let (stream, continuation) = AsyncStream.makeStream(of: TransferEvent.self, bufferingPolicy: .bufferingNewest(5000))
        let key = UUID()
        subscribers[key] = continuation
        continuation.onTermination = { [weak self] _ in Task { await self?.unsubscribe(key) } }
        return stream
    }

    private func unsubscribe(_ key: UUID) { subscribers[key] = nil }

    private func emit(_ event: TransferEvent) {
        for c in subscribers.values { c.yield(event) }
    }

    public func snapshot() -> [TransferJob] { order.compactMap { jobs[$0] } }
    public func job(_ id: UUID) -> TransferJob? { jobs[id] }
    public var isIdle: Bool { !jobs.values.contains { $0.state.isActive } }

    public func setPolicy(_ p: ConflictPolicy) { policy = p }

    // MARK: adding work

    @discardableResult
    public func enqueue(_ requests: [TransferRequest]) -> [UUID] {
        guard !shuttingDown else { return [] }
        var ids: [UUID] = []
        for r in requests {
            let job = TransferJob(direction: r.direction, localPath: r.localPath, remotePath: r.remotePath, isDirectory: r.isDirectory)
            add(job)
            ids.append(job.id)
        }
        ensureWorkers()
        wake()
        return ids
    }

    private func add(_ job: TransferJob) {
        order.append(job.id)
        jobs[job.id] = job
        emit(.added(job))
    }

    // MARK: user actions

    public func pause(_ id: UUID) {
        guard let j = jobs[id] else { return }
        switch j.state {
        case .queued: _ = transition(id, to: .paused)
        case .running, .waitingForDecision: controls[id]?.requestStop(.pause)
        default: break
        }
    }

    public func resume(_ id: UUID) {
        guard jobs[id]?.state == .paused else { return }
        if transition(id, to: .queued) { wake() }
    }

    public func cancel(_ id: UUID) {
        guard let j = jobs[id] else { return }
        switch j.state {
        case .queued, .paused, .failed: _ = transition(id, to: .cancelled)
        case .running, .waitingForDecision: controls[id]?.requestStop(.cancel)
        default: break
        }
    }

    /// Puts a failed or cancelled job back in the queue. A kept part file is continued if the source is unchanged.
    public func retry(_ id: UUID) {
        guard let j = jobs[id], j.state == .cancelled || j.state == .failed("") || isFailed(j.state) else { return }
        notBefore[id] = nil
        if transition(id, to: .queued) {
            update(id) { $0.attempts = 0; $0.bytesPerSecond = 0; $0.eta = nil }
            wake()
        }
    }

    private func isFailed(_ s: TransferState) -> Bool { if case .failed = s { return true }; return false }

    /// Removes a job that is not queued or running. Returns false if it is still active.
    @discardableResult
    public func remove(_ id: UUID) -> Bool {
        guard let j = jobs[id], !j.state.isActive else { return false }
        order.removeAll { $0 == id }
        jobs[id] = nil; controls[id] = nil; notBefore[id] = nil
        emit(.removed(id))
        return true
    }

    public func clearFinished() {
        for id in order where jobs[id].map({ $0.state == .done || { if case .skipped = $0.state { return true }; return false }($0) }) ?? false {
            remove(id)
        }
    }

    // MARK: waiting and stopping

    public func waitUntilIdle() async {
        if isIdle { return }
        await withCheckedContinuation { idleWaiters.append($0) }
    }

    private func notifyIdle() {
        guard isIdle, !idleWaiters.isEmpty else { return }
        let w = idleWaiters; idleWaiters = []
        w.forEach { $0.resume() }
    }

    /// Stops handing out work, asks running jobs to pause (their part files are kept), and waits for
    /// the workers to finish.
    public func shutdown() async {
        shuttingDown = true
        for (id, c) in controls where jobs[id]?.state == .running || jobs[id]?.state == .waitingForDecision { c.requestStop(.pause) }
        let ws = workers
        ws.forEach { $0.cancel() }
        wake()
        for w in ws { await w.value }
        workers = []
        notifyIdle()
        subscribers.values.forEach { $0.finish() }
        subscribers = [:]
    }

    // MARK: workers

    private func ensureWorkers() {
        guard workers.isEmpty, !shuttingDown else { return }
        for _ in 0..<maxConcurrent {
            workers.append(Task { [self] in await workerLoop() })
        }
    }

    private func wake() {
        let w = workWaiters; workWaiters = []
        w.forEach { $0.resume() }
    }

    private func waitForWork() async {
        if shuttingDown || nextRunnable() != nil { return }
        await withCheckedContinuation { workWaiters.append($0) }
    }

    private func nextRunnable() -> UUID? {
        let now = ContinuousClock.now
        return order.first { id in
            guard jobs[id]?.state == .queued else { return false }
            if let t = notBefore[id], t > now { return false }
            return true
        }
    }

    private func tryClaim() -> TransferJob? {
        guard !shuttingDown, let id = nextRunnable() else { return nil }
        guard transition(id, to: .running) else { return nil }
        controls[id] = JobControl()
        update(id) { $0.attempts += 1; $0.bytesPerSecond = 0; $0.eta = nil }
        return jobs[id]
    }

    private func workerLoop() async {
        var session: SFTPSession?
        while !Task.isCancelled {
            guard let job = tryClaim() else {
                await session?.disconnect(); session = nil
                await waitForWork()
                if shuttingDown { break }
                continue
            }
            let control = controls[job.id] ?? JobControl()
            let outcome: RunOutcome
            do {
                if session == nil { session = try await provider.makeSession() }
                outcome = await TransferRunner.run(job, session: session!, control: control,
                                                   hooks: hooks(for: job.id, attempt: job.attempts))
            } catch {
                outcome = .failed(error)
            }
            if case .failed = outcome { await session?.disconnect(); session = nil }
            finish(job.id, outcome)
        }
        await session?.disconnect()
    }

    private func hooks(for id: UUID, attempt: Int) -> JobHooks {
        JobHooks(
            decide: { [self] info in await decideConflict(id, info) },
            setDestinationName: { [self] name in await setDestinationName(id, name) },
            setTotal: { [self] total in await setTotal(id, total) },
            progress: { [self] done, total, speed, eta in
                Task { await self.applyProgress(id, attempt: attempt, done: done, total: total, speed: speed, eta: eta) }
            })
    }

    private func setDestinationName(_ id: UUID, _ name: String) { update(id) { $0.destinationName = name } }
    private func setTotal(_ id: UUID, _ total: Int64) { update(id) { $0.totalBytes = total } }

    /// Progress arrives through a detached task, so an update from an earlier attempt can land after the
    /// next attempt has started. The attempt number keeps such stale updates out.
    private func applyProgress(_ id: UUID, attempt: Int, done: Int64, total: Int64, speed: Double, eta: TimeInterval?) {
        guard let j = jobs[id], j.state == .running, j.attempts == attempt else { return }
        update(id) { $0.bytesDone = done; $0.totalBytes = total; $0.bytesPerSecond = speed; $0.eta = eta }
    }

    // MARK: conflicts

    private func decideConflict(_ id: UUID, _ info: ConflictInfo) async -> ConflictDecision {
        switch policy {
        case .overwrite: return ConflictDecision(.overwrite)
        case .skip: return ConflictDecision(.skip)
        case .keepBoth: return ConflictDecision(.keepBoth)
        case .ask: break
        }
        // Nobody to ask: never overwrite on our own.
        guard let resolver else { return ConflictDecision(.skip) }
        await acquirePrompt()
        // Another job may have been answered "apply to all" while this one waited its turn.
        if policy != .ask { releasePrompt(); return await decideConflict(id, info) }
        _ = transition(id, to: .waitingForDecision)
        let decision = await resolver.resolve(info)
        if decision.applyToAll {
            switch decision.action {
            case .overwrite: policy = .overwrite
            case .skip: policy = .skip
            case .keepBoth: policy = .keepBoth
            case .cancel: break
            }
        }
        _ = transition(id, to: .running)
        releasePrompt()
        return decision
    }

    private func acquirePrompt() async {
        if promptBusy { await withCheckedContinuation { promptWaiters.append($0) } } else { promptBusy = true }
    }

    private func releasePrompt() {
        if promptWaiters.isEmpty { promptBusy = false } else { promptWaiters.removeFirst().resume() }
    }

    // MARK: outcomes

    private func finish(_ id: UUID, _ outcome: RunOutcome) {
        defer { notifyIdle() }
        guard let job = jobs[id] else { return }
        let stop = controls[id]?.stopRequested ?? .none
        controls[id] = nil
        switch outcome {
        case .done:
            update(id) { $0.bytesDone = $0.totalBytes; $0.bytesPerSecond = 0; $0.eta = nil }
            _ = transition(id, to: .done)
        case .skipped(let reason):
            _ = transition(id, to: .skipped(reason))
        case .cancelledByUser:
            _ = transition(id, to: .cancelled)
        case .stopped:
            _ = transition(id, to: stop == .pause ? .paused : .cancelled)
        case .expanded(let plans):
            for p in plans {
                var child = TransferJob(direction: job.direction, localPath: p.localPath, remotePath: p.remotePath, isDirectory: p.isDirectory)
                if let reason = p.skipReason { child.state = .skipped(reason) }
                add(child)
            }
            _ = transition(id, to: .done)
            wake()
        case .failed(let error):
            if stop != .none {
                _ = transition(id, to: stop == .pause ? .paused : .cancelled)
            } else if TransferQueue.isRetryable(error), job.attempts <= maxAutoRetries, !shuttingDown {
                notBefore[id] = ContinuousClock.now + retryDelay
                _ = transition(id, to: .queued)
                let delay = retryDelay
                Task { [self] in try? await Task.sleep(for: delay); wake() }
            } else {
                _ = transition(id, to: .failed(TransferQueue.message(for: error)))
            }
        }
    }

    /// Network trouble is worth another try. Anything that a retry cannot change is not.
    static func isRetryable(_ error: Error) -> Bool {
        switch error as? SFTPError {
        case .connectionFailed, .handshakeFailed, .ssh: return true
        default: return false
        }
    }

    static func message(for error: Error) -> String {
        switch error as? SFTPError {
        case .noSuchFile(let p): return "\(p) does not exist"
        case .permissionDenied(let p): return "permission denied: \(p)"
        case .alreadyExists(let p): return "\(p) already exists"
        case .connectionFailed(let m), .handshakeFailed(let m), .authenticationFailed(let m), .local(let m): return m
        case .hostKeyRejected: return "host key was not trusted"
        case .hostKeyChanged: return "host key has changed"
        case .sftp(_, let m), .ssh(_, let m): return m
        case .notConnected: return "not connected"
        case .alreadyConnected: return "already connected"
        case .cancelled: return "cancelled"
        case .none: return error.localizedDescription
        }
    }

    // MARK: state

    @discardableResult
    private func transition(_ id: UUID, to next: TransferState) -> Bool {
        guard var j = jobs[id] else { return false }
        guard j.state.canMove(to: next) else { refusedTransitions += 1; return false }
        j.state = next
        jobs[id] = j
        emit(.changed(j))
        return true
    }

    private func update(_ id: UUID, _ change: (inout TransferJob) -> Void) {
        guard var j = jobs[id] else { return }
        change(&j)
        jobs[id] = j
        emit(.changed(j))
    }
}
