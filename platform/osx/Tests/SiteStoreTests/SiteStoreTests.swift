import Testing
import Foundation
import SFTPKit
import TestSupport
@testable import SiteStore

private func tempDir() throws -> URL {
    let u = URL(fileURLWithPath: testTemporaryDirectory() + "sitestore-\(UUID().uuidString)", isDirectory: true)
    try FileManager.default.createDirectory(at: u, withIntermediateDirectories: true)
    return u
}

private func makeStore(_ dir: URL, secrets: InMemorySecretStore = InMemorySecretStore()) -> (SiteStore, InMemorySecretStore, URL) {
    let url = dir.appendingPathComponent("sites.json")
    return (SiteStore(url: url, secrets: secrets), secrets, url)
}

private func site(_ name: String = "web", folder: String = "", auth: SiteAuth = .password) -> Site {
    Site(name: name, folder: folder, host: "example.com", username: "me", auth: auth,
         keyPath: auth == .keyFile ? "~/.ssh/id_ed25519" : nil)
}

@Suite(.serialized) struct SiteStoreTests {
    @Test func savesAndReloadsSites() async throws {
        let dir = try tempDir(); defer { try? FileManager.default.removeItem(at: dir) }
        let (store, secrets, url) = makeStore(dir)
        let a = try await store.add(site("alpha"), secret: "pw")
        _ = try await store.add(site("beta", folder: "Work"))
        let reopened = SiteStore(url: url, secrets: secrets)
        let all = try await reopened.all()
        #expect(all.map(\.name) == ["alpha", "beta"])
        #expect(all.first { $0.id == a.id } == a)
    }

    @Test func thePasswordNeverReachesTheFile() async throws {
        let dir = try tempDir(); defer { try? FileManager.default.removeItem(at: dir) }
        let (store, secrets, url) = makeStore(dir)
        let s = try await store.add(site(), secret: "hunter2-very-secret")
        let text = try String(contentsOf: url, encoding: .utf8)
        #expect(!text.contains("hunter2-very-secret"))
        #expect(!text.lowercased().contains("password\":"), "no password field in the file")
        #expect(try secrets.secret(for: s.secretAccount) == "hunter2-very-secret")
        #expect(try await store.secret(for: s) == "hunter2-very-secret")
    }

    @Test func fileIsOwnerOnlyAndWrittenAtomically() async throws {
        let dir = try tempDir(); defer { try? FileManager.default.removeItem(at: dir) }
        let (store, _, url) = makeStore(dir)
        _ = try await store.add(site())
        let mode = (try FileManager.default.attributesOfItem(atPath: url.path)[.posixPermissions] as? NSNumber)?.intValue
        #expect(mode == 0o600)
        _ = try await store.add(site("second"))
        let leftovers = try FileManager.default.contentsOfDirectory(atPath: dir.path).filter { $0.hasSuffix(".tmp") }
        #expect(leftovers.isEmpty, "temp files left behind: \(leftovers)")
        let mode2 = (try FileManager.default.attributesOfItem(atPath: url.path)[.posixPermissions] as? NSNumber)?.intValue
        #expect(mode2 == 0o600, "an update must not loosen the permissions")
    }

    @Test func removingASiteRemovesItsSecret() async throws {
        let dir = try tempDir(); defer { try? FileManager.default.removeItem(at: dir) }
        let (store, secrets, _) = makeStore(dir)
        let s = try await store.add(site(), secret: "pw")
        try await store.remove(s.id)
        #expect(try await store.all().isEmpty)
        #expect(try secrets.secret(for: s.secretAccount) == nil)
        await #expect(throws: SiteError.notFound) { try await store.remove(s.id) }
    }

    @Test func updateKeepsReplacesOrDeletesTheSecret() async throws {
        let dir = try tempDir(); defer { try? FileManager.default.removeItem(at: dir) }
        let (store, secrets, _) = makeStore(dir)
        var s = try await store.add(site(), secret: "one")
        s.host = "other.example.com"
        try await store.update(s)                       // nil keeps
        #expect(try secrets.secret(for: s.secretAccount) == "one")
        try await store.update(s, secret: "two")        // replaces
        #expect(try secrets.secret(for: s.secretAccount) == "two")
        try await store.update(s, secret: "")           // deletes
        #expect(try secrets.secret(for: s.secretAccount) == nil)
        #expect(try await store.site(s.id)?.host == "other.example.com")
    }

