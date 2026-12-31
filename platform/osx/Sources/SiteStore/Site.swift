import Foundation
import SFTPKit

/// How a saved site proves who the user is. The secret itself (password or key passphrase) is never part
/// of the site: it lives in a `SecretStore` under `Site.secretAccount`.
public enum SiteAuth: String, Codable, Sendable, CaseIterable {
    case password, keyFile, agent
}

public enum SiteError: Error, Equatable, Sendable {
    case invalid(String)
    case duplicateName(String)
    case notFound
    /// The file on disk was written by a newer version of the app. We refuse to overwrite it.
    case newerFormat(Int)
    case io(String)
}

/// One saved connection, as shown in the login window tree.
public struct Site: Codable, Identifiable, Equatable, Sendable {
    public var id: UUID
    public var name: String
    /// Folder in the login tree, "" for the top level. Nested folders use "/" ("Work/Staging").
    public var folder: String
    public var host: String
    public var port: Int
    public var username: String
    public var auth: SiteAuth
    /// Private key path for `.keyFile`. A leading "~" is expanded when connecting.
    public var keyPath: String?
    /// Start directory on the server. Empty means the home directory.
    public var remoteDirectory: String
    public var localDirectory: String
    public var notes: String

    public init(id: UUID = UUID(), name: String, folder: String = "", host: String, port: Int = 22,
                username: String, auth: SiteAuth, keyPath: String? = nil,
                remoteDirectory: String = "", localDirectory: String = "", notes: String = "") {
        self.id = id; self.name = name; self.folder = folder; self.host = host; self.port = port
        self.username = username; self.auth = auth; self.keyPath = keyPath
        self.remoteDirectory = remoteDirectory; self.localDirectory = localDirectory; self.notes = notes
    }

    /// The account name used for this site's secret in a `SecretStore`.
    public var secretAccount: String { id.uuidString }

    /// Returns the first problem with this site, or nil.
    public func validationError() -> String? {
        if name.trimmingCharacters(in: .whitespaces).isEmpty { return "The site needs a name." }
        if name.contains("\n") || name.contains("\r") || name.contains("\0") { return "The site name contains a control character." }
        let h = host.trimmingCharacters(in: .whitespaces)
        if h.isEmpty { return "The host is empty." }
        if h.contains(where: { $0.isWhitespace || $0 == "/" || $0 == "\0" }) { return "The host contains characters that cannot be in a host name." }
        if h.hasPrefix("-") { return "The host cannot start with a dash." }
        if !(1...65535).contains(port) { return "The port must be between 1 and 65535." }
        if username.trimmingCharacters(in: .whitespaces).isEmpty { return "The user name is empty." }
        if username.contains("\n") || username.contains("\0") { return "The user name contains a control character." }
        if auth == .keyFile, (keyPath ?? "").trimmingCharacters(in: .whitespaces).isEmpty { return "Choose a private key file." }
        for part in folder.split(separator: "/", omittingEmptySubsequences: false) where !folder.isEmpty {
            if part.isEmpty || part == "." || part == ".." { return "The folder name is not valid." }
        }
        return nil
    }

    /// Builds the connection settings. The secret is whatever the caller read from the `SecretStore`:
    /// the password for `.password`, the key passphrase (or nil) for `.keyFile`, ignored for `.agent`.
    public func sftpConfig(secret: String?, knownHostsPath: String? = nil, prompter: HostKeyPrompter? = nil) throws -> SFTPConfig {
        if let problem = validationError() { throw SiteError.invalid(problem) }
        let method: SFTPAuth
        switch auth {
        case .password:
            guard let secret, !secret.isEmpty else { throw SiteError.invalid("No password is saved for this site.") }
            method = .password(secret)
        case .keyFile:
            let path = NSString(string: keyPath ?? "").expandingTildeInPath
            method = .keyFile(path: path, passphrase: (secret?.isEmpty ?? true) ? nil : secret)
        case .agent:
            method = .agent
        }
        if let knownHostsPath {
            return SFTPConfig(host: host.trimmingCharacters(in: .whitespaces), port: port, username: username, auth: method,
                              knownHostsPath: knownHostsPath, prompter: prompter)
        }
        return SFTPConfig(host: host.trimmingCharacters(in: .whitespaces), port: port, username: username, auth: method, prompter: prompter)
    }
}
