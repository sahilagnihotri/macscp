import Testing
@testable import TransferKit

@Suite struct SpeedMeterTests {
    @Test func steadyRate() {
        var m = SpeedMeter(window: 3)
        for s in 0...5 { m.record(totalBytes: Int64(s) * 1000, at: Double(s)) }
        #expect(m.bytesPerSecond(now: 5) == 1000)
    }

    @Test func followsTheCurrentRateNotTheAverage() {
        var m = SpeedMeter(window: 3)
        for s in 0...5 { m.record(totalBytes: Int64(s) * 1000, at: Double(s)) }          // 1000 B/s
        for s in 6...10 { m.record(totalBytes: 5000 + Int64(s - 5) * 4000, at: Double(s)) } // 4000 B/s
        #expect(m.bytesPerSecond(now: 10) == 4000)
    }

    @Test func stalledTransferReportsZero() {
        var m = SpeedMeter(window: 3)
        m.record(totalBytes: 0, at: 0); m.record(totalBytes: 1000, at: 1)
        #expect(m.bytesPerSecond(now: 1) == 1000)
        #expect(m.bytesPerSecond(now: 4.5) == 0)
    }

    @Test func firstSampleIsABaselineSoResumeDoesNotBurst() {
        var m = SpeedMeter(window: 3)
        m.record(totalBytes: 4_000_000_000, at: 0)
        #expect(m.bytesPerSecond(now: 0) == 0)
        m.record(totalBytes: 4_000_001_000, at: 1)
        #expect(m.bytesPerSecond(now: 1) == 1000)
    }

    @Test func etaIsRemainingOverSpeed() {
        var m = SpeedMeter(window: 3)
        m.record(totalBytes: 0, at: 0); m.record(totalBytes: 2000, at: 1)
        #expect(m.eta(remaining: 10_000, now: 1) == 5)
        #expect(m.eta(remaining: 0, now: 1) == 0)
    }

    @Test func noEtaWithoutSpeed() {
        let m = SpeedMeter()
        #expect(m.eta(remaining: 100, now: 0) == nil)
        var s = SpeedMeter(window: 3)
        s.record(totalBytes: 0, at: 0); s.record(totalBytes: 0, at: 2)
        #expect(s.eta(remaining: 100, now: 2) == nil, "zero progress has no ETA")
    }

    @Test func ignoresSamplesThatGoBackwards() {
        var m = SpeedMeter(window: 3)
        m.record(totalBytes: 1000, at: 1); m.record(totalBytes: 2000, at: 2)
        m.record(totalBytes: 500, at: 3)   // byte counter went backwards: ignored
        m.record(totalBytes: 3000, at: 1.5) // clock went backwards: ignored
        #expect(m.bytesPerSecond(now: 2) == 1000)
    }

    @Test func oldSamplesLeaveTheWindow() {
        var m = SpeedMeter(window: 2)
        m.record(totalBytes: 0, at: 0)
        m.record(totalBytes: 100_000, at: 1)   // a burst long ago
        for s in 2...8 { m.record(totalBytes: 100_000 + Int64(s - 1) * 10, at: Double(s)) }
        #expect(m.bytesPerSecond(now: 8) == 10, "the early burst must have left the window")
    }

    @Test func resetForgetsEverything() {
        var m = SpeedMeter()
        m.record(totalBytes: 0, at: 0); m.record(totalBytes: 100, at: 1)
        m.reset()
        #expect(m.bytesPerSecond(now: 1) == 0)
    }
}
