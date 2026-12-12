import Foundation
import CSSH

/// Called between chunks with (bytes done, total bytes). Return false to cancel the transfer.
public typealias TransferProgress = @Sendable (_ done: Int64, _ total: Int64) -> Bool

private let chunkSize = 64 * 1024
public let partSuffix = ".macscp-part"

/// Size of an existing part file, only if it is a regular file we own with a single link (never a symlink,
/// someone else's file, or a hard link that would also write into another file).
private func resumableLocalSize(_ path: String) -> Int64? {
    var st = Darwin.stat()
    guard Darwin.lstat(path, &st) == 0, (st.st_mode & S_IFMT) == S_IFREG,
          st.st_uid == getuid(), st.st_nlink == 1 else { return nil }
    return Int64(st.st_size)
}

/// Opens the local part file without ever following a symlink. A fresh transfer removes whatever is at the
/// path first (unlink removes a planted symlink itself, never its target) and creates the file exclusively,
/// private to the owner. A resume reopens only the regular file that `resumableLocalSize` approved.
private func openLocalPart(_ path: String, resumeAt offset: Int64) throws -> FileHandle {
    var fd: Int32
    if offset > 0 {
        var before = Darwin.stat()
        guard Darwin.lstat(path, &before) == 0 else { throw SFTPError.local("\(path) disappeared while resuming") }
        fd = Darwin.open(path, O_WRONLY | O_NOFOLLOW)
        if fd >= 0 {
            // Check the file we actually opened, not the path: same file as approved, still ours, one link.
            var after = Darwin.stat()
            guard Darwin.fstat(fd, &after) == 0, (after.st_mode & S_IFMT) == S_IFREG, after.st_uid == getuid(),
                  after.st_nlink == 1, after.st_dev == before.st_dev, after.st_ino == before.st_ino else {
                Darwin.close(fd)
                throw SFTPError.local("\(path) changed while resuming; aborting")
            }
        }
    } else {
        var st = Darwin.stat()
        if Darwin.lstat(path, &st) == 0, Darwin.unlink(path) != 0 {
            throw SFTPError.local("cannot replace \(path): \(String(cString: strerror(errno)))")
        }
        fd = Darwin.open(path, O_WRONLY | O_CREAT | O_EXCL | O_NOFOLLOW, 0o600)
    }
    guard fd >= 0 else { throw SFTPError.local("cannot open \(path): \(String(cString: strerror(errno)))") }
    let h = FileHandle(fileDescriptor: fd, closeOnDealloc: true)
    do {
        try h.truncate(atOffset: UInt64(offset))
        try h.seek(toOffset: UInt64(offset))
    } catch { throw SFTPError.local("cannot position \(path): \(error.localizedDescription)") }
    return h
}

extension SFTPSession {
    /// Downloads `remote` to `local`.
    ///
    /// Bytes go to `<local>.macscp-part` and the file is renamed into place only when every byte has
    /// arrived, so an interrupted download never looks finished. With `resume`, an existing part file
    /// is continued from its current size. A cancelled or failed transfer keeps the part file.
    public func download(remote: String, to local: URL, resume: Bool = false,
                         preserveTimestamp: Bool = true, progress: TransferProgress? = nil) throws {
        let ch = try channel()
        let info = try stat(remote)
        guard info.isRegularFile else { throw SFTPError.local("\(remote) is not a regular file") }
        let total = Int64(info.size)
        let part = local.path + partSuffix
        let fm = FileManager.default

        var offset: Int64 = 0
        if resume, let size = resumableLocalSize(part) {
            offset = size > total ? 0 : size
        }
        guard let h = libssh2_sftp_open_ex(ch, remote, UInt32(remote.utf8.count), UInt(LIBSSH2_FXF_READ), 0, LIBSSH2_SFTP_OPENFILE) else {
            throw failure(remote)
        }
        defer { libssh2_sftp_close_handle(h) }

        let out = try openLocalPart(part, resumeAt: offset)

        var done = offset
        libssh2_sftp_seek64(h, UInt64(offset))
        var buf = [CChar](repeating: 0, count: chunkSize)
        do {
            while done < total {
                if Task.isCancelled || progress?(done, total) == false { throw SFTPError.cancelled }
                let n = libssh2_sftp_read(h, &buf, buf.count)
                if n < 0 { throw failure(remote) }
                if n == 0 { break }
                try out.write(contentsOf: Data(bytes: buf, count: n))
                done += Int64(n)
            }
            guard done == total else {
                throw SFTPError.local("short read for \(remote): got \(done) of \(total) bytes")
            }
            // The part file is private while in flight; give the finished file the remote mode,
            // never writable by group or other, and always usable by us.
            fchmod(out.fileDescriptor, mode_t((info.permissions & 0o755) | 0o600))
            try out.close()
        } catch {
            try? out.close()
            if let e = error as? SFTPError { throw e }
            throw SFTPError.local("writing \(part): \(error.localizedDescription)")
        }
        _ = progress?(done, total)

        do {
            if fm.fileExists(atPath: local.path) { try fm.removeItem(at: local) }
            try fm.moveItem(atPath: part, toPath: local.path)
            if preserveTimestamp { try? fm.setAttributes([.modificationDate: info.modified], ofItemAtPath: local.path) }
        } catch { throw SFTPError.local("cannot finish \(local.path): \(error.localizedDescription)") }
    }

