import Testing
import Foundation
@testable import TransferKit

@Suite struct TransferStateTests {
    typealias K = TransferState.Kind

    /// The whole table, written out, so a change to any one edge is a test failure.
    static let expected: [K: Set<K>] = [
        .queued: [.running, .paused, .cancelled],
        .running: [.queued, .waitingForDecision, .paused, .done, .skipped, .cancelled, .failed],
        .waitingForDecision: [.running, .skipped, .cancelled],
        .paused: [.queued, .cancelled],
        .failed: [.queued, .cancelled],
        .cancelled: [.queued],
        .done: [],
        .skipped: [],
    ]

    static func sample(_ k: K) -> TransferState {
        switch k {
        case .queued: return .queued
        case .running: return .running
        case .waitingForDecision: return .waitingForDecision
        case .paused: return .paused
        case .done: return .done
        case .skipped: return .skipped("x")
        case .cancelled: return .cancelled
        case .failed: return .failed("x")
        }
    }

    @Test func everyTransitionMatchesTheTable() {
        for from in K.allCases {
            for to in K.allCases {
                let allowed = Self.expected[from]!.contains(to)
                #expect(Self.sample(from).canMove(to: Self.sample(to)) == allowed,
                        "\(from) -> \(to) should be \(allowed ? "allowed" : "refused")")
            }
        }
    }

    @Test func doneAndSkippedAreFinal() {
        #expect(TransferState.done.isTerminal)
        #expect(TransferState.skipped("same").isTerminal)
        for s in [TransferState.queued, .running, .paused, .cancelled, .failed("x"), .waitingForDecision] {
            #expect(!s.isTerminal)
        }
    }

    @Test func activeStatesAreTheOnesHoldingASlot() {
        #expect(TransferState.queued.isActive && TransferState.running.isActive && TransferState.waitingForDecision.isActive)
        for s in [TransferState.paused, .done, .skipped("x"), .cancelled, .failed("x")] { #expect(!s.isActive) }
    }
}

@Suite struct TransferJobTests {
    @Test func nameAndFraction() {
        var up = TransferJob(direction: .upload, localPath: "/Users/a/report.pdf", remotePath: "/srv/in/report.pdf", totalBytes: 200)
        #expect(up.name == "report.pdf")
        #expect(up.fractionDone == 0)
        up.bytesDone = 50
        #expect(up.fractionDone == 0.25)
        up.bytesDone = 500
        #expect(up.fractionDone == 1, "never above 100 percent")
        let down = TransferJob(direction: .download, localPath: "/tmp/x/y.bin", remotePath: "/srv/out/z.bin", totalBytes: 0)
        #expect(down.name == "z.bin", "a download is named after the remote file")
        #expect(down.fractionDone == 0, "an empty file that has not finished is not 100 percent")
    }
}