    @Test func switchingToAgentDropsTheSavedSecret() async throws {
        let dir = try tempDir(); defer { try? FileManager.default.removeItem(at: dir) }
        let (store, secrets, _) = makeStore(dir)
        var s = try await store.add(site(), secret: "pw")
        s.auth = .agent
        try await store.update(s)
        #expect(try secrets.secret(for: s.secretAccount) == nil, "an agent site must not keep an old password")
    }

    @Test func namesAreUniquePerFolder() async throws {
        let dir = try tempDir(); defer { try? FileManager.default.removeItem(at: dir) }
        let (store, _, _) = makeStore(dir)
        _ = try await store.add(site("web"))
        await #expect(throws: SiteError.duplicateName("web")) { try await store.add(site("web")) }
        _ = try await store.add(site("web", folder: "Other"))   // same name, other folder: fine
    }

    @Test func invalidSitesAreRefusedAndNothingIsWritten() async throws {
        let dir = try tempDir(); defer { try? FileManager.default.removeItem(at: dir) }
        let (store, _, url) = makeStore(dir)
        var bad = site(); bad.host = ""
        await #expect(throws: SiteError.self) { try await store.add(bad) }
        bad = site(); bad.port = 70000
        await #expect(throws: SiteError.self) { try await store.add(bad) }
        bad = site(auth: .keyFile); bad.keyPath = ""
        await #expect(throws: SiteError.self) { try await store.add(bad) }
        bad = site(); bad.host = "-oProxyCommand=evil"
        await #expect(throws: SiteError.self) { try await store.add(bad) }
        bad = site(); bad.folder = "a/../b"
        await #expect(throws: SiteError.self) { try await store.add(bad) }
        #expect(!FileManager.default.fileExists(atPath: url.path))
    }

    @Test func aDamagedFileIsMovedAsideNotOverwritten() async throws {
        let dir = try tempDir(); defer { try? FileManager.default.removeItem(at: dir) }
        let (store, _, url) = makeStore(dir)
        try Data("{ this is not json".utf8).write(to: url)
        #expect(try await store.all().isEmpty)
        let aside = try #require(await store.recoveredFrom)
        #expect(try String(contentsOf: aside, encoding: .utf8) == "{ this is not json", "the damaged bytes must be kept")
        _ = try await store.add(site())
        #expect(try await store.all().count == 1)
    }

    @Test func aNewerFormatIsNeverOverwritten() async throws {
        let dir = try tempDir(); defer { try? FileManager.default.removeItem(at: dir) }
        let (store, _, url) = makeStore(dir)
        let future = #"{"version": 99, "sites": [{"surprise": true}]}"#
        try Data(future.utf8).write(to: url)
        await #expect(throws: SiteError.newerFormat(99)) { try await store.add(site()) }
        #expect(try String(contentsOf: url, encoding: .utf8) == future)
        #expect(try await store.all().isEmpty)
    }

    @Test func importedSitesAreNotDuplicatedOnASecondImport() async throws {
        let dir = try tempDir(); defer { try? FileManager.default.removeItem(at: dir) }
        let (store, _, _) = makeStore(dir)
        let batch = [site("one", folder: "Imported"), site("two", folder: "Imported")]
        let first = try await store.addImported(batch)
        #expect(first.added.count == 2 && first.skipped.isEmpty)
        let again = try await store.addImported(batch.map { var s = $0; s.id = UUID(); return s })
        #expect(again.added.isEmpty && again.skipped.count == 2)
        #expect(try await store.all().count == 2)
    }

    @Test func buildsConnectionSettingsFromASite() throws {
        let pw = try site().sftpConfig(secret: "pw", knownHostsPath: "/tmp/kh")
        guard case .password("pw") = pw.auth else { Issue.record("expected password auth"); return }
        #expect(pw.host == "example.com" && pw.port == 22 && pw.username == "me")

        let key = try site(auth: .keyFile).sftpConfig(secret: "", knownHostsPath: "/tmp/kh")
        guard case .keyFile(let path, let pass) = key.auth else { Issue.record("expected key auth"); return }
        #expect(path == NSString(string: "~/.ssh/id_ed25519").expandingTildeInPath)
        #expect(pass == nil, "an empty passphrase means none")

        let agent = try site(auth: .agent).sftpConfig(secret: nil, knownHostsPath: "/tmp/kh")
        guard case .agent = agent.auth else { Issue.record("expected agent auth"); return }

        #expect(throws: SiteError.self) { try site().sftpConfig(secret: nil) }   // password site, nothing saved
    }
}
