import Foundation
import CSSH

private let sftpNoSuchFile = 2
private let sftpPermissionDenied = 3
private let sftpFailure = 4
private let sftpNoSuchPath = 10
private let sftpAlreadyExists = 11

extension SFTPSession {
    // MARK: plumbing

    func channel() throws -> OpaquePointer {
        guard let ch = sftp else { throw SFTPError.notConnected }
        return ch
    }

    /// Turns the last libssh2 failure into a typed error. `path` is only used in messages.
    func failure(_ path: String) -> SFTPError {
        guard let s = session, let ch = sftp else { return .notConnected }
        let code = libssh2_session_last_errno(s)
        if code == LIBSSH2_ERROR_SFTP_PROTOCOL {
            let fx = Int(libssh2_sftp_last_error(ch))
            switch fx {
            case sftpNoSuchFile, sftpNoSuchPath: return .noSuchFile(path)
            case sftpPermissionDenied: return .permissionDenied(path)
            case sftpAlreadyExists: return .alreadyExists(path)
            default: return .sftp(code: fx, message: "\(lastMessage()) [\(path)]")
            }
        }
        return .ssh(code: Int(code), message: "\(lastMessage()) [\(path)]")
    }

    static func entry(name: String, _ a: LIBSSH2_SFTP_ATTRIBUTES) -> SFTPEntry {
        let has = { (flag: Int32) in a.flags & UInt(flag) != 0 }
        return SFTPEntry(
            name: name,
            size: has(LIBSSH2_SFTP_ATTR_SIZE) ? UInt64(a.filesize) : 0,
            mode: has(LIBSSH2_SFTP_ATTR_PERMISSIONS) ? UInt32(a.permissions) : 0,
            modified: has(LIBSSH2_SFTP_ATTR_ACMODTIME) ? Date(timeIntervalSince1970: TimeInterval(a.mtime)) : .distantPast,
            uid: has(LIBSSH2_SFTP_ATTR_UIDGID) ? UInt32(a.uid) : 0,
            gid: has(LIBSSH2_SFTP_ATTR_UIDGID) ? UInt32(a.gid) : 0)
    }

    // MARK: reading

    public func realpath(_ path: String) throws -> String {
        let ch = try channel()
        var buf = [CChar](repeating: 0, count: 4096)
        let n = libssh2_sftp_symlink_ex(ch, path, UInt32(path.utf8.count), &buf, UInt32(buf.count), LIBSSH2_SFTP_REALPATH)
        guard n >= 0 else { throw failure(path) }
        return String(decoding: buf.prefix(Int(n)).map { UInt8(bitPattern: $0) }, as: UTF8.self)
    }

    public func readlink(_ path: String) throws -> String {
        let ch = try channel()
        var buf = [CChar](repeating: 0, count: 4096)
        let n = libssh2_sftp_symlink_ex(ch, path, UInt32(path.utf8.count), &buf, UInt32(buf.count), LIBSSH2_SFTP_READLINK)
        guard n >= 0 else { throw failure(path) }
        return String(decoding: buf.prefix(Int(n)).map { UInt8(bitPattern: $0) }, as: UTF8.self)
    }

    /// Follows symlinks.
    public func stat(_ path: String) throws -> SFTPEntry { try statEx(path, type: LIBSSH2_SFTP_STAT) }
    /// Does not follow symlinks.
    public func lstat(_ path: String) throws -> SFTPEntry { try statEx(path, type: LIBSSH2_SFTP_LSTAT) }

    private func statEx(_ path: String, type: Int32) throws -> SFTPEntry {
        let ch = try channel()
        var attrs = LIBSSH2_SFTP_ATTRIBUTES()
        let rc = libssh2_sftp_stat_ex(ch, path, UInt32(path.utf8.count), type, &attrs)
        guard rc == 0 else { throw failure(path) }
        return SFTPSession.entry(name: (path as NSString).lastPathComponent, attrs)
    }

    /// Entries of a directory, without "." and "..". Order is whatever the server returns.
    public func list(_ path: String) throws -> [SFTPEntry] {
        let ch = try channel()
        guard let dir = libssh2_sftp_open_ex(ch, path, UInt32(path.utf8.count), 0, 0, LIBSSH2_SFTP_OPENDIR) else {
            throw failure(path)
        }
        defer { libssh2_sftp_close_handle(dir) }
        var result: [SFTPEntry] = []
        var buf = [CChar](repeating: 0, count: 4096)
        while true {
            var attrs = LIBSSH2_SFTP_ATTRIBUTES()
            let n = libssh2_sftp_readdir_ex(dir, &buf, buf.count, nil, 0, &attrs)
            if n == 0 { break }
            if n < 0 { throw failure(path) }
            let name = String(decoding: buf.prefix(Int(n)).map { UInt8(bitPattern: $0) }, as: UTF8.self)
            if name == "." || name == ".." { continue }
            guard SFTPSession.isSafeEntryName(name) else {
                throw SFTPError.local("server returned an unsafe file name in \(path)")
            }
            result.append(SFTPSession.entry(name: name, attrs))
        }
        return result
    }

