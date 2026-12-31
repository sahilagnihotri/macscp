import Testing
import Foundation
import SFTPKit
import TestSupport
@testable import SiteStore

/// The cases in shared/test-vectors that belong to this module. The Windows version reads the same files.
@Suite struct SiteVectorTests {
    private static func load<T: Decodable>(_ file: String, as type: T.Type) throws -> T {
        // <root>/platform/osx/Tests/SiteStoreTests/SiteVectorTests.swift
        var root = URL(fileURLWithPath: #filePath)
        for _ in 0..<5 { root.deleteLastPathComponent() }
        return try JSONDecoder().decode(type, from: Data(contentsOf: root.appendingPathComponent("shared/test-vectors/" + file)))
    }

    private struct SiteFields: Decodable, Equatable {
        var secretAccount: String?
        var name: String?, folder: String?, host: String?, port: Int?, username: String?, auth: SiteAuth?, keyPath: String?
        var remoteDirectory: String?, localDirectory: String?, notes: String?
    }

    // MARK: ssh_config

    private struct ConfigCase: Decodable { let about: String, lines: [String], sites: [SiteFields], warnings: Int }

    @Test func sshConfig() throws {
        let cases = try Self.load("ssh-config.json", as: [ConfigCase].self)
        #expect(!cases.isEmpty)
        for c in cases {
            let result = SSHConfigImporter.parse(c.lines.joined(separator: "\n"), defaultUser: "me")
            let found = result.sites.map {
                SiteFields(name: $0.name, host: $0.host, port: $0.port, username: $0.username, auth: $0.auth, keyPath: $0.keyPath)
            }
            #expect(found == c.sites, "\(c.about)")
            #expect(result.sites.allSatisfy { $0.folder == "Imported from ssh_config" }, "\(c.about)")
            #expect(result.warnings.count == c.warnings, "\(c.about): \(result.warnings)")
        }
    }

    // MARK: sites.json

    private struct FileCase: Decodable { let about: String, result: String, lines: [String], sites: [SiteFields]? }

    @Test func sitesFile() async throws {
        let cases = try Self.load("sites-file.json", as: [FileCase].self)
        #expect(!cases.isEmpty)
        for c in cases {
            let dir = URL(fileURLWithPath: testTemporaryDirectory() + "sitevectors-\(UUID().uuidString)", isDirectory: true)
            try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
            defer { try? FileManager.default.removeItem(at: dir) }
            let url = dir.appendingPathComponent("sites.json")
            try Data(c.lines.joined(separator: "\n").utf8).write(to: url)

            let store = SiteStore(url: url, secrets: InMemorySecretStore())
            let found = try await store.all().map {
                SiteFields(secretAccount: $0.secretAccount, name: $0.name, folder: $0.folder, host: $0.host, port: $0.port,
                           username: $0.username, auth: $0.auth, keyPath: $0.keyPath, remoteDirectory: $0.remoteDirectory,
                           localDirectory: $0.localDirectory, notes: $0.notes)
            }
            #expect(found == c.sites ?? [], "\(c.about)")
            #expect(await (store.recoveredFrom != nil) == (c.result == "damaged"), "\(c.about)")

            // Only a file from a newer version refuses changes. Any other says that there is no such site.
            var refused = false
            do { try await store.remove(UUID()) } catch let e as SiteError { if case .newerFormat = e { refused = true } }
            #expect(refused == (c.result == "newer"), "\(c.about)")
        }
    }

    // MARK: what a site may hold

    private struct RuleCase: Decodable { let change: SiteFields, problem: String? }

    @Test func siteRules() throws {
        let cases = try Self.load("site-rules.json", as: [RuleCase].self)
        #expect(!cases.isEmpty)
        for c in cases {
            let s = Site(name: c.change.name ?? "n", folder: c.change.folder ?? "", host: c.change.host ?? "h", port: c.change.port ?? 22,
                         username: c.change.username ?? "u", auth: c.change.auth ?? .agent, keyPath: c.change.keyPath)
            #expect(s.validationError() == c.problem, "\(c.change)")
        }
    }
}
