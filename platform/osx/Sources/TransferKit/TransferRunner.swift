import Foundation
import SFTPKit
import FileSystemKit

/// What the queue lets the runner call back into while a job runs.
struct JobHooks: Sendable {
    let decide: @Sendable (ConflictInfo) async -> ConflictDecision
    let setDestinationName: @Sendable (String) async -> Void
    let setTotal: @Sendable (Int64) async -> Void
    let progress: @Sendable (_ done: Int64, _ total: Int64, _ speed: Double, _ eta: TimeInterval?) -> Void
}

struct ChildPlan: Sendable, Equatable {
    let localPath: String
    let remotePath: String
    let isDirectory: Bool
    /// Set for entries that are listed but never transferred (symlinks, devices).
    let skipReason: String?
}

enum RunOutcome {
    case done
    case skipped(String)
    /// Paused or cancelled through the job control. The queue reads which.
    case stopped
    /// The user answered a conflict prompt with "cancel".
    case cancelledByUser
    case failed(Error)
    case expanded([ChildPlan])
}

/// Runs one job on one session. Holds no state of its own.
enum TransferRunner {
    static func run(_ job: TransferJob, session: SFTPSession, control: JobControl, hooks: JobHooks) async -> RunOutcome {
        if control.stopRequested != .none { return .stopped }
        do {
            return job.isDirectory ? try await expand(job, session: session)
                                   : try await transferFile(job, session: session, control: control, hooks: hooks)
        } catch SFTPError.cancelled {
            return .stopped
        } catch {
            return .failed(error)
        }
    }

    // MARK: files

    private static func transferFile(_ job: TransferJob, session: SFTPSession, control: JobControl,
                                     hooks: JobHooks) async throws -> RunOutcome {
        let local: FileSource = LocalSource()
        let remote: FileSource = RemoteSource(session: session, displayName: "")
        let upload = job.direction == .upload
        let (srcSide, dstSide) = upload ? (local, remote) : (remote, local)
        let srcPath = upload ? job.localPath : job.remotePath
        var dstPath = upload ? job.remotePath : job.localPath
        if let n = job.destinationName { dstPath = PosixPath.join(PosixPath.parent(dstPath), n) }

        let src = try await srcSide.lstat(srcPath)
        guard src.kind == .file else {
            throw SFTPError.local(src.kind == .symlink ? "\(srcPath) is a symbolic link, which is not followed"
                                                       : "\(srcPath) is not a regular file")
        }

        if let existing = try await lstatOrNil(dstSide, dstPath) {
            if existing.kind == .directory { throw SFTPError.alreadyExists(dstPath) }
            let info = ConflictInfo(name: PosixPath.lastComponent(dstPath), direction: job.direction,
                                    sourceSize: Int64(src.size), sourceModified: src.modified,
                                    destinationSize: Int64(existing.size), destinationModified: existing.modified)
            let decision = await hooks.decide(info)
            if control.stopRequested != .none { return .stopped }
            switch decision.action {
            case .skip: return .skipped("already exists")
            case .cancel: return .cancelledByUser
            case .overwrite: break
            case .keepBoth:
                let dir = PosixPath.parent(dstPath)
                let name = try await ConflictNaming.uniqueName(for: PosixPath.lastComponent(dstPath)) { candidate in
                    try await dstSide.exists(PosixPath.join(dir, candidate))
                }
                dstPath = PosixPath.join(dir, name)
                await hooks.setDestinationName(name)
            }
        }

        // Continue a part file only if the source cannot have changed since the part was last written.
        // A part file from an older version of the source would otherwise be completed with new bytes.
        var resume = false
        if let part = try await lstatOrNil(dstSide, dstPath + partSuffix), part.kind == .file {
            // SFTP v3 times are whole seconds, so compare at that precision: a local source stamped
            // 12:00:00.7 and a remote part file stamped 12:00:00 are the same moment. A change inside the
            // same second as the last write goes undetected. DEFER(M2-resume-integrity)
            resume = src.modified.timeIntervalSince1970.rounded(.down) <= part.modified.timeIntervalSince1970.rounded(.down)
        }

        await hooks.setTotal(Int64(src.size))
        control.resetMeter()
        let progress: TransferProgress = { done, total in
            let r = control.record(done: done, total: total, now: ProcessInfo.processInfo.systemUptime)
            if let e = r.emit { hooks.progress(done, total, e.speed, e.eta) }
            return r.keepGoing
        }
        if upload {
            try await session.upload(local: URL(fileURLWithPath: srcPath), to: dstPath, resume: resume, progress: progress)
        } else {
            try await session.download(remote: srcPath, to: URL(fileURLWithPath: dstPath), resume: resume, progress: progress)
        }
        return .done
    }

    // MARK: folders

    /// Creates the destination folder and lists the source. Children become jobs of their own.
    /// Symbolic links and special files are listed as skipped, never followed.
    private static func expand(_ job: TransferJob, session: SFTPSession) async throws -> RunOutcome {
        let local: FileSource = LocalSource()
        let remote: FileSource = RemoteSource(session: session, displayName: "")
        let upload = job.direction == .upload
        let (srcSide, dstSide) = upload ? (local, remote) : (remote, local)
        let srcPath = upload ? job.localPath : job.remotePath
        let dstPath = upload ? job.remotePath : job.localPath

        let src = try await srcSide.lstat(srcPath)
        guard src.kind == .directory else {
            throw SFTPError.local(src.kind == .symlink ? "\(srcPath) is a symbolic link, which is not followed"
                                                       : "\(srcPath) is not a folder")
        }
        if let existing = try await lstatOrNil(dstSide, dstPath) {
            guard existing.kind == .directory else { throw SFTPError.alreadyExists(dstPath) }
        } else {
            try await dstSide.mkdir(dstPath)
        }

        var plans: [ChildPlan] = []
        for child in try await srcSide.list(srcPath).sorted(by: { $0.name < $1.name }) {
            guard PosixPath.isSafeName(child.name) else { continue }
            let s = PosixPath.join(srcPath, child.name), d = PosixPath.join(dstPath, child.name)
            let (l, r) = upload ? (s, d) : (d, s)
            switch child.kind {
            case .file: plans.append(ChildPlan(localPath: l, remotePath: r, isDirectory: false, skipReason: nil))
            case .directory: plans.append(ChildPlan(localPath: l, remotePath: r, isDirectory: true, skipReason: nil))
            case .symlink: plans.append(ChildPlan(localPath: l, remotePath: r, isDirectory: false, skipReason: "symbolic link, not followed"))
            case .other: plans.append(ChildPlan(localPath: l, remotePath: r, isDirectory: false, skipReason: "not a regular file"))
            }
        }
        return .expanded(plans)
    }

    private static func lstatOrNil(_ source: FileSource, _ path: String) async throws -> FileEntry? {
        do { return try await source.lstat(path) } catch SFTPError.noSuchFile { return nil }
    }
}