    /// A directory entry name must be a single path component. A hostile server could otherwise send
    /// "../../x" and steer later operations (such as recursive delete) outside the listed directory.
    static func isSafeEntryName(_ name: String) -> Bool {
        !name.isEmpty && name != "." && name != ".." && !name.contains("/") && !name.contains("\0")
    }

    public func exists(_ path: String) throws -> Bool {
        do { _ = try lstat(path); return true } catch SFTPError.noSuchFile { return false }
    }

    // MARK: changing

    public func mkdir(_ path: String, mode: Int = 0o755) throws {
        let ch = try channel()
        let rc = libssh2_sftp_mkdir_ex(ch, path, UInt32(path.utf8.count), mode)
        if rc == 0 { return }
        let err = failure(path)
        // OpenSSH answers "failure" for an existing directory; give callers the precise error.
        if case .sftp(let code, _) = err, code == sftpFailure, (try? exists(path)) == true {
            throw SFTPError.alreadyExists(path)
        }
        throw err
    }

    public func rmdir(_ path: String) throws {
        let ch = try channel()
        guard libssh2_sftp_rmdir_ex(ch, path, UInt32(path.utf8.count)) == 0 else { throw failure(path) }
    }

    public func remove(_ path: String) throws {
        let ch = try channel()
        guard libssh2_sftp_unlink_ex(ch, path, UInt32(path.utf8.count)) == 0 else { throw failure(path) }
    }

    public func rename(_ from: String, to: String) throws {
        let ch = try channel()
        let flags = Int(LIBSSH2_SFTP_RENAME_ATOMIC | LIBSSH2_SFTP_RENAME_NATIVE)
        guard libssh2_sftp_rename_ex(ch, from, UInt32(from.utf8.count), to, UInt32(to.utf8.count), flags) == 0 else {
            throw failure(from)
        }
    }

    public func chmod(_ path: String, mode: UInt32) throws {
        let ch = try channel()
        var attrs = LIBSSH2_SFTP_ATTRIBUTES()
        attrs.flags = UInt(LIBSSH2_SFTP_ATTR_PERMISSIONS)
        attrs.permissions = UInt(mode & 0o7777)
        guard libssh2_sftp_stat_ex(ch, path, UInt32(path.utf8.count), LIBSSH2_SFTP_SETSTAT, &attrs) == 0 else {
            throw failure(path)
        }
    }

    /// Creates `path` as a symlink pointing at `target`.
    public func symlink(target: String, at path: String) throws {
        let ch = try channel()
        // libssh2_sftp_symlink(sftp, orig, linkpath): the existing path goes first, the new link second.
        var link = Array(path.utf8CString)
        let rc = link.withUnsafeMutableBufferPointer {
            libssh2_sftp_symlink_ex(ch, target, UInt32(target.utf8.count), $0.baseAddress, UInt32(path.utf8.count), LIBSSH2_SFTP_SYMLINK)
        }
        guard rc == 0 else { throw failure(path) }
    }

    /// Creates an empty file; fails with `alreadyExists` if it is there.
    public func touch(_ path: String, mode: Int = 0o644) throws {
        let ch = try channel()
        let flags = UInt(LIBSSH2_FXF_WRITE | LIBSSH2_FXF_CREAT | LIBSSH2_FXF_EXCL)
        guard let h = libssh2_sftp_open_ex(ch, path, UInt32(path.utf8.count), flags, mode, LIBSSH2_SFTP_OPENFILE) else {
            let err = failure(path)
            if case .sftp(let code, _) = err, code == sftpFailure, (try? exists(path)) == true {
                throw SFTPError.alreadyExists(path)
            }
            throw err
        }
        libssh2_sftp_close_handle(h)
    }

    /// Deletes a file, symlink or directory tree. Symlinks are removed, never followed.
    ///
    /// Limit: SFTP v3 has no way to open a directory by handle without following links, so the check
    /// "is this a real directory" and the listing are two requests. The path is re-checked after the
    /// listing and the delete aborts if it changed, which narrows the window but cannot close it. Do not
    /// run this on directories that other users can write to. DEFER(M1-rmrf-race)
    public func removeRecursive(_ path: String) throws {
        let info = try lstat(path)
        guard info.isDirectory else { try remove(path); return }
        let children = try list(path)
        guard let again = try? lstat(path), again.isDirectory, !again.isSymlink else {
            throw SFTPError.local("\(path) changed while being deleted; aborting")
        }
        for child in children {
            try removeRecursive(path.hasSuffix("/") ? path + child.name : path + "/" + child.name)
        }
        try rmdir(path)
    }
}
