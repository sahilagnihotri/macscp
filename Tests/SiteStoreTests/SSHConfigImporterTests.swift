import Testing
import Foundation
@testable import SiteStore

@Suite struct SSHConfigImporterTests {
    private func parse(_ text: String) -> SSHConfigImporter.Result {
        SSHConfigImporter.parse(text, defaultUser: "fallbackuser")
    }

    @Test func readsHostBlocks() {
        let r = parse("""
        # my servers
        Host web
            HostName web.example.com
            User deploy
            Port 2200
            IdentityFile ~/.ssh/web_ed25519

        Host db
            HostName 10.0.0.5
        """)
        #expect(r.sites.map(\.name) == ["web", "db"])
        let web = r.sites[0]
        #expect(web.host == "web.example.com" && web.port == 2200 && web.username == "deploy")
        #expect(web.auth == .keyFile && web.keyPath == "~/.ssh/web_ed25519")
        let db = r.sites[1]
        #expect(db.host == "10.0.0.5" && db.port == 22 && db.username == "fallbackuser" && db.auth == .agent)
    }

    @Test func firstValueWinsAndStarSuppliesDefaults() {
        let r = parse("""
        Host web
            User specific
        Host *
            User generic
            Port 2222
            IdentityFile ~/.ssh/default_key
        """)
        #expect(r.sites.count == 1, "Host * is a default, not a site")
        #expect(r.sites[0].username == "specific", "the first value found wins")
        #expect(r.sites[0].port == 2222 && r.sites[0].keyPath == "~/.ssh/default_key")
    }

    @Test func wildcardsNegationAndGlobMatching() {
        let r = parse("""
        Host prod-* !prod-db
            User ops
        Host prod-web prod-db
            HostName x.example.com
        """)
        let byName = Dictionary(uniqueKeysWithValues: r.sites.map { ($0.name, $0) })
        #expect(Set(byName.keys) == ["prod-web", "prod-db"], "wildcard patterns themselves are not sites")
        #expect(byName["prod-web"]?.username == "ops")
        #expect(byName["prod-db"]?.username == "fallbackuser", "!prod-db excludes it from the first block")
    }

    @Test func severalAliasesOnOneLineBecomeSeveralSites() {
        let r = parse("Host a b \"c d\"\n  HostName h.example.com\n")
        #expect(r.sites.map(\.name) == ["a", "b", "c d"])
        #expect(r.sites.allSatisfy { $0.host == "h.example.com" })
    }

    @Test func acceptsEqualsFormQuotesAndComments() {
        let r = parse("""
        Host=eq
          HostName = eq.example.com   # trailing comment
          Port=2022
        Host quoted
          IdentityFile "~/my keys/id"
        """)
        #expect(r.sites[0].host == "eq.example.com" && r.sites[0].port == 2022)
        #expect(r.sites[1].keyPath == "~/my keys/id" || r.sites[1].keyPath == "\"~/my keys/id\"")
    }

    @Test func matchAndIncludeAreSkippedWithAWarning() {
        let r = parse("""
        Include ~/.ssh/other
        Host real
            HostName real.example.com
        Match host evil
            User attacker
        """)
        #expect(r.sites.map(\.name) == ["real"])
        #expect(r.sites[0].username == "fallbackuser", "a Match block must not leak into a Host")
        #expect(r.warnings.contains { $0.contains("Match") } && r.warnings.contains { $0.contains("Include") })
    }

    @Test func identityFileNoneMeansAgentAndHostNameTokenWorks() {
        let r = parse("Host t\n  IdentityFile none\n  HostName %h.internal\n")
        #expect(r.sites[0].auth == .agent)
        #expect(r.sites[0].host == "t.internal")
    }

    @Test func hostileOrBrokenEntriesAreSkippedNotImported() {
        let r = parse("""
        Host bad
            HostName -oProxyCommand=touch_pwned
        Host badport
            Port 99999
        Host fine
            HostName fine.example.com
        """)
        #expect(r.sites.map(\.name) == ["fine"])
        #expect(r.warnings.contains { $0.contains("bad") })
    }

    @Test func globMatching() {
        #expect(SSHConfigImporter.glob("*", "anything"))
        #expect(SSHConfigImporter.glob("web-?", "web-1"))
        #expect(!SSHConfigImporter.glob("web-?", "web-12"))
        #expect(SSHConfigImporter.glob("a*c", "abbbc"))
        #expect(!SSHConfigImporter.glob("a*c", "abbbd"))
        #expect(SSHConfigImporter.glob("*.example.com", "x.example.com"))
        #expect(!SSHConfigImporter.glob("Web", "web"), "case sensitive")
    }

    @Test func emptyInputGivesNothing() {
        let r = parse("")
        #expect(r.sites.isEmpty && r.warnings.isEmpty)
    }
}
