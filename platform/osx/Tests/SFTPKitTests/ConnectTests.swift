import Testing
import Foundation
import Darwin
@testable import SFTPKit
import TestSupport

/// A private ssh-agent on a temporary socket. Only the process started here is ever stopped.
final class PrivateAgent {
    let socket: String
    private let process = Process()
    private let dir: String

    init() throws {
        // Unix socket paths are limited to about 104 bytes, so keep the directory name short.
        dir = testTemporaryDirectory() + "ag\(UInt32.random(in: 0..<1_000_000))"
        try FileManager.default.createDirectory(atPath: dir, withIntermediateDirectories: true,
                                                attributes: [.posixPermissions: 0o700])
        socket = dir + "/s"
        process.executableURL = URL(fileURLWithPath: "/usr/bin/ssh-agent")
        process.arguments = ["-D", "-a", socket]
        process.standardOutput = FileHandle.nullDevice
        process.standardError = FileHandle.nullDevice
        try process.run()
        for _ in 0..<100 where !FileManager.default.fileExists(atPath: socket) { usleep(50_000) }
        guard FileManager.default.fileExists(atPath: socket) else {
            process.terminate()
            throw SFTPError.local("ssh-agent did not create \(socket)")
        }
    }

    func add(key: String) throws {
        let p = Process()
        p.executableURL = URL(fileURLWithPath: "/usr/bin/ssh-add")
        p.arguments = [key]
        p.environment = ["SSH_AUTH_SOCK": socket]
        p.standardOutput = FileHandle.nullDevice
        p.standardError = FileHandle.nullDevice
        try p.run(); p.waitUntilExit()
        guard p.terminationStatus == 0 else { throw SFTPError.local("ssh-add failed for \(key)") }
    }

    func stop() {
        process.terminate()
        process.waitUntilExit()
        try? FileManager.default.removeItem(atPath: dir)
    }
}

/// SSH_AUTH_SOCK is process wide, so the agent tests run one at a time.
@Suite(.serialized) struct AgentAuthTests {
    private func withAgentSocket<T>(_ path: String, _ body: () async throws -> T) async rethrows -> T {
        let old = getenv("SSH_AUTH_SOCK").map { String(cString: $0) }
        setenv("SSH_AUTH_SOCK", path, 1)
        defer { if let old { setenv("SSH_AUTH_SOCK", old, 1) } else { unsetenv("SSH_AUTH_SOCK") } }
        return try await body()
    }

    @Test func connectsWithKeyHeldByAgent() async throws {
        let agent = try PrivateAgent(); defer { agent.stop() }
        try agent.add(key: TestServer.plainKey)
        try await withAgentSocket(agent.socket) {
            let s = SFTPSession(config: TestServer.config(auth: .agent))
            try await s.connect()
            #expect(await s.isConnected)
            #expect(try await s.realpath(".").hasPrefix("/"))
            await s.disconnect()
        }
    }

