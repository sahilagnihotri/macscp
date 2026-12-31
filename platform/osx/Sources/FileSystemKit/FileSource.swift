import Foundation
import SFTPKit

/// One row in a pane, the same shape for the local disk and for an SFTP server.
public struct FileEntry: Sendable, Equatable, Hashable, Identifiable {
    public enum Kind: Sendable, Equatable, Hashable { case file, directory, symlink, other }

    public var id: String { name }
    public let name: String
    public let kind: Kind
    public let size: UInt64
    public let modified: Date
    /// Permission bits only (0o7777).
    public let permissions: UInt32

    public init(name: String, kind: Kind, size: UInt64, modified: Date, permissions: UInt32) {
        self.name = name; self.kind = kind; self.size = size; self.modified = modified; self.permissions = permissions
    }

    public var isDirectory: Bool { kind == .directory }
    public var isSymlink: Bool { kind == .symlink }
    public var isRegularFile: Bool { kind == .file }

    /// From a full `st_mode`.
    public init(name: String, mode: UInt32, size: UInt64, modified: Date) {
        let kind: Kind
        switch mode & 0o170000 {
        case 0o100000: kind = .file
        case 0o040000: kind = .directory
        case 0o120000: kind = .symlink
        default: kind = .other
        }
        self.init(name: name, kind: kind, size: size, modified: modified, permissions: mode & 0o7777)
    }
}

/// What both panes and the transfer engine see. Paths are POSIX paths. Errors are `SFTPError`
/// (`noSuchFile`, `permissionDenied`, `alreadyExists`, `local`, ...) for both sides, so the UI
/// handles one error type.
public protocol FileSource: Sendable {
    var displayName: String { get }
    func homeDirectory() async throws -> String
    func list(_ path: String) async throws -> [FileEntry]
    /// Never follows a final symlink.
    func lstat(_ path: String) async throws -> FileEntry
    func exists(_ path: String) async throws -> Bool
    func mkdir(_ path: String) async throws
    func removeFile(_ path: String) async throws
    func removeDirectory(_ path: String) async throws
    /// Deletes a tree without following symlinks. Refuses paths that `PosixPath.isDeletable` rejects.
    func removeRecursive(_ path: String) async throws
    func rename(_ from: String, to: String) async throws
}
