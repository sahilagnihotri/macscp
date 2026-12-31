import Testing
import Foundation
@testable import SiteStore

/// Talks to the real login Keychain, but only under a throwaway service name that no real site uses,
/// and deletes every item it makes.
@Suite(.serialized) struct KeychainTests {
    private func store() -> KeychainSecretStore { KeychainSecretStore(service: "MacSCP-test-\(UUID().uuidString)") }

    @Test func storesReadsReplacesAndRemoves() throws {
        let k = store()
        let account = UUID().uuidString
        defer { try? k.removeSecret(for: account) }
        #expect(try k.secret(for: account) == nil)
        try k.setSecret("first", for: account)
        #expect(try k.secret(for: account) == "first")
        try k.setSecret("second é ✓", for: account)
        #expect(try k.secret(for: account) == "second é ✓")
        try k.removeSecret(for: account)
        #expect(try k.secret(for: account) == nil)
        try k.removeSecret(for: account)   // removing twice is fine
    }

    @Test func servicesAreSeparate() throws {
        let a = store(), b = store()
        let account = UUID().uuidString
        defer { try? a.removeSecret(for: account); try? b.removeSecret(for: account) }
        try a.setSecret("mine", for: account)
        #expect(try b.secret(for: account) == nil, "another service must not see the item")
    }
}
