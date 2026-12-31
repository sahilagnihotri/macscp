import Foundation

public enum SFTPKitInfo { public static let name = "SFTPKit" }

/// How to prove who you are to the server.
public enum SFTPAuth: Sendable {
    case password(String)
    /// Private key file. The public key is derived from it. Passphrase only if the key is encrypted.
    case keyFile(path: String, passphrase: String?)
    /// Keys held by the running ssh-agent (SSH_AUTH_SOCK).
    case agent
}

public struct HostKeyInfo: Sendable, Equatable {
    public let host: String
    public let port: Int
    public let keyType: String
    /// "SHA256:<base64 without padding>", the same format OpenSSH prints.
    public let fingerprint: String
    public let rawKey: Data

    public init(host: String, port: Int, keyType: String, fingerprint: String, rawKey: Data) {
        self.host = host; self.port = port; self.keyType = keyType
        self.fingerprint = fingerprint; self.rawKey = rawKey
    }
}

public enum HostKeyDecision: Sendable {
    case trustAndSave
    case trustOnce
    case reject
}

/// Asked only for hosts that are not in known_hosts. A key that CHANGED is never offered here.
public protocol HostKeyPrompter: Sendable {
    func decide(for key: HostKeyInfo) async -> HostKeyDecision
}

public struct SFTPConfig: Sendable {
    public var host: String
    public var port: Int
    public var username: String
    public var auth: SFTPAuth
    public var knownHostsPath: String
    /// nil means unknown hosts are rejected.
    public var prompter: HostKeyPrompter?
    public var connectTimeout: TimeInterval
    public var operationTimeoutMs: Int

    public init(host: String, port: Int = 22, username: String, auth: SFTPAuth,
                knownHostsPath: String = NSString(string: "~/.ssh/known_hosts").expandingTildeInPath,
                prompter: HostKeyPrompter? = nil,
                connectTimeout: TimeInterval = 10, operationTimeoutMs: Int = 30_000) {
        self.host = host; self.port = port; self.username = username; self.auth = auth
        self.knownHostsPath = knownHostsPath; self.prompter = prompter
        self.connectTimeout = connectTimeout; self.operationTimeoutMs = operationTimeoutMs
    }
}

public enum SFTPError: Error, Equatable, Sendable {
    case connectionFailed(String)
    case handshakeFailed(String)
    case hostKeyRejected(HostKeyInfo)
    case hostKeyChanged(HostKeyInfo)
    case authenticationFailed(String)
    case notConnected
    case alreadyConnected
    case noSuchFile(String)
    case permissionDenied(String)
    case alreadyExists(String)
    case cancelled
    case sftp(code: Int, message: String)
    case ssh(code: Int, message: String)
    case local(String)
}

public struct SFTPEntry: Sendable, Equatable {
    public let name: String
    public let size: UInt64
    /// Full st_mode: file type bits plus permission bits.
    public let mode: UInt32
    public let modified: Date
    public let uid: UInt32
    public let gid: UInt32

    public var permissions: UInt32 { mode & 0o7777 }
    public var isDirectory: Bool { mode & 0o170000 == 0o040000 }
    public var isSymlink: Bool { mode & 0o170000 == 0o120000 }
    public var isRegularFile: Bool { mode & 0o170000 == 0o100000 }
}
