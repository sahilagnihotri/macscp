import Foundation
import SFTPKit

/// A connected SFTP session as a pane source. The session is an actor, so calls are serialised.
public struct RemoteSource: FileSource {
    public let session: SFTPSession
    public let displayName: String
    private let removeTree: (@Sendable (String) async throws -> Void)?

    /// `removeTree` replaces the recursive delete. Tests inject a recorder so a dangerous path can
    /// never reach a server.
    public init(session: SFTPSession, displayName: String,
                removeTree: (@Sendable (String) async throws -> Void)? = nil) {
        self.session = session
        self.displayName = displayName
        self.removeTree = removeTree
    }

    public func homeDirectory() async throws -> String { try await session.realpath(".") }

    public func list(_ path: String) async throws -> [FileEntry] {
        // Same invariant as LocalSource: a name that is not a safe single path component is never shown,
        // so it can never be joined onto a destination path. SFTPKit has already refused "/" and NUL.
        try await session.list(path).filter { PosixPath.isSafeName($0.name) }.map(RemoteSource.convert)
    }

    public func lstat(_ path: String) async throws -> FileEntry {
        RemoteSource.convert(try await session.lstat(path))
    }

    public func exists(_ path: String) async throws -> Bool { try await session.exists(path) }
    public func mkdir(_ path: String) async throws { try await session.mkdir(path) }
    public func removeFile(_ path: String) async throws { try await session.remove(path) }
    public func removeDirectory(_ path: String) async throws { try await session.rmdir(path) }
    public func rename(_ from: String, to: String) async throws { try await session.rename(from, to: to) }

    public func removeRecursive(_ path: String) async throws {
        let home = try await session.realpath(".")
        guard PosixPath.isDeletable(path, home: home) else {
            throw SFTPError.local("refusing to delete \(path)")
        }
        if let removeTree { try await removeTree(path) } else { try await session.removeRecursive(path) }
    }

    static func convert(_ e: SFTPEntry) -> FileEntry {
        FileEntry(name: e.name, mode: e.mode, size: e.size, modified: e.modified)
    }
}
