import Foundation

/// Shared between the queue and the code running one job. The progress callback that the SFTP layer
/// calls between chunks cannot await, so it reads a stop flag from here under a lock.
final class JobControl: @unchecked Sendable {
    enum Stop: Equatable { case none, pause, cancel }

    private let lock = NSLock()
    private var stop: Stop = .none
    private var meter = SpeedMeter(window: 3)
    private var lastEmit: TimeInterval = -.infinity

    /// Cancel wins over pause. Neither can be taken back.
    func requestStop(_ s: Stop) {
        lock.lock(); defer { lock.unlock() }
        if s == .cancel || stop == .none { stop = s }
    }

    var stopRequested: Stop { lock.lock(); defer { lock.unlock() }; return stop }

    struct Report { let keepGoing: Bool; let emit: (speed: Double, eta: TimeInterval?)? }

    /// Called from the transfer loop. Reports at most `interval` seconds apart.
    func record(done: Int64, total: Int64, now: TimeInterval, interval: TimeInterval = 0.1) -> Report {
        lock.lock(); defer { lock.unlock() }
        if stop != .none { return Report(keepGoing: false, emit: nil) }
        meter.record(totalBytes: done, at: now)
        guard now - lastEmit >= interval || done >= total else { return Report(keepGoing: true, emit: nil) }
        lastEmit = now
        return Report(keepGoing: true,
                      emit: (meter.bytesPerSecond(now: now), meter.eta(remaining: max(0, total - done), now: now)))
    }

    func resetMeter() { lock.lock(); meter.reset(); lastEmit = -.infinity; lock.unlock() }
}
