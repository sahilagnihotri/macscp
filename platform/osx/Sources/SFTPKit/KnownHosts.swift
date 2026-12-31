import Foundation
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
    /// Key algorithms libssh2 itself has on record for this host, in file order. Uses libssh2's own
    /// matching (plain, "[host]:port", hashed, tabs, but no wildcards: W-mac-known-hosts) by replaying each loaded entry's key
    /// against the host, so there is one source of truth and no second parser to disagree with it.
    /// This lets us negotiate a key type we can compare, so a changed key is a mismatch, not "unknown".
    func recordedKeyTypes(host: String, port: Int) -> (names: [String], hasEntries: Bool) {
        let p: Int32 = port == 22 ? -1 : Int32(port)
        var names: [String] = []
        var prev: UnsafeMutablePointer<libssh2_knownhost>? = nil
        while true {
            var store: UnsafeMutablePointer<libssh2_knownhost>? = nil
            if libssh2_knownhost_get(handle, &store, prev) != 0 { break }
            guard let e = store else { break }
            prev = e
            guard let key = e.pointee.key else { continue }
            let bits = e.pointee.typemask & LIBSSH2_KNOWNHOST_KEY_MASK
            let mask = LIBSSH2_KNOWNHOST_TYPE_PLAIN | LIBSSH2_KNOWNHOST_KEYENC_BASE64 | bits
            let rc = libssh2_knownhost_checkp(handle, host, p, key, strlen(key), mask, nil)
            guard rc == LIBSSH2_KNOWNHOST_CHECK_MATCH else { continue }
            let n = KnownHosts.methodNames(forKeyBits: bits)
            for m in n where !names.contains(m) { names.append(m) }
        }
        return (names, hostHasAnyEntry(host: host, port: port))
    }

    /// True when ANY entry matches this host, whatever its key type, including types libssh2 cannot
    /// parse (they load as "unknown") and ones we cannot negotiate (DSS). Relies on libssh2's rule that a
    /// check with no key type matches every entry of the host, so a probe key that equals nothing comes
    /// back MISMATCH when the host is on record and NOTFOUND when it is not.
    func hostHasAnyEntry(host: String, port: Int) -> Bool {
        let p: Int32 = port == 22 ? -1 : Int32(port)
        let probe = "macscp-probe-key-that-matches-nothing"
        let rc = libssh2_knownhost_checkp(handle, host, p, probe, probe.utf8.count,
                                          LIBSSH2_KNOWNHOST_TYPE_PLAIN | LIBSSH2_KNOWNHOST_KEYENC_BASE64, nil)
        return rc == LIBSSH2_KNOWNHOST_CHECK_MISMATCH
    }

    private static func methodNames(forKeyBits bits: Int32) -> [String] {
        switch bits {
        case LIBSSH2_KNOWNHOST_KEY_SSHRSA: return ["rsa-sha2-512", "rsa-sha2-256", "ssh-rsa"]
        case LIBSSH2_KNOWNHOST_KEY_ECDSA_256: return ["ecdsa-sha2-nistp256"]
        case LIBSSH2_KNOWNHOST_KEY_ECDSA_384: return ["ecdsa-sha2-nistp384"]
        case LIBSSH2_KNOWNHOST_KEY_ECDSA_521: return ["ecdsa-sha2-nistp521"]
        case LIBSSH2_KNOWNHOST_KEY_ED25519: return ["ssh-ed25519"]
        default: return []
        }
    }

    /// libssh2 method list: recorded algorithms first, then every supported one. nil when none recorded.
    static func hostKeyPreference(recorded: [String]) -> String? {
        if recorded.isEmpty { return nil }
        var order = recorded
        let all = ["ssh-ed25519", "ecdsa-sha2-nistp256", "ecdsa-sha2-nistp384", "ecdsa-sha2-nistp521",
                   "rsa-sha2-512", "rsa-sha2-256", "ssh-rsa"]
        for t in all where !order.contains(t) { order.append(t) }
        return order.joined(separator: ",")
    }
}
