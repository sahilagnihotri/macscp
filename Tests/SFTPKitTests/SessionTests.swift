import Testing
import Foundation
import CommonCrypto
@testable import SFTPKit
import TestSupport

@Suite(.serialized) struct SessionTests {
    @Test func connectsWithPassword() async throws {
        let s = try await TestServer.connected()
        #expect(await s.isConnected)
        await s.disconnect()
        #expect(await !s.isConnected)
    }

    @Test func wrongPasswordIsAuthFailure() async throws {
        let s = SFTPSession(config: TestServer.config(auth: .password("nope")))
        await #expect(throws: SFTPError.self) { try await s.connect() }
        #expect(await !s.isConnected)
    }

    @Test func connectsWithKeyFile() async throws {
        let s = try await TestServer.connected(auth: .keyFile(path: TestServer.plainKey, passphrase: nil))
        #expect(await s.isConnected)
        await s.disconnect()
    }

    @Test func connectsWithPassphraseKey() async throws {
        let s = try await TestServer.connected(auth: .keyFile(path: TestServer.passphraseKey, passphrase: TestServer.passphrase))
        #expect(await s.isConnected)
        await s.disconnect()
    }

    @Test func wrongPassphraseFails() async throws {
        let s = SFTPSession(config: TestServer.config(auth: .keyFile(path: TestServer.passphraseKey, passphrase: "wrong")))
        await #expect(throws: SFTPError.self) { try await s.connect() }
    }

    @Test func missingKeyFileFails() async throws {
        let s = SFTPSession(config: TestServer.config(auth: .keyFile(path: "/nonexistent/key", passphrase: nil)))
        await #expect(throws: SFTPError.self) { try await s.connect() }
    }

    @Test func refusedConnectionIsConnectionFailed() async throws {
        let cfg = SFTPConfig(host: "127.0.0.1", port: 1, username: "x", auth: .password("x"),
                             knownHostsPath: TestServer.tempKnownHosts(), connectTimeout: 2)
        let s = SFTPSession(config: cfg)
        do { try await s.connect(); Issue.record("should not connect") }
        catch SFTPError.connectionFailed { }
    }

    @Test func connectingTwiceIsRejected() async throws {
        let s = try await TestServer.connected()
        await #expect(throws: SFTPError.alreadyConnected) { try await s.connect() }
        await s.disconnect()
    }
}

@Suite(.serialized) struct HostKeyTests {
    @Test func unknownHostIsRejectedWithoutPrompter() async throws {
        let s = SFTPSession(config: TestServer.config(prompter: nil))
        do { try await s.connect(); Issue.record("unknown host must not be trusted silently") }
        catch SFTPError.hostKeyRejected(let info) {
            #expect(info.fingerprint.hasPrefix("SHA256:"))
            #expect(info.keyType == "ssh-ed25519" || info.keyType.hasPrefix("ecdsa") || info.keyType == "ssh-rsa")
        }
    }

    @Test func unknownHostRejectedByUser() async throws {
        let s = SFTPSession(config: TestServer.config(prompter: TestServer.Reject()))
        await #expect(throws: SFTPError.self) { try await s.connect() }
    }

    @Test func trustAndSaveThenMatchesWithoutPrompting() async throws {
        let kh = TestServer.tempKnownHosts()
        let first = SFTPSession(config: TestServer.config(knownHosts: kh))
        try await first.connect()
        await first.disconnect()
        #expect(FileManager.default.fileExists(atPath: kh))
        let text = try String(contentsOfFile: kh, encoding: .utf8)
        #expect(text.contains("[127.0.0.1]:2222"))
        // Second connect has no prompter: succeeds only because known_hosts now matches.
        let second = SFTPSession(config: TestServer.config(knownHosts: kh, prompter: nil))
        try await second.connect()
        #expect(await second.isConnected)
        await second.disconnect()
    }

    @Test func changedKeyIsRefusedAndNeverPrompts() async throws {
        let kh = TestServer.tempKnownHosts()
        try FileManager.default.createDirectory(atPath: (kh as NSString).deletingLastPathComponent, withIntermediateDirectories: true)
        let other = "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIDE3cdvXzvId18/CjBjRTctD2Gm5oM28E4IAyE1U4IfO"
        try "[127.0.0.1]:2222 \(other)\n".write(toFile: kh, atomically: true, encoding: .utf8)
        // TrustAll would accept an unknown host; a changed key must not reach it.
        let s = SFTPSession(config: TestServer.config(knownHosts: kh, prompter: TestServer.TrustAll()))
        do { try await s.connect(); Issue.record("changed host key must be refused") }
        catch SFTPError.hostKeyChanged { }
        let after = try String(contentsOfFile: kh, encoding: .utf8)
        #expect(after.contains(other) && after.split(separator: "\n").count == 1, "known_hosts must not be rewritten")
    }

    /// Regression for a parser differential: entries libssh2 understands but a naive parser would miss
    /// (tab separated, hashed host) must still make a different key a CHANGED key, never an unknown host.
    @Test func changedKeyIsCaughtForTabSeparatedAndHashedEntries() async throws {
        let other = "AAAAC3NzaC1lZDI1NTE5AAAAIDE3cdvXzvId18/CjBjRTctD2Gm5oM28E4IAyE1U4IfO"
        let salt = Data((0..<20).map { _ in UInt8.random(in: 0...255) })
        var mac = [UInt8](repeating: 0, count: Int(CC_SHA1_DIGEST_LENGTH))
        let name = "[127.0.0.1]:2222"
        salt.withUnsafeBytes { k in Data(name.utf8).withUnsafeBytes { m in
            CCHmac(CCHmacAlgorithm(kCCHmacAlgSHA1), k.baseAddress, salt.count, m.baseAddress, name.utf8.count, &mac) } }
        let hashed = "|1|\(salt.base64EncodedString())|\(Data(mac).base64EncodedString())"
        for line in ["[127.0.0.1]:2222\tssh-ed25519\t\(other)", "\(hashed) ssh-ed25519 \(other)"] {
            let kh = TestServer.tempKnownHosts()
            try FileManager.default.createDirectory(atPath: (kh as NSString).deletingLastPathComponent, withIntermediateDirectories: true)
            try (line + "\n").write(toFile: kh, atomically: true, encoding: .utf8)
            let s = SFTPSession(config: TestServer.config(knownHosts: kh, prompter: TestServer.TrustAll()))
            do { try await s.connect(); Issue.record("changed key accepted for entry: \(line.prefix(30))") }
            catch SFTPError.hostKeyChanged { }
            #expect(try String(contentsOfFile: kh, encoding: .utf8).split(separator: "\n").count == 1)
        }
    }

    /// A host whose only recorded key is a type we cannot negotiate (DSS) is still a KNOWN host: any key
    /// we are offered is a change, never a new host to trust.
    @Test func hostWithOnlyUnnegotiableRecordedKeyIsNeverTreatedAsNew() async throws {
        let kh = TestServer.tempKnownHosts()
        try FileManager.default.createDirectory(atPath: (kh as NSString).deletingLastPathComponent, withIntermediateDirectories: true)
        try "[127.0.0.1]:2222 ssh-dss AAAAB3NzaC1kc3MAAAAAAAAA\n".write(toFile: kh, atomically: true, encoding: .utf8)
        let s = SFTPSession(config: TestServer.config(knownHosts: kh, prompter: TestServer.TrustAll()))
        do { try await s.connect(); Issue.record("must not trust a host that has a recorded key of another type") }
        catch SFTPError.hostKeyChanged { }
        #expect(try String(contentsOfFile: kh, encoding: .utf8).split(separator: "\n").count == 1)
    }
}
