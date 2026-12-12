import Foundation
import CommonCrypto
import CSSH

enum KnownHostsResult { case match, mismatch, notFound }

/// Thin wrapper over libssh2's known_hosts API, which understands OpenSSH files including hashed hosts.
struct KnownHosts {
    let path: String
    let handle: OpaquePointer

    init(session: OpaquePointer, path: String) throws {
        guard let h = libssh2_knownhost_init(session) else { throw SFTPError.local("known_hosts init failed") }
        self.handle = h
        self.path = path
        if FileManager.default.fileExists(atPath: path) {
            let n = libssh2_knownhost_readfile(h, path, LIBSSH2_KNOWNHOST_FILE_OPENSSH)
            if n < 0 { throw SFTPError.local("cannot read known_hosts at \(path) (\(n))") }
        }
    }

    func free() { libssh2_knownhost_free(handle) }

    private static func keyBits(_ hostkeyType: Int32) -> Int32 {
        switch hostkeyType {
        case LIBSSH2_HOSTKEY_TYPE_RSA: return LIBSSH2_KNOWNHOST_KEY_SSHRSA
        case LIBSSH2_HOSTKEY_TYPE_DSS: return LIBSSH2_KNOWNHOST_KEY_SSHDSS
        case LIBSSH2_HOSTKEY_TYPE_ECDSA_256: return LIBSSH2_KNOWNHOST_KEY_ECDSA_256
        case LIBSSH2_HOSTKEY_TYPE_ECDSA_384: return LIBSSH2_KNOWNHOST_KEY_ECDSA_384
        case LIBSSH2_HOSTKEY_TYPE_ECDSA_521: return LIBSSH2_KNOWNHOST_KEY_ECDSA_521
        default: return LIBSSH2_KNOWNHOST_KEY_ED25519
        }
    }

    private static func mask(_ hostkeyType: Int32) -> Int32 {
        LIBSSH2_KNOWNHOST_TYPE_PLAIN | LIBSSH2_KNOWNHOST_KEYENC_RAW | keyBits(hostkeyType)
    }

    func check(host: String, port: Int, key: Data, type: Int32) -> KnownHostsResult {
        // libssh2 builds "[host]:port" for any non-negative port, but OpenSSH writes a bare host for 22.
        let p: Int32 = port == 22 ? -1 : Int32(port)
        let rc = key.withUnsafeBytes { raw -> Int32 in
            let base = raw.bindMemory(to: CChar.self).baseAddress
            return libssh2_knownhost_checkp(handle, host, p, base, key.count, KnownHosts.mask(type), nil)
        }
        switch rc {
        case LIBSSH2_KNOWNHOST_CHECK_MATCH: return .match
        case LIBSSH2_KNOWNHOST_CHECK_MISMATCH: return .mismatch
        default: return .notFound
        }
    }

    func add(host: String, port: Int, key: Data, type: Int32) throws {
        let name = port == 22 ? host : "[\(host)]:\(port)"
        let rc = key.withUnsafeBytes { raw -> Int32 in
            let base = raw.bindMemory(to: CChar.self).baseAddress
            return libssh2_knownhost_addc(handle, name, nil, base, key.count, nil, 0, KnownHosts.mask(type), nil)
        }
        guard rc == 0 else { throw SFTPError.local("cannot add host key (\(rc))") }
        let dir = (path as NSString).deletingLastPathComponent
        try? FileManager.default.createDirectory(atPath: dir, withIntermediateDirectories: true,
                                                 attributes: [.posixPermissions: 0o700])
        let w = libssh2_knownhost_writefile(handle, path, LIBSSH2_KNOWNHOST_FILE_OPENSSH)
        guard w == 0 else { throw SFTPError.local("cannot write known_hosts at \(path) (\(w))") }
    }
}

extension KnownHosts {
    /// Key algorithms already recorded for this host in an OpenSSH known_hosts file, in file order.
    /// Used to negotiate a type we can compare, so a changed key is a mismatch and not "unknown".
    /// Understands plain, "[host]:port" and hashed (|1|salt|hash) entries.
    static func recordedKeyTypes(path: String, host: String, port: Int) -> [String] {
        guard let text = try? String(contentsOfFile: path, encoding: .utf8) else { return [] }
        let name = port == 22 ? host : "[\(host)]:\(port)"
        var found: [String] = []
        for rawLine in text.split(whereSeparator: \.isNewline) {
            let line = rawLine.trimmingCharacters(in: .whitespaces)
            if line.isEmpty || line.hasPrefix("#") { continue }
            var fields = line.split(separator: " ", omittingEmptySubsequences: true).map(String.init)
            if fields.first?.hasPrefix("@") == true { fields.removeFirst() }
            guard fields.count >= 3 else { continue }
            let matches = fields[0].split(separator: ",").contains { pattern in
                let p = String(pattern)
                if p.hasPrefix("|1|") {
                    let parts = p.split(separator: "|", omittingEmptySubsequences: true)
                    guard parts.count == 3, let salt = Data(base64Encoded: String(parts[1])) else { return false }
                    return hmacSHA1(key: salt, message: Data(name.utf8)).base64EncodedString() == String(parts[2])
                }
                return p == name
            }
            if matches, !found.contains(fields[1]) { found.append(fields[1]) }
        }
        return found
    }

    private static func hmacSHA1(key: Data, message: Data) -> Data {
        var out = [UInt8](repeating: 0, count: Int(CC_SHA1_DIGEST_LENGTH))
        key.withUnsafeBytes { k in
            message.withUnsafeBytes { m in
                CCHmac(CCHmacAlgorithm(kCCHmacAlgSHA1), k.baseAddress, key.count, m.baseAddress, message.count, &out)
            }
        }
        return Data(out)
    }

    /// libssh2 method names to prefer for the recorded key types, followed by every supported one.
    static func hostKeyPreference(recorded: [String]) -> String? {
        if recorded.isEmpty { return nil }
        var order: [String] = []
        for t in recorded {
            order += (t == "ssh-rsa") ? ["rsa-sha2-512", "rsa-sha2-256", "ssh-rsa"] : [t]
        }
        let all = ["ssh-ed25519", "ecdsa-sha2-nistp256", "ecdsa-sha2-nistp384", "ecdsa-sha2-nistp521",
                   "rsa-sha2-512", "rsa-sha2-256", "ssh-rsa"]
        for t in all where !order.contains(t) { order.append(t) }
        return order.joined(separator: ",")
    }
}
