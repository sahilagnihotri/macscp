import Testing
import Foundation
import CSSH

/// Real libssh2 round trip against the disposable container (shared/test-server/sftp-server.sh start).
/// Fails loudly if the server is not running, so a missing server can never look like a pass.
@Test func libssh2ListsHomeOverSFTP() throws {
    #expect(String(cString: libssh2_version(0)).hasPrefix("1.11"))
    #expect(libssh2_init(0) == 0)
    defer { libssh2_exit() }

    let sock = socket(AF_INET, SOCK_STREAM, 0)
    #expect(sock >= 0)
    defer { close(sock) }
    var addr = sockaddr_in()
    addr.sin_family = sa_family_t(AF_INET)
    addr.sin_port = UInt16(2222).bigEndian
    addr.sin_addr.s_addr = inet_addr("127.0.0.1")
    let rc = withUnsafePointer(to: &addr) {
        $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { connect(sock, $0, socklen_t(MemoryLayout<sockaddr_in>.size)) }
    }
    try #require(rc == 0, "test server not running: shared/test-server/sftp-server.sh start")

    let session = try #require(libssh2_session_init_ex(nil, nil, nil, nil))
    defer { libssh2_session_free(session) }
    #expect(libssh2_session_handshake(session, sock) == 0)
    #expect(libssh2_hostkey_hash(session, LIBSSH2_HOSTKEY_HASH_SHA256) != nil)

    let auth = libssh2_userauth_password_ex(session, "tester", 6, "testpass", 8, nil)
    try #require(auth == 0, "password auth failed")

    let sftp = try #require(libssh2_sftp_init(session))
    defer { libssh2_sftp_shutdown(sftp) }
    let path = "."
    let opened = libssh2_sftp_open_ex(sftp, path, UInt32(path.utf8.count), 0, 0, LIBSSH2_SFTP_OPENDIR)
    var msg: UnsafeMutablePointer<CChar>? = nil
    var msgLen: Int32 = 0
    let sessErr = libssh2_session_last_error(session, &msg, &msgLen, 0)
    let diag = "session err \(sessErr) \(msg.map { String(cString: $0) } ?? "-"), sftp err \(libssh2_sftp_last_error(sftp))"
    let dir = try #require(opened, Comment(rawValue: diag))
    defer { libssh2_sftp_close_handle(dir) }
    var names: [String] = []
    var buf = [CChar](repeating: 0, count: 512)
    var attrs = LIBSSH2_SFTP_ATTRIBUTES()
    while true {
        let n = libssh2_sftp_readdir_ex(dir, &buf, buf.count, nil, 0, &attrs)
        if n <= 0 { break }
        names.append(String(decoding: buf.prefix(Int(n)).map { UInt8(bitPattern: $0) }, as: UTF8.self))
    }
    #expect(names.contains("data"))
}
