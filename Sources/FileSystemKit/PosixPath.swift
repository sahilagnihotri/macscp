import Foundation

/// Path rules shared by both panes. Both the local Mac side and the SFTP side use POSIX paths.
public enum PosixPath {
    public static func join(_ base: String, _ name: String) -> String {
        if base.isEmpty { return name }
        return base.hasSuffix("/") ? base + name : base + "/" + name
    }

    /// "/a/b" gives "/a", "/a" gives "/", "/" gives "/". No trailing slash handling beyond that.
    public static func parent(_ path: String) -> String {
        let trimmed = path.count > 1 && path.hasSuffix("/") ? String(path.dropLast()) : path
        guard let slash = trimmed.lastIndex(of: "/") else { return "." }
        if slash == trimmed.startIndex { return "/" }
        return String(trimmed[..<slash])
    }

    public static func lastComponent(_ path: String) -> String {
        let trimmed = path.count > 1 && path.hasSuffix("/") ? String(path.dropLast()) : path
        if trimmed == "/" { return "/" }
        guard let slash = trimmed.lastIndex(of: "/") else { return trimmed }
        return String(trimmed[trimmed.index(after: slash)...])
    }

    /// A single path component that is safe to create under a directory: not empty, not "." or "..",
    /// no slash, no NUL, no newline. Names that fail this are never joined onto a destination path.
    public static func isSafeName(_ name: String) -> Bool {
        if name.isEmpty || name == "." || name == ".." { return false }
        return !name.unicodeScalars.contains { $0 == "/" || $0 == "\0" || $0 == "\n" || $0 == "\r" }
    }

    /// Whether a recursive delete may start at `path`. Refuses anything that is not absolute and
    /// normalised, the root, the home directory, any parent of the home directory, and top level
    /// directories such as /tmp or /Users. This is a last line of defence against a bug that builds
    /// the wrong path, not a substitute for the UI confirmation.
    public static func isDeletable(_ path: String, home: String) -> Bool {
        guard path.hasPrefix("/"), !path.unicodeScalars.contains("\0") else { return false }
        let parts = path.split(separator: "/", omittingEmptySubsequences: false).dropFirst()
        // A trailing slash is the only empty component allowed.
        let comps = parts.last == "" ? Array(parts.dropLast()) : Array(parts)
        guard !comps.isEmpty, !comps.contains(where: { $0.isEmpty || $0 == "." || $0 == ".." }) else { return false }
        guard comps.count >= 2 else { return false }
        let normalised = "/" + comps.joined(separator: "/")
        let homeNorm = normalise(home)
        if normalised == homeNorm { return false }
        if homeNorm.hasPrefix(normalised + "/") { return false }
        return true
    }

    private static func normalise(_ p: String) -> String {
        let comps = p.split(separator: "/").map(String.init)
        return "/" + comps.joined(separator: "/")
    }
}