    /// Uploads `local` to `remote`, through `<remote>.macscp-part`, same rules as `download`.
    /// An existing `remote` is replaced only after the whole file arrived (remove then rename, so there
    /// is a brief moment without the file, because SFTP v3 cannot rename over an existing file).
    public func upload(local: URL, to remote: String, resume: Bool = false,
                       preserveTimestamp: Bool = true, progress: TransferProgress? = nil) throws {
        let ch = try channel()
        let fm = FileManager.default
        let attrs: [FileAttributeKey: Any]
        do { attrs = try fm.attributesOfItem(atPath: local.path) }
        catch { throw SFTPError.local("cannot read \(local.path): \(error.localizedDescription)") }
        guard attrs[.type] as? FileAttributeType == .typeRegular else {
            throw SFTPError.local("\(local.path) is not a regular file")
        }
        let total = (attrs[.size] as? NSNumber)?.int64Value ?? 0
        let finalMode = UInt32((attrs[.posixPermissions] as? NSNumber)?.intValue ?? 0o644) & 0o777
        let mtime = attrs[.modificationDate] as? Date
        let part = remote + partSuffix

        var offset: Int64 = 0
        if resume, let e = try? lstat(part), e.isRegularFile {   // lstat: a symlink is not a regular file
            offset = Int64(e.size)
            if offset > total { offset = 0 }
        }
        var flags = UInt(LIBSSH2_FXF_WRITE | LIBSSH2_FXF_CREAT)
        if offset == 0 {
            // Fresh start: remove whatever sits at the part path (unlink never follows a symlink) and
            // create it exclusively, so a planted link cannot redirect the write.
            if (try? lstat(part)) != nil { try remove(part) }
            flags |= UInt(LIBSSH2_FXF_EXCL)
        }
        // The part file is private while in flight; the real mode is applied when it is complete.
        guard let h = libssh2_sftp_open_ex(ch, part, UInt32(part.utf8.count), flags, 0o600, LIBSSH2_SFTP_OPENFILE) else {
            throw failure(part)
        }
        var closed = false
        defer { if !closed { libssh2_sftp_close_handle(h) } }
        if offset > 0 {
            // Re-check on the open handle. SFTP v3 cannot refuse symlinks at open time, so this narrows the
            // window (the file must still be regular and the size we resumed from). DEFER(M1-part-race)
            var opened = LIBSSH2_SFTP_ATTRIBUTES()
            guard libssh2_sftp_fstat_ex(h, &opened, 0) == 0 else { throw failure(part) }
            guard opened.flags & UInt(LIBSSH2_SFTP_ATTR_PERMISSIONS) != 0, opened.permissions & 0o170000 == 0o100000,
                  Int64(opened.filesize) == offset else {
                throw SFTPError.local("\(part) changed while resuming; aborting")
            }
        }

        let input: FileHandle
        do {
            input = try FileHandle(forReadingFrom: local)
            try input.seek(toOffset: UInt64(offset))
        } catch { throw SFTPError.local("cannot open \(local.path): \(error.localizedDescription)") }
        defer { try? input.close() }

        libssh2_sftp_seek64(h, UInt64(offset))
        var done = offset
        while done < total {
            if Task.isCancelled || progress?(done, total) == false { throw SFTPError.cancelled }
            let chunk: Data
            do { chunk = try input.read(upToCount: chunkSize) ?? Data() }
            catch { throw SFTPError.local("reading \(local.path): \(error.localizedDescription)") }
            if chunk.isEmpty { throw SFTPError.local("\(local.path) shrank during upload") }
            try chunk.withUnsafeBytes { raw in
                var sent = 0
                let base = raw.bindMemory(to: CChar.self).baseAddress!
                while sent < chunk.count {
                    let n = libssh2_sftp_write(h, base + sent, chunk.count - sent)
                    if n < 0 { throw failure(part) }
                    sent += n
                }
            }
            done += Int64(chunk.count)
        }
        // Set the final mode and time on the open handle, not by path.
        var fin = LIBSSH2_SFTP_ATTRIBUTES()
        fin.flags = UInt(LIBSSH2_SFTP_ATTR_PERMISSIONS)
        fin.permissions = UInt(finalMode & 0o7777)
        if preserveTimestamp, let mtime {
            fin.flags |= UInt(LIBSSH2_SFTP_ATTR_ACMODTIME)
            fin.atime = UInt(mtime.timeIntervalSince1970); fin.mtime = UInt(mtime.timeIntervalSince1970)
        }
        guard libssh2_sftp_fstat_ex(h, &fin, 1) == 0 else { throw failure(part) }
        closed = true
        guard libssh2_sftp_close_handle(h) == 0 else { throw failure(part) }
        _ = progress?(done, total)

        if try exists(remote) { try remove(remote) }
        try rename(part, to: remote)
    }

    /// Raw socket, so tests can cut the connection from inside a progress callback.
    var socketDescriptor: Int32 { sock }
}
