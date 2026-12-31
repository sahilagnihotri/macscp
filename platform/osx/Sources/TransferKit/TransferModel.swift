import Foundation

public enum TransferDirection: Sendable, Equatable { case upload, download }

public enum TransferState: Sendable, Equatable {
    case queued
    case running
    /// The user has to choose what to do about a name clash.
    case waitingForDecision
    /// Stopped by the user. The part file is kept, so resuming continues where it stopped.
    case paused
    case done
    case skipped(String)
    case cancelled
    case failed(String)

    public var isTerminal: Bool {
        switch self {
        case .done, .skipped: return true
        default: return false
        }
    }

    /// Whether the job is still occupying a worker slot or waiting for one.
    public var isActive: Bool {
        switch self {
        case .queued, .running, .waitingForDecision: return true
        default: return false
        }
    }

    enum Kind: CaseIterable { case queued, running, waitingForDecision, paused, done, skipped, cancelled, failed }

    var kind: Kind {
        switch self {
        case .queued: return .queued
        case .running: return .running
        case .waitingForDecision: return .waitingForDecision
        case .paused: return .paused
        case .done: return .done
        case .skipped: return .skipped
        case .cancelled: return .cancelled
        case .failed: return .failed
        }
    }

    /// The state machine. Done and skipped are final. Failed, cancelled and paused can be put back in
    /// the queue (retry and resume).
    public func canMove(to next: TransferState) -> Bool {
        TransferState.allowed[kind]?.contains(next.kind) ?? false
    }

    static let allowed: [Kind: Set<Kind>] = [
        .queued: [.running, .paused, .cancelled],
        // running to queued is the automatic retry after a network error.
        .running: [.queued, .waitingForDecision, .paused, .done, .skipped, .cancelled, .failed],
        .waitingForDecision: [.running, .skipped, .cancelled],
        .paused: [.queued, .cancelled],
        .failed: [.queued, .cancelled],
        .cancelled: [.queued],
        .done: [],
        .skipped: [],
    ]
}

public struct TransferJob: Sendable, Identifiable, Equatable {
    public let id: UUID
    public let direction: TransferDirection
    public let localPath: String
    public let remotePath: String
    public let isDirectory: Bool
    public internal(set) var state: TransferState
    public internal(set) var totalBytes: Int64
    public internal(set) var bytesDone: Int64
    public internal(set) var bytesPerSecond: Double
    public internal(set) var eta: TimeInterval?
    /// How many times the job has been started, including automatic retries.
    public internal(set) var attempts: Int
    /// Set when "keep both" renames the destination.
    public internal(set) var destinationName: String?

    public init(id: UUID = UUID(), direction: TransferDirection, localPath: String, remotePath: String,
                isDirectory: Bool = false, totalBytes: Int64 = 0) {
        self.id = id; self.direction = direction; self.localPath = localPath; self.remotePath = remotePath
        self.isDirectory = isDirectory; self.state = .queued; self.totalBytes = totalBytes
        self.bytesDone = 0; self.bytesPerSecond = 0; self.eta = nil; self.attempts = 0; self.destinationName = nil
    }

    public var name: String {
        let p = direction == .upload ? localPath : remotePath
        return (p as NSString).lastPathComponent
    }

    public var fractionDone: Double {
        totalBytes > 0 ? min(1, Double(bytesDone) / Double(totalBytes)) : (state == .done ? 1 : 0)
    }
}

/// What the user is asked when the destination already exists.
public struct ConflictInfo: Sendable, Equatable {
    public let name: String
    public let direction: TransferDirection
    public let sourceSize: Int64
    public let sourceModified: Date
    public let destinationSize: Int64
    public let destinationModified: Date
    public init(name: String, direction: TransferDirection, sourceSize: Int64, sourceModified: Date,
                destinationSize: Int64, destinationModified: Date) {
        self.name = name; self.direction = direction; self.sourceSize = sourceSize; self.sourceModified = sourceModified
        self.destinationSize = destinationSize; self.destinationModified = destinationModified
    }
}

public enum ConflictAction: Sendable, Equatable { case overwrite, skip, keepBoth, cancel }

public struct ConflictDecision: Sendable, Equatable {
    public let action: ConflictAction
    /// Use the same action for every later clash in this queue.
    public let applyToAll: Bool
    public init(_ action: ConflictAction, applyToAll: Bool = false) { self.action = action; self.applyToAll = applyToAll }
}

public enum ConflictPolicy: Sendable, Equatable {
    case ask, overwrite, skip, keepBoth
}

/// Asked, one at a time, when the policy is `.ask`.
public protocol ConflictResolver: Sendable {
    func resolve(_ info: ConflictInfo) async -> ConflictDecision
}

public enum TransferEvent: Sendable, Equatable {
    case added(TransferJob)
    case changed(TransferJob)
    case removed(UUID)
}
