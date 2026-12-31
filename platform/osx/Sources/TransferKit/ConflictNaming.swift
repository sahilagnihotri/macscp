import Foundation
import FileSystemKit

/// "Keep both" naming: report.pdf becomes report (2).pdf, archive.tar.gz becomes archive (2).tar.gz.
public enum ConflictNaming {
    static let doubleExtensions = ["tar.gz", "tar.bz2", "tar.xz", "tar.zst"]

    public static func candidate(_ name: String, number: Int) -> String {
        precondition(number >= 2)
        let lower = name.lowercased()
        for ext in doubleExtensions where lower.hasSuffix("." + ext) && name.count > ext.count + 1 {
            let stem = String(name.dropLast(ext.count + 1))
            return "\(stem) (\(number)).\(name.suffix(ext.count))"
        }
        let ns = name as NSString
        let ext = ns.pathExtension
        // A leading dot (.bashrc) is part of the stem, not an extension.
        if ext.isEmpty || ns.deletingPathExtension.isEmpty { return "\(name) (\(number))" }
        return "\(ns.deletingPathExtension) (\(number)).\(ext)"
    }

    /// First candidate name for which `exists` is false. Gives up after `limit` tries.
    public static func uniqueName(for name: String, limit: Int = 1000,
                                  exists: (String) async throws -> Bool) async throws -> String {
        var n = 2
        while n < limit + 2 {
            let c = candidate(name, number: n)
            guard PosixPath.isSafeName(c) else { throw TransferError.unsafeName(c) }
            if try await !exists(c) { return c }
            n += 1
        }
        throw TransferError.noFreeName(name)
    }
}

public enum TransferError: Error, Equatable, Sendable {
    case unsafeName(String)
    case noFreeName(String)
    case sourceChangedWhileResuming(String)
    case notFound(UUID)
    case invalidTransition(from: String, to: String)
}