    @Test func agentWithNoKeysIsAuthFailure() async throws {
        let agent = try PrivateAgent(); defer { agent.stop() }
        try await withAgentSocket(agent.socket) {
            let s = SFTPSession(config: TestServer.config(auth: .agent))
            do { try await s.connect(); Issue.record("must not connect without keys") }
            catch SFTPError.authenticationFailed(let m) { #expect(m.contains("no keys")) }
            #expect(await !s.isConnected)
        }
    }

    @Test func agentHoldingOnlyAnUnauthorisedKeyIsAuthFailure() async throws {
        let agent = try PrivateAgent(); defer { agent.stop() }
        // A key the server has never seen.
        let dir = testTemporaryDirectory() + "k\(UInt32.random(in: 0..<1_000_000))"
        try FileManager.default.createDirectory(atPath: dir, withIntermediateDirectories: true,
                                                attributes: [.posixPermissions: 0o700])
        defer { try? FileManager.default.removeItem(atPath: dir) }
        let gen = Process()
        gen.executableURL = URL(fileURLWithPath: "/usr/bin/ssh-keygen")
        gen.arguments = ["-q", "-t", "ed25519", "-N", "", "-f", dir + "/k"]
        try gen.run(); gen.waitUntilExit()
        try agent.add(key: dir + "/k")
        try await withAgentSocket(agent.socket) {
            let s = SFTPSession(config: TestServer.config(auth: .agent))
            do { try await s.connect(); Issue.record("unauthorised key must not log in") }
            catch SFTPError.authenticationFailed(let m) { #expect(m.contains("no agent key accepted")) }
        }
    }

    @Test func unreachableAgentSocketIsAuthFailure() async throws {
        try await withAgentSocket("/nonexistent/agent.sock") {
            let s = SFTPSession(config: TestServer.config(auth: .agent))
            do { try await s.connect(); Issue.record("must not connect") }
            catch SFTPError.authenticationFailed(let m) { #expect(m.contains("cannot reach ssh-agent")) }
        }
    }
}

/// A TCP listener the test controls, for the paths a real server cannot produce.
final class Listener {
    let fd: Int32
    let port: Int

    /// `family` is AF_INET or AF_INET6. `backlog` 0 lets a test fill the accept queue.
    init(family: Int32, backlog: Int32 = 8) throws {
        let sfd = socket(family, SOCK_STREAM, 0)
        guard sfd >= 0 else { throw SFTPError.local("socket: \(String(cString: strerror(errno)))") }
        var one: Int32 = 1
        setsockopt(sfd, SOL_SOCKET, SO_REUSEADDR, &one, socklen_t(MemoryLayout<Int32>.size))
        var storage = sockaddr_storage()
        var length = socklen_t(MemoryLayout<sockaddr_storage>.size)
        func fail(_ what: String) -> SFTPError {
            let e = SFTPError.local("\(what): \(String(cString: strerror(errno)))")
            Darwin.close(sfd)
            return e
        }
        let bound: Int32 = withUnsafeMutablePointer(to: &storage) { sp in
            sp.withMemoryRebound(to: sockaddr.self, capacity: 1) { sa in
                if family == AF_INET6 {
                    var a = sockaddr_in6()
                    a.sin6_len = UInt8(MemoryLayout<sockaddr_in6>.size)
                    a.sin6_family = sa_family_t(AF_INET6)
                    a.sin6_addr = in6addr_loopback
                    return withUnsafePointer(to: &a) {
                        $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { bind(sfd, $0, socklen_t(MemoryLayout<sockaddr_in6>.size)) }
                    }
                }
                var a = sockaddr_in()
                a.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
                a.sin_family = sa_family_t(AF_INET)
                a.sin_addr = in_addr(s_addr: UInt32(0x7f000001).bigEndian)
                return withUnsafePointer(to: &a) {
                    $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { bind(sfd, $0, socklen_t(MemoryLayout<sockaddr_in>.size)) }
                }
            }
        }
        guard bound == 0 else { throw fail("bind") }
        guard listen(sfd, backlog) == 0 else { throw fail("listen") }
        let named: Int32 = withUnsafeMutablePointer(to: &storage) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { getsockname(sfd, $0, &length) }
        }
        guard named == 0 else { throw fail("getsockname") }
        let p: UInt16 = withUnsafePointer(to: &storage) {
            $0.withMemoryRebound(to: sockaddr_in.self, capacity: 1) { UInt16(bigEndian: $0.pointee.sin_port) }
        }
        // sin_port and sin6_port sit at the same offset, so one read serves both families.
        fd = sfd
        port = Int(p)
    }

    deinit { Darwin.close(fd) }
}

@Suite(.serialized) struct ConnectPathTests {
    @Test func connectsOverIPv6Loopback() throws {
        let l = try Listener(family: AF_INET6)
        let fd = try SFTPSession.openSocket(host: "::1", port: l.port, timeout: 2)
        defer { Darwin.close(fd) }
        var addr = sockaddr_storage(); var len = socklen_t(MemoryLayout<sockaddr_storage>.size)
        withUnsafeMutablePointer(to: &addr) { $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { _ = getpeername(fd, $0, &len) } }
        #expect(Int32(addr.ss_family) == AF_INET6, "the connection must really be IPv6")
    }

    @Test func fallsBackToIPv4WhenNameResolvesToBoth() throws {
        // "localhost" can resolve to ::1 first. Only IPv4 is listening, so the second address must be tried.
        let l = try Listener(family: AF_INET)
        let fd = try SFTPSession.openSocket(host: "localhost", port: l.port, timeout: 2)
        Darwin.close(fd)
    }

    @Test func unresolvableNameIsConnectionFailed() async throws {
        let cfg = SFTPConfig(host: "no-such-host.invalid", port: 22, username: "x", auth: .password("x"),
                             knownHostsPath: TestServer.tempKnownHosts(), connectTimeout: 2)
        let s = SFTPSession(config: cfg)
        do { try await s.connect(); Issue.record("must not connect") }
        catch SFTPError.connectionFailed(let m) { #expect(m.contains("cannot resolve")) }
    }

    @Test func connectTimeoutFollowsTheConfiguredLimit() throws {
        // 192.0.2.1 is TEST-NET-1 (RFC 5737): never routed, so the SYN goes unanswered and only the
        // poll timeout can end the attempt. On a machine with no route at all the OS fails at once with
        // "unreachable" instead, which this test reports as a failure rather than a silent pass.
        let start = Date()
        do {
            let fd = try SFTPSession.openSocket(host: "192.0.2.1", port: 22, timeout: 0.5)
            Darwin.close(fd)
            Issue.record("TEST-NET-1 must never accept a connection")
        } catch SFTPError.connectionFailed(let m) {
            #expect(m.contains("timed out"), "expected a timeout, got: \(m) (no route on this machine?)")
        }
        let elapsed = Date().timeIntervalSince(start)
        #expect(elapsed >= 0.4 && elapsed < 3, "timeout took \(elapsed)s, configured 0.5s")
    }

    @Test func silentServerFailsTheHandshakeInsteadOfHanging() async throws {
        // Accepts at the TCP level and never sends the SSH banner.
        let l = try Listener(family: AF_INET)
        let cfg = SFTPConfig(host: "127.0.0.1", port: l.port, username: "x", auth: .password("x"),
                             knownHostsPath: TestServer.tempKnownHosts(), connectTimeout: 2, operationTimeoutMs: 500)
        let s = SFTPSession(config: cfg)
        let start = Date()
        do { try await s.connect(); Issue.record("must not connect") }
        catch SFTPError.handshakeFailed { }
        #expect(Date().timeIntervalSince(start) < 5)
        #expect(await !s.isConnected)
    }
}
