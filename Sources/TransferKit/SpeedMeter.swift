import Foundation

/// Transfer speed and time remaining from a short sliding window, so the number follows the current
/// rate instead of the average since the start. Timestamps are passed in, which keeps it testable.
public struct SpeedMeter: Sendable {
    private let window: TimeInterval
    private var samples: [(time: TimeInterval, bytes: Int64)] = []

    public init(window: TimeInterval = 3) { self.window = window }

    /// `totalBytes` is the cumulative count. The first sample is the baseline, so a resumed
    /// transfer that starts at 4 GB does not report a 4 GB burst.
    public mutating func record(totalBytes: Int64, at time: TimeInterval) {
        if let last = samples.last {
            guard time >= last.time, totalBytes >= last.bytes else { return }
        }
        samples.append((time, totalBytes))
        let cutoff = time - window
        while samples.count > 2, samples[1].time <= cutoff { samples.removeFirst() }
    }

    public func bytesPerSecond(now: TimeInterval) -> Double {
        guard let first = samples.first, let last = samples.last, last.time > first.time else { return 0 }
        // Nothing recorded for a whole window means the transfer has stalled.
        if now - last.time >= window { return 0 }
        return Double(last.bytes - first.bytes) / (last.time - first.time)
    }

    public func eta(remaining: Int64, now: TimeInterval) -> TimeInterval? {
        let speed = bytesPerSecond(now: now)
        guard speed > 0, remaining >= 0 else { return nil }
        return Double(remaining) / speed
    }

    public mutating func reset() { samples.removeAll() }
}
