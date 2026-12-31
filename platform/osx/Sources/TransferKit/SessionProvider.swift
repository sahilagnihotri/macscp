import Foundation
import SFTPKit

/// Where workers get their SSH sessions. Each worker owns one connected session at a time and uses it
/// for one transfer at a time, so a session is never shared between concurrent transfers.
public protocol SessionProvider: Sendable {
    /// A connected session. The caller disconnects it.
    func makeSession() async throws -> SFTPSession
}

public struct ConfigSessionProvider: SessionProvider {
    public let config: SFTPConfig
    public init(config: SFTPConfig) { self.config = config }
    public func makeSession() async throws -> SFTPSession {
        let s = SFTPSession(config: config)
        try await s.connect()
        return s
    }
}
