import Testing
import Foundation
import FileSystemKit
@testable import TransferKit

/// The cases in shared/test-vectors that belong to this module and to FileSystemKit. The Windows version reads the same files.
@Suite struct VectorTests {
    private static func load<T: Decodable>(_ file: String, as type: T.Type) throws -> T {
        // <root>/platform/osx/Tests/TransferKitTests/VectorTests.swift
        var root = URL(fileURLWithPath: #filePath)
        for _ in 0..<5 { root.deleteLastPathComponent() }
        return try JSONDecoder().decode(type, from: Data(contentsOf: root.appendingPathComponent("shared/test-vectors/" + file)))
    }

    private struct NameCase: Decodable { let name: String, number: Int, expected: String }

    @Test func conflictNames() throws {
        let cases = try Self.load("conflict-names.json", as: [NameCase].self)
        #expect(!cases.isEmpty)
        for c in cases { #expect(ConflictNaming.candidate(c.name, number: c.number) == c.expected, "\(c.name)") }
    }

    private struct PathCases: Decodable {
        struct Join: Decodable { let base: String, name: String, expected: String }
        struct Part: Decodable { let path: String, expected: String }
        struct Safe: Decodable { let name: String, expected: Bool }
        struct Deletable: Decodable { let path: String, home: String, expected: Bool }
        let join: [Join], parent: [Part], lastComponent: [Part], safeName: [Safe], deletable: [Deletable]
    }

    @Test func posixPaths() throws {
        let all = try Self.load("posix-paths.json", as: PathCases.self)
        #expect(!all.join.isEmpty && !all.parent.isEmpty && !all.lastComponent.isEmpty && !all.safeName.isEmpty && !all.deletable.isEmpty)
        for c in all.join { #expect(PosixPath.join(c.base, c.name) == c.expected, "\(c)") }
        for c in all.parent { #expect(PosixPath.parent(c.path) == c.expected, "\(c)") }
        for c in all.lastComponent { #expect(PosixPath.lastComponent(c.path) == c.expected, "\(c)") }
        for c in all.safeName { #expect(PosixPath.isSafeName(c.name) == c.expected, "\(c)") }
        for c in all.deletable { #expect(PosixPath.isDeletable(c.path, home: c.home) == c.expected, "\(c)") }
    }

    private struct SpeedCase: Decodable {
        let about: String, window: Double, samples: [[Double]], now: Double, speed: Double, left: Int64, seconds: Double?
    }

    @Test func speedMeter() throws {
        let cases = try Self.load("speed-meter.json", as: [SpeedCase].self)
        #expect(!cases.isEmpty)
        for c in cases {
            var meter = SpeedMeter(window: c.window)
            for s in c.samples { meter.record(totalBytes: Int64(s[1]), at: s[0]) }
            #expect(meter.bytesPerSecond(now: c.now) == c.speed, "\(c.about)")
            #expect(meter.eta(remaining: c.left, now: c.now) == c.seconds, "\(c.about)")
        }
    }

    @Test func transferStates() throws {
        let allowed = try Self.load("transfer-states.json", as: [String: Set<String>].self)
        let states: [String: TransferState] = [
            "queued": .queued, "running": .running, "waitingForDecision": .waitingForDecision, "paused": .paused,
            "done": .done, "skipped": .skipped("x"), "cancelled": .cancelled, "failed": .failed("x"),
        ]
        #expect(Set(allowed.keys) == Set(states.keys) && states.count == TransferState.Kind.allCases.count)
        for (from, a) in states { for (to, b) in states {
            #expect(a.canMove(to: b) == allowed[from]?.contains(to), "\(from) to \(to)")
        } }
    }
}
