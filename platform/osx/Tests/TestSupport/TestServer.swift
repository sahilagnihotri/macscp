import Foundation
import SFTPKit

/// Where tests put scratch files, with a trailing slash. MACSCP_TEST_TMP overrides the system default,
/// for runners (xctest under Rosetta) that reset TMPDIR to a place the sandbox does not allow.
public func testTemporaryDirectory() -> String {
    var d = ProcessInfo.processInfo.environment["MACSCP_TEST_TMP"] ?? NSTemporaryDirectory()
    if !d.hasSuffix("/") { d += "/" }
    return d
}

/// The disposable container from shared/test-server/sftp-server.sh. Tests fail, never skip, when it is down.
public enum TestServer {
    public static let host = "127.0.0.1"
    public static let port = 2222
    public static let user = "tester"
    public static let password = "testpass"
    public static let passphrase = "testphrase"
    public static let keyDir: String = {
        // <root>/platform/osx/Tests/TestSupport/TestServer.swift
        var root = URL(fileURLWithPath: #filePath)
        for _ in 0..<5 { root.deleteLastPathComponent() }
        return root.appendingPathComponent("shared/test-server/.keys").path
    }()
    public static var plainKey: String { keyDir + "/id_ed25519" }
    public static var passphraseKey: String { keyDir + "/id_ed25519_pass" }

    public static func tempKnownHosts() -> String {
        let dir = testTemporaryDirectory() + "macscp-kh-\(UUID().uuidString)"
        return dir + "/known_hosts"
    }

    public struct TrustAll: HostKeyPrompter {
        public init() {}
        public func decide(for key: HostKeyInfo) async -> HostKeyDecision { .trustAndSave }
    }
    public struct Reject: HostKeyPrompter {
        public init() {}
        public func decide(for key: HostKeyInfo) async -> HostKeyDecision { .reject }
    }

    public static func config(auth: SFTPAuth? = nil, knownHosts: String? = nil,
                              prompter: HostKeyPrompter? = TrustAll()) -> SFTPConfig {
        SFTPConfig(host: host, port: port, username: user, auth: auth ?? .password(password),
                   knownHostsPath: knownHosts ?? tempKnownHosts(), prompter: prompter)
    }

    public static func connected(auth: SFTPAuth? = nil) async throws -> SFTPSession {
        let s = SFTPSession(config: config(auth: auth))
        try await s.connect()
        return s
    }
}

/// A connected session plus a unique remote scratch directory that is deleted afterwards.
public struct Scratch: Sendable {
    public let session: SFTPSession
    public let base: String
    public func path(_ name: String) -> String { base + "/" + name }

    public static func make() async throws -> Scratch {
        let s = try await TestServer.connected()
        let base = "/home/tester/data/t-\(UUID().uuidString)"
        try await s.mkdir(base)
        return Scratch(session: s, base: base)
    }

    public func cleanup() async {
        try? await session.chmodTree(base)
        try? await session.removeRecursive(base)
        await session.disconnect()
    }
}

extension SFTPSession {
    /// Test helper: make every directory under `path` traversable again so cleanup can delete it.
    public func chmodTree(_ path: String) throws {
        guard let e = try? lstat(path), e.isDirectory else { return }
        try chmod(path, mode: 0o755)
        for c in (try? list(path)) ?? [] { try chmodTree(path + "/" + c.name) }
    }
}

/// Local scratch directory, removed by cleanup().
public struct LocalScratch: Sendable {
    public let dir: URL
    public static func make() throws -> LocalScratch {
        let d = URL(fileURLWithPath: testTemporaryDirectory()).appendingPathComponent("macscp-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: d, withIntermediateDirectories: true)
        return LocalScratch(dir: d)
    }
    public func url(_ name: String) -> URL { dir.appendingPathComponent(name) }
    public func write(_ name: String, _ data: Data) throws -> URL { let u = url(name); try data.write(to: u); return u }
    public func cleanup() { try? FileManager.default.removeItem(at: dir) }
    public var contents: [String] { (try? FileManager.default.contentsOfDirectory(atPath: dir.path)) ?? [] }
}

public func randomData(_ count: Int) -> Data {
    var d = Data(count: count)
    d.withUnsafeMutableBytes { if let base = $0.baseAddress, count > 0 { arc4random_buf(base, count) } }
    return d
}

public final class Counter: @unchecked Sendable {
    private let lock = NSLock()
    private var _values: [Int64] = []
    public init() {}
    public func add(_ v: Int64) { lock.lock(); _values.append(v); lock.unlock() }
    public var values: [Int64] { lock.lock(); defer { lock.unlock() }; return _values }
}
