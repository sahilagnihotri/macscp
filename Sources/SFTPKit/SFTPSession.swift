import Foundation
import Darwin
import CSSH

private let libssh2Ready: Bool = libssh2_init(0) == 0

/// One SSH connection with one SFTP channel.
///
/// libssh2 sessions are not thread safe and its calls block, so every call runs on this actor's own
/// serial dispatch queue (a custom executor). Never share one session between concurrent transfers:
/// the transfer engine opens one session per transfer.
public actor SFTPSession {
    private let queue = DispatchSerialQueue(label: "macscp.sftp.session")
    public nonisolated var unownedExecutor: UnownedSerialExecutor { queue.asUnownedSerialExecutor() }

    public let config: SFTPConfig
    nonisolated(unsafe) var session: OpaquePointer?
    nonisolated(unsafe) var sftp: OpaquePointer?
    var sock: Int32 = -1
    var hostHasRecordedKeys = false

    public init(config: SFTPConfig) { self.config = config }

    deinit { SFTPSession.release(sftp: sftp, session: session, sock: sock) }

    public var isConnected: Bool { sftp != nil }

    // MARK: connect

    public func connect() async throws {
        guard session == nil else { throw SFTPError.alreadyConnected }
        guard libssh2Ready else { throw SFTPError.connectionFailed("libssh2 init failed") }
        sock = try SFTPSession.openSocket(host: config.host, port: config.port, timeout: config.connectTimeout)
        guard let s = libssh2_session_init_ex(nil, nil, nil, nil) else {
            teardown(); throw SFTPError.connectionFailed("cannot create SSH session")
        }
        session = s
        libssh2_session_set_blocking(s, 1)
        libssh2_session_set_timeout(s, config.operationTimeoutMs)
        let known: KnownHosts
        do { known = try KnownHosts(session: s, path: config.knownHostsPath) } catch { teardown(); throw error }
        defer { known.free() }
        let recorded = known.recordedKeyTypes(host: config.host, port: config.port)
        hostHasRecordedKeys = recorded.hasEntries
        if let pref = KnownHosts.hostKeyPreference(recorded: recorded.names) {
            _ = libssh2_session_method_pref(s, LIBSSH2_METHOD_HOSTKEY, pref)
        }
        do {
            let rc = libssh2_session_handshake(s, sock)
            guard rc == 0 else { throw SFTPError.handshakeFailed(lastMessage()) }
            try await verifyHostKey(known)
            try authenticate()
            guard let ch = libssh2_sftp_init(s) else {
                throw SFTPError.connectionFailed("SFTP subsystem unavailable: \(lastMessage())")
            }
            sftp = ch
        } catch {
            teardown()
            throw error
        }
    }

    public func disconnect() { teardown() }

    func teardown() {
        SFTPSession.release(sftp: sftp, session: session, sock: sock)
        sftp = nil; session = nil; sock = -1
    }

    /// Static so deinit (which is not actor isolated) can share it.
    private static func release(sftp: OpaquePointer?, session: OpaquePointer?, sock: Int32) {
        if let ch = sftp { libssh2_sftp_shutdown(ch) }
        if let s = session {
            libssh2_session_disconnect_ex(s, SSH_DISCONNECT_BY_APPLICATION, "bye", "")
            libssh2_session_free(s)
        }
        if sock >= 0 { close(sock) }
    }

    func lastMessage() -> String {
        guard let s = session else { return "no session" }
        var msg: UnsafeMutablePointer<CChar>? = nil
        var len: Int32 = 0
        let code = libssh2_session_last_error(s, &msg, &len, 0)
        return "\(msg.map { String(cString: $0) } ?? "unknown") (\(code))"
    }

    // MARK: host key

    private func verifyHostKey(_ known: KnownHosts) async throws {
        guard let s = session else { throw SFTPError.notConnected }
        var len = 0
        var type: Int32 = 0
        guard let raw = libssh2_session_hostkey(s, &len, &type), len > 0 else {
            throw SFTPError.handshakeFailed("server sent no host key")
        }
        let key = Data(bytes: raw, count: len)
        guard let hash = libssh2_hostkey_hash(s, LIBSSH2_HOSTKEY_HASH_SHA256) else {
            throw SFTPError.handshakeFailed("cannot hash host key")
        }
        let digest = Data(bytes: hash, count: 32)
        let fp = "SHA256:" + digest.base64EncodedString().replacingOccurrences(of: "=", with: "")
        let info = HostKeyInfo(host: config.host, port: config.port,
                               keyType: SFTPSession.keyTypeName(type), fingerprint: fp, rawKey: key)

        switch known.check(host: config.host, port: config.port, key: key, type: type) {
        case .match:
            return
        case .mismatch:
            throw SFTPError.hostKeyChanged(info)
        case .notFound:
            // Keys are recorded for this host but none matches what the server offered: treat as changed,
            // never as a new host, or a man in the middle could offer a different key type.
            if hostHasRecordedKeys { throw SFTPError.hostKeyChanged(info) }
            guard let prompter = config.prompter else { throw SFTPError.hostKeyRejected(info) }
            switch await prompter.decide(for: info) {
            case .reject: throw SFTPError.hostKeyRejected(info)
            case .trustOnce: return
            case .trustAndSave: try known.add(host: config.host, port: config.port, key: key, type: type)
            }
        }
    }

    static func keyTypeName(_ t: Int32) -> String {
        switch t {
        case LIBSSH2_HOSTKEY_TYPE_RSA: return "ssh-rsa"
        case LIBSSH2_HOSTKEY_TYPE_DSS: return "ssh-dss"
        case LIBSSH2_HOSTKEY_TYPE_ECDSA_256: return "ecdsa-sha2-nistp256"
        case LIBSSH2_HOSTKEY_TYPE_ECDSA_384: return "ecdsa-sha2-nistp384"
        case LIBSSH2_HOSTKEY_TYPE_ECDSA_521: return "ecdsa-sha2-nistp521"
        case LIBSSH2_HOSTKEY_TYPE_ED25519: return "ssh-ed25519"
        default: return "unknown"
        }
    }

    // MARK: authentication

    private func authenticate() throws {
        guard let s = session else { throw SFTPError.notConnected }
        let user = config.username
        switch config.auth {
        case .password(let pw):
            let rc = libssh2_userauth_password_ex(s, user, UInt32(user.utf8.count), pw, UInt32(pw.utf8.count), nil)
            guard rc == 0 else { throw SFTPError.authenticationFailed("password rejected: \(lastMessage())") }
        case .keyFile(let path, let pass):
            guard FileManager.default.isReadableFile(atPath: path) else {
                throw SFTPError.authenticationFailed("cannot read key file \(path)")
            }
            let rc = libssh2_userauth_publickey_fromfile_ex(s, user, UInt32(user.utf8.count), nil, path, pass)
            guard rc == 0 else { throw SFTPError.authenticationFailed("key rejected: \(lastMessage())") }
        case .agent:
            try authenticateWithAgent(s, user: user)
        }
    }

    private func authenticateWithAgent(_ s: OpaquePointer, user: String) throws {
        guard let agent = libssh2_agent_init(s) else { throw SFTPError.authenticationFailed("agent init failed") }
        defer { libssh2_agent_disconnect(agent); libssh2_agent_free(agent) }
        guard libssh2_agent_connect(agent) == 0 else {
            throw SFTPError.authenticationFailed("cannot reach ssh-agent (SSH_AUTH_SOCK)")
        }
        guard libssh2_agent_list_identities(agent) == 0 else {
            throw SFTPError.authenticationFailed("cannot list agent identities")
        }
        var prev: UnsafeMutablePointer<libssh2_agent_publickey>? = nil
        var tried = 0
        while true {
            var identity: UnsafeMutablePointer<libssh2_agent_publickey>? = nil
            let rc = libssh2_agent_get_identity(agent, &identity, prev)
            if rc != 0 { break }
            guard let id = identity else { break }
            tried += 1
            if libssh2_agent_userauth(agent, user, id) == 0 { return }
            prev = id
        }
        throw SFTPError.authenticationFailed(tried == 0 ? "ssh-agent holds no keys" : "no agent key accepted (\(tried) tried)")
    }

    // MARK: socket

    static func openSocket(host: String, port: Int, timeout: TimeInterval) throws -> Int32 {
        var hints = addrinfo()
        hints.ai_family = AF_UNSPEC
        hints.ai_socktype = SOCK_STREAM
        var res: UnsafeMutablePointer<addrinfo>?
        let gai = getaddrinfo(host, String(port), &hints, &res)
        guard gai == 0, let first = res else {
            throw SFTPError.connectionFailed("cannot resolve \(host): \(String(cString: gai_strerror(gai)))")
        }
        defer { freeaddrinfo(first) }
        var lastErr = "no address"
        var p: UnsafeMutablePointer<addrinfo>? = first
        while let ai = p?.pointee {
            defer { p = ai.ai_next }
            let fd = socket(ai.ai_family, ai.ai_socktype, ai.ai_protocol)
            if fd < 0 { lastErr = String(cString: strerror(errno)); continue }
            var one: Int32 = 1
            setsockopt(fd, SOL_SOCKET, SO_NOSIGPIPE, &one, socklen_t(MemoryLayout<Int32>.size))
            let flags = fcntl(fd, F_GETFL)
            _ = fcntl(fd, F_SETFL, flags | O_NONBLOCK)
            var rc = Darwin.connect(fd, ai.ai_addr, ai.ai_addrlen)
            if rc != 0 && errno == EINPROGRESS {
                var pfd = pollfd(fd: fd, events: Int16(POLLOUT), revents: 0)
                let pr = poll(&pfd, 1, Int32(timeout * 1000))
                if pr == 1 {
                    var soErr: Int32 = 0
                    var l = socklen_t(MemoryLayout<Int32>.size)
                    getsockopt(fd, SOL_SOCKET, SO_ERROR, &soErr, &l)
                    if soErr == 0 { rc = 0 } else { errno = soErr }
                } else if pr == 0 { errno = ETIMEDOUT }
            }
            if rc == 0 {
                _ = fcntl(fd, F_SETFL, flags)
                return fd
            }
            lastErr = String(cString: strerror(errno))
            close(fd)
        }
        throw SFTPError.connectionFailed("cannot connect to \(host):\(port): \(lastErr)")
    }

    // MARK: test hooks

    /// Kills the TCP connection under the session, to simulate a network drop in tests.
    func dropConnectionForTesting() {
        if sock >= 0 { shutdown(sock, SHUT_RDWR) }
    }
}
