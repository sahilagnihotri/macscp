import Foundation
import Darwin
import SFTPKit

/// The Mac's own disk.
public struct LocalSource: FileSource {
    public let displayName = "Local"
    private let home: String
    private let removeItem: @Sendable (String) throws -> Void

    /// `removeItem` is the only call that deletes a tree. Tests inject a recorder, so a test that
    /// feeds a dangerous path can never reach the real disk.
    public init(home: String = NSHomeDirectory(),
                removeItem: @escaping @Sendable (String) throws -> Void = { try FileManager.default.removeItem(atPath: $0) }) {
        self.home = home
        self.removeItem = removeItem
    }

    public func homeDirectory() async throws -> String { home }

    public func list(_ path: String) async throws -> [FileEntry] {
        let names: [String]
        do { names = try FileManager.default.contentsOfDirectory(atPath: path) }
        catch { throw LocalSource.map(error, path: path) }
        var out: [FileEntry] = []
        for name in names where PosixPath.isSafeName(name) {
            if let e = try? entry(PosixPath.join(path, name), name: name) { out.append(e) }
        }
        return out
    }

    public func lstat(_ path: String) async throws -> FileEntry {
        try entry(path, name: PosixPath.lastComponent(path))
    }

    public func exists(_ path: String) async throws -> Bool {
        var st = stat()
        if Darwin.lstat(path, &st) == 0 { return true }
        if errno == ENOENT || errno == ENOTDIR { return false }
        throw LocalSource.map(errno, path: path)
    }

    public func mkdir(_ path: String) async throws {
        if Darwin.mkdir(path, 0o755) != 0 { throw LocalSource.map(errno, path: path) }
    }

    public func removeFile(_ path: String) async throws {
        if Darwin.unlink(path) != 0 { throw LocalSource.map(errno, path: path) }
    }

    public func removeDirectory(_ path: String) async throws {
        if Darwin.rmdir(path) != 0 { throw LocalSource.map(errno, path: path) }
    }

    public func removeRecursive(_ path: String) async throws {
        guard PosixPath.isDeletable(path, home: home) else {
            throw SFTPError.local("refusing to delete \(path)")
        }
        var st = stat()
        guard Darwin.lstat(path, &st) == 0 else { throw LocalSource.map(errno, path: path) }
        // A symlink is removed as a link. FileManager.removeItem does not follow links inside the tree.
        do { try removeItem(path) } catch { throw LocalSource.map(error, path: path) }
    }

    public func rename(_ from: String, to: String) async throws {
        if Darwin.rename(from, to) != 0 { throw LocalSource.map(errno, path: from) }
    }

    // MARK: helpers

    private func entry(_ path: String, name: String) throws -> FileEntry {
        var st = stat()
        guard Darwin.lstat(path, &st) == 0 else { throw LocalSource.map(errno, path: path) }
        let mtime = Date(timeIntervalSince1970: TimeInterval(st.st_mtimespec.tv_sec)
                         + TimeInterval(st.st_mtimespec.tv_nsec) / 1_000_000_000)
        return FileEntry(name: name, mode: UInt32(st.st_mode), size: UInt64(max(0, st.st_size)), modified: mtime)
    }

    static func map(_ code: Int32, path: String) -> SFTPError {
        switch code {
        case ENOENT, ENOTDIR: return .noSuchFile(path)
        case EACCES, EPERM: return .permissionDenied(path)
        case EEXIST, ENOTEMPTY: return .alreadyExists(path)
        default: return .local("\(path): \(String(cString: strerror(code)))")
        }
    }

    static func map(_ error: Error, path: String) -> SFTPError {
        if let e = error as? SFTPError { return e }
        let ns = error as NSError
        if ns.domain == NSPOSIXErrorDomain { return map(Int32(ns.code), path: path) }
        if let underlying = ns.userInfo[NSUnderlyingErrorKey] as? NSError, underlying.domain == NSPOSIXErrorDomain {
            return map(Int32(underlying.code), path: path)
        }
        switch ns.code {
        case NSFileNoSuchFileError, NSFileReadNoSuchFileError: return .noSuchFile(path)
        case NSFileReadNoPermissionError, NSFileWriteNoPermissionError: return .permissionDenied(path)
        default: return .local("\(path): \(error.localizedDescription)")
        }
    }
}
