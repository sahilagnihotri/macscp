import Foundation

/// Reads the text of an OpenSSH client config and produces one site per concrete `Host` alias.
///
/// Follows ssh_config rules where they matter here:
/// - The first value found for a keyword wins, across every `Host` block whose patterns match the alias,
///   so a trailing `Host *` supplies defaults.
/// - Aliases with wildcards (`*`, `?`) or negation (`!`) are not sites, only defaults for others.
/// - `Match` blocks are skipped (they depend on runtime conditions) and so is `Include`.
/// - `HostName` defaults to the alias; `Port` to 22; `User` to the current user name.
/// - `IdentityFile` makes the site a key file site, otherwise it uses the agent. Passwords are never imported.
public enum SSHConfigImporter {
    public struct Result: Equatable, Sendable {
        public var sites: [Site]
        /// Human readable notes about what was left out, for the import summary.
        public var warnings: [String]
    }

    private struct Block {
        var patterns: [String]
        var isMatch: Bool
        var values: [(key: String, value: String)] = []
    }

    public static func parse(_ text: String, defaultUser: String = NSUserName(), folder: String = "Imported from ssh_config") -> Result {
        var blocks: [Block] = []
        var warnings: [String] = []
        var current: Block?          // nil before the first Host line: global defaults
        var globals: [(key: String, value: String)] = []

        for rawLine in text.split(omittingEmptySubsequences: false, whereSeparator: \.isNewline) {
            guard let (key, value) = splitLine(String(rawLine)) else { continue }
            switch key {
            case "host":
                if let c = current { blocks.append(c) }
                current = Block(patterns: tokens(value), isMatch: false)
            case "match":
                if let c = current { blocks.append(c) }
                current = Block(patterns: [], isMatch: true)
                warnings.append("Skipped a Match block (it depends on conditions at connect time).")
            case "include":
                warnings.append("Skipped Include \(value): included files are not read.")
            default:
                if current == nil { globals.append((key, value)) } else { current!.values.append((key, value)) }
            }
        }
        if let c = current { blocks.append(c) }

        var seen = Set<String>()
        var sites: [Site] = []
        let aliases = blocks.filter { !$0.isMatch }.flatMap { $0.patterns }
        for alias in aliases where !isPattern(alias) && seen.insert(alias).inserted {
            func first(_ key: String) -> String? {
                if let g = globals.first(where: { $0.key == key }) { return g.value }
                for b in blocks where !b.isMatch && matches(b.patterns, alias) {
                    if let v = b.values.first(where: { $0.key == key }) { return v.value }
                }
                return nil
            }
            let host = first("hostname").map { $0.replacingOccurrences(of: "%h", with: alias) } ?? alias
            let port = first("port").flatMap { Int($0) } ?? 22
            let user = first("user") ?? defaultUser
            var site = Site(name: alias, folder: folder, host: host, port: port, username: user, auth: .agent)
            if let identity = first("identityfile"), identity.lowercased() != "none" {
                site.auth = .keyFile
                site.keyPath = identity
            }
            if let problem = site.validationError() {
                warnings.append("Skipped \(alias): \(problem)")
            } else {
                sites.append(site)
            }
        }
        return Result(sites: sites, warnings: warnings)
    }

    // MARK: parsing helpers

    /// "Key value", "Key=value" and "Key = value", with comments and quotes removed.
    static func splitLine(_ line: String) -> (String, String)? {
        let trimmed = line.trimmingCharacters(in: .whitespaces)
        if trimmed.isEmpty || trimmed.hasPrefix("#") { return nil }
        guard let sep = trimmed.firstIndex(where: { $0 == " " || $0 == "\t" || $0 == "=" }) else { return nil }
        let key = String(trimmed[..<sep]).lowercased()
        var rest = trimmed[trimmed.index(after: sep)...].trimmingCharacters(in: .whitespaces)
        if rest.hasPrefix("=") { rest = String(rest.dropFirst()).trimmingCharacters(in: .whitespaces) }
        // Strip a trailing comment that starts after whitespace, outside quotes.
        var out = "", inQuote = false, prevSpace = false
        for ch in rest {
            if ch == "\"" { inQuote.toggle(); out.append(ch); prevSpace = false; continue }
            if ch == "#", !inQuote, prevSpace { break }
            out.append(ch); prevSpace = (ch == " " || ch == "\t")
        }
        let value = out.trimmingCharacters(in: .whitespaces)
        if value.isEmpty { return nil }
        return (key, value)
    }

    static func tokens(_ value: String) -> [String] {
        var result: [String] = [], cur = "", inQuote = false
        for ch in value {
            if ch == "\"" { inQuote.toggle(); continue }
            if (ch == " " || ch == "\t") && !inQuote { if !cur.isEmpty { result.append(cur); cur = "" } }
            else { cur.append(ch) }
        }
        if !cur.isEmpty { result.append(cur) }
        return result
    }

    static func isPattern(_ s: String) -> Bool { s.contains("*") || s.contains("?") || s.hasPrefix("!") }

    /// ssh_config matching: at least one positive pattern matches and no negated pattern does.
    static func matches(_ patterns: [String], _ alias: String) -> Bool {
        var positive = false
        for p in patterns {
            if p.hasPrefix("!") { if glob(String(p.dropFirst()), alias) { return false } }
            else if glob(p, alias) { positive = true }
        }
        return positive
    }

    /// `*` matches any run, `?` any single character. Case sensitive, like ssh.
    static func glob(_ pattern: String, _ text: String) -> Bool {
        let p = Array(pattern), t = Array(text)
        var pi = 0, ti = 0, star = -1, mark = 0
        while ti < t.count {
            if pi < p.count, p[pi] == "?" || p[pi] == t[ti] { pi += 1; ti += 1 }
            else if pi < p.count, p[pi] == "*" { star = pi; mark = ti; pi += 1 }
            else if star >= 0 { pi = star + 1; mark += 1; ti = mark }
            else { return false }
        }
        while pi < p.count, p[pi] == "*" { pi += 1 }
        return pi == p.count
    }
}
