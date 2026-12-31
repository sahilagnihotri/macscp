import Foundation
import Security

/// Where passwords and key passphrases are kept. The site file never holds them.
public protocol SecretStore: Sendable {
    func secret(for account: String) throws -> String?
    func setSecret(_ value: String, for account: String) throws
    func removeSecret(for account: String) throws
}

public struct SecretStoreError: Error, Equatable, Sendable {
    public let status: Int32
    public var message: String {
        (SecCopyErrorMessageString(status, nil) as String?) ?? "Keychain error \(status)"
    }
}

/// macOS Keychain, generic password items. `service` separates this app's items from everything else;
/// tests use a throwaway service name so they never touch real saved sites.
public struct KeychainSecretStore: SecretStore {
    public let service: String
    public init(service: String = "MacSCP") { self.service = service }

    private func query(_ account: String) -> [String: Any] {
        [kSecClass as String: kSecClassGenericPassword,
         kSecAttrService as String: service,
         kSecAttrAccount as String: account]
    }

    public func secret(for account: String) throws -> String? {
        var q = query(account)
        q[kSecReturnData as String] = true
        q[kSecMatchLimit as String] = kSecMatchLimitOne
        var out: CFTypeRef?
        let status = SecItemCopyMatching(q as CFDictionary, &out)
        if status == errSecItemNotFound { return nil }
        guard status == errSecSuccess, let data = out as? Data else { throw SecretStoreError(status: status) }
        return String(data: data, encoding: .utf8)
    }

    public func setSecret(_ value: String, for account: String) throws {
        let data = Data(value.utf8)
        let update = SecItemUpdate(query(account) as CFDictionary, [kSecValueData as String: data] as CFDictionary)
        if update == errSecSuccess { return }
        guard update == errSecItemNotFound else { throw SecretStoreError(status: update) }
        var add = query(account)
        add[kSecValueData as String] = data
        // Readable only while the Mac is unlocked, and never copied to another device.
        add[kSecAttrAccessible as String] = kSecAttrAccessibleWhenUnlockedThisDeviceOnly
        let status = SecItemAdd(add as CFDictionary, nil)
        guard status == errSecSuccess else { throw SecretStoreError(status: status) }
    }

    public func removeSecret(for account: String) throws {
        let status = SecItemDelete(query(account) as CFDictionary)
        guard status == errSecSuccess || status == errSecItemNotFound else { throw SecretStoreError(status: status) }
    }
}

/// For tests and previews. Not persistent.
public final class InMemorySecretStore: SecretStore, @unchecked Sendable {
    private let lock = NSLock()
    private var items: [String: String] = [:]
    public init() {}
    public func secret(for account: String) throws -> String? { lock.withLock { items[account] } }
    public func setSecret(_ value: String, for account: String) throws { lock.withLock { items[account] = value } }
    public func removeSecret(for account: String) throws { _ = lock.withLock { items.removeValue(forKey: account) } }
    public var accounts: [String] { lock.withLock { Array(items.keys) } }
}
