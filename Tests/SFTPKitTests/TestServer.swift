import Foundation
@testable import SFTPKit

/// Where tests put scratch files, with a trailing slash. MACSCP_TEST_TMP overrides the system default,
/// for runners (xctest under Rosetta) that reset TMPDIR to a place the sandbox does not allow.
func testTemporaryDirectory() -> String {
    var d = ProcessInfo.processInfo.environment["MACSCP_TEST_TMP"] ?? NSTemporaryDirectory()
    if !d.hasSuffix("/") { d += "/" }
    return d
}

/// The disposable container from scripts/test/sftp-server.sh. Tests fail, never skip, when it is down.
enum TestServer {
    static let host = "127.0.0.1"
    static let port = 2222
    static let user = "tester"
    static let password = "testpass"
    static let passphrase = "testphrase"
    static let keyDir: String = {
        let root = URL(fileURLWithPath: #filePath).deletingLastPathComponent()
            .deletingLastPathComponent().deletingLastPathComponent()
        return root.appendingPathComponent("scripts/test/.keys").path
    }()
    static var plainKey: String { keyDir + "/id_ed25519" }
    static var passphraseKey: String { keyDir + "/id_ed25519_pass" }

    static func tempKnownHosts() -> String {
        let dir = testTemporaryDirectory() + "macscp-kh-\(UUID().uuidString)"
        return dir + "/known_hosts"
    }

    struct TrustAll: HostKeyPrompter {
        func decide(for key: HostKeyInfo) async -> HostKeyDecision { .trustAndSave }
    }
    struct Reject: HostKeyPrompter {
        func decide(for key: HostKeyInfo) async -> HostKeyDecision { .reject }
    }

    static func config(auth: SFTPAuth? = nil, knownHosts: String? = nil,
                       prompter: HostKeyPrompter? = TrustAll()) -> SFTPConfig {
        SFTPConfig(host: host, port: port, username: user, auth: auth ?? .password(password),
                   knownHostsPath: knownHosts ?? tempKnownHosts(), prompter: prompter)
    }

    static func connected(auth: SFTPAuth? = nil) async throws -> SFTPSession {
        let s = SFTPSession(config: config(auth: auth))
        try await s.connect()
        return s
    }
}
