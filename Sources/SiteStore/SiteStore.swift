import Foundation

/// The saved sites, kept in one JSON file (normally `~/Library/Application Support/MacSCP/sites.json`).
///
/// Rules:
/// - The file never holds a password or passphrase. Those go to the `SecretStore`.
/// - Writes are atomic (temp file then rename) and the file is owner only (0600).
/// - A file that cannot be read is moved aside, never overwritten, so a bug cannot silently destroy sites.
/// - A file from a newer format version is left alone and every change is refused.
public actor SiteStore {
    public static let formatVersion = 1

    private struct FileFormat: Codable { var version: Int; var sites: [Site] }

    public let url: URL
    private let secrets: SecretStore
    private var sites: [Site] = []
    private var loaded = false
    private var newerFormat: Int?
    /// Set when the existing file was unreadable and has been moved aside.
    public private(set) var recoveredFrom: URL?

    public init(url: URL, secrets: SecretStore) {
        self.url = url; self.secrets = secrets
    }

    public static func defaultURL() -> URL {
        let base = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0]
        return base.appendingPathComponent("MacSCP", isDirectory: true).appendingPathComponent("sites.json")
    }

    // MARK: reading

    public func all() throws -> [Site] {
        try loadIfNeeded()
        return sites.sorted { ($0.folder.lowercased(), $0.name.lowercased()) < ($1.folder.lowercased(), $1.name.lowercased()) }
    }

    public func site(_ id: UUID) throws -> Site? {
        try loadIfNeeded()
        return sites.first { $0.id == id }
    }

    /// The saved password or key passphrase for a site, nil if none is saved.
    public func secret(for site: Site) throws -> String? {
        do { return try secrets.secret(for: site.secretAccount) }
        catch let e as SecretStoreError { throw SiteError.io("Keychain: \(e.message)") }
    }

    // MARK: changing

    /// Adds a site. `secret` is saved to the secret store, not to the file.
    @discardableResult
    public func add(_ site: Site, secret: String? = nil) throws -> Site {
        try loadIfNeeded()
        try refuseIfNewer()
        if let p = site.validationError() { throw SiteError.invalid(p) }
        if sites.contains(where: { $0.id == site.id }) { throw SiteError.invalid("A site with this id already exists.") }
        try checkName(site)
        sites.append(site)
        do { try save() } catch { sites.removeAll { $0.id == site.id }; throw error }
        do { try storeSecret(secret, for: site) }
        catch { sites.removeAll { $0.id == site.id }; try? save(); throw error }
        return site
    }

    /// Replaces a site. `secret`: nil keeps what is saved, "" deletes it, anything else replaces it.
    public func update(_ site: Site, secret: String? = nil) throws {
        try loadIfNeeded()
        try refuseIfNewer()
        guard let i = sites.firstIndex(where: { $0.id == site.id }) else { throw SiteError.notFound }
        if let p = site.validationError() { throw SiteError.invalid(p) }
        try checkName(site)
        let old = sites[i]
        sites[i] = site
        do { try save() } catch { sites[i] = old; throw error }
        // A site that no longer uses a saved secret must not keep one in the Keychain.
        if site.auth == .agent { try? secrets.removeSecret(for: site.secretAccount) }
        else { try storeSecret(secret, for: site) }
    }

    /// Removes a site and its saved secret.
    public func remove(_ id: UUID) throws {
        try loadIfNeeded()
        try refuseIfNewer()
        guard let i = sites.firstIndex(where: { $0.id == id }) else { throw SiteError.notFound }
        let gone = sites.remove(at: i)
        do { try save() } catch { sites.insert(gone, at: i); throw error }
        try? secrets.removeSecret(for: gone.secretAccount)
    }

    /// Adds many sites at once (the ssh_config import). Sites whose name already exists in the folder are
    /// skipped and returned, so importing twice does not duplicate anything.
    public func addImported(_ imported: [Site]) throws -> (added: [Site], skipped: [Site]) {
        try loadIfNeeded()
        try refuseIfNewer()
        var added: [Site] = [], skipped: [Site] = []
        let before = sites
        for s in imported {
            if s.validationError() != nil || sites.contains(where: { $0.folder == s.folder && $0.name == s.name }) {
                skipped.append(s); continue
            }
            sites.append(s); added.append(s)
        }
        if !added.isEmpty { do { try save() } catch { sites = before; throw error } }
        return (added, skipped)
    }

    // MARK: internals

    private func checkName(_ site: Site) throws {
        if sites.contains(where: { $0.id != site.id && $0.folder == site.folder && $0.name == site.name }) {
            throw SiteError.duplicateName(site.name)
        }
    }

    private func refuseIfNewer() throws {
        if let v = newerFormat { throw SiteError.newerFormat(v) }
    }

    private func storeSecret(_ secret: String?, for site: Site) throws {
        guard let secret else { return }
        do {
            if secret.isEmpty { try secrets.removeSecret(for: site.secretAccount) }
            else { try secrets.setSecret(secret, for: site.secretAccount) }
        } catch let e as SecretStoreError { throw SiteError.io("Keychain: \(e.message)") }
    }

    private func loadIfNeeded() throws {
        guard !loaded else { return }
        let fm = FileManager.default
        guard fm.fileExists(atPath: url.path) else { loaded = true; return }
        let data: Data
        do { data = try Data(contentsOf: url) } catch { throw SiteError.io("cannot read \(url.path): \(error.localizedDescription)") }
        // Peek at the version first, so a newer file is recognised even if its sites do not decode.
        if let probe = try? JSONDecoder().decode([String: AnyDecodable].self, from: data),
           case .int(let v)? = probe["version"], v > SiteStore.formatVersion {
            newerFormat = v; loaded = true; return
        }
        do {
            let file = try JSONDecoder().decode(FileFormat.self, from: data)
            sites = file.sites
            loaded = true
        } catch {
            let aside = url.deletingLastPathComponent()
                .appendingPathComponent("sites.corrupt-\(Int(Date().timeIntervalSince1970)).json")
            do { try fm.moveItem(at: url, to: aside) }
            catch { throw SiteError.io("sites file is damaged and could not be moved aside: \(error.localizedDescription)") }
            recoveredFrom = aside
            sites = []; loaded = true
        }
    }

    private func save() throws {
        let fm = FileManager.default
        let dir = url.deletingLastPathComponent()
        do {
            try fm.createDirectory(at: dir, withIntermediateDirectories: true, attributes: [.posixPermissions: 0o700])
            let enc = JSONEncoder()
            enc.outputFormatting = [.prettyPrinted, .sortedKeys]
            let data = try enc.encode(FileFormat(version: SiteStore.formatVersion, sites: sites))
            let tmp = dir.appendingPathComponent(".sites-\(UUID().uuidString).tmp")
            guard fm.createFile(atPath: tmp.path, contents: data, attributes: [.posixPermissions: 0o600]) else {
                throw SiteError.io("cannot write \(tmp.path)")
            }
            do {
                if fm.fileExists(atPath: url.path) { _ = try fm.replaceItemAt(url, withItemAt: tmp) }
                else { try fm.moveItem(at: tmp, to: url) }
            } catch { try? fm.removeItem(at: tmp); throw error }
        } catch let e as SiteError { throw e }
        catch { throw SiteError.io("cannot save sites: \(error.localizedDescription)") }
    }
}

/// Just enough JSON decoding to read the "version" field of a file we may not fully understand.
private enum AnyDecodable: Decodable {
    case int(Int), other
    init(from decoder: Decoder) throws {
        if let v = try? decoder.singleValueContainer().decode(Int.self) { self = .int(v) } else { self = .other }
    }
}
