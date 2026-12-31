import Testing
@testable import FileSystemKit

@Suite struct PosixPathTests {
    @Test func joinHandlesSlashes() {
        #expect(PosixPath.join("/a", "b") == "/a/b")
        #expect(PosixPath.join("/a/", "b") == "/a/b")
        #expect(PosixPath.join("/", "b") == "/b")
        #expect(PosixPath.join("", "b") == "b")
    }

    @Test func parentAndLastComponent() {
        #expect(PosixPath.parent("/a/b") == "/a")
        #expect(PosixPath.parent("/a/b/") == "/a")
        #expect(PosixPath.parent("/a") == "/")
        #expect(PosixPath.parent("/") == "/")
        #expect(PosixPath.parent("a") == ".")
        #expect(PosixPath.lastComponent("/a/b") == "b")
        #expect(PosixPath.lastComponent("/a/b/") == "b")
        #expect(PosixPath.lastComponent("b") == "b")
        #expect(PosixPath.lastComponent("/") == "/")
    }

    @Test func unsafeNamesAreRejected() {
        for bad in ["", ".", "..", "a/b", "/", "a\0b", "a\nb", "a\rb"] {
            #expect(!PosixPath.isSafeName(bad), "\(bad.debugDescription) must be unsafe")
        }
        for good in ["a", "report final.pdf", "ünï.txt", ".hidden", "...", "a..b", "日本語"] {
            #expect(PosixPath.isSafeName(good), "\(good) must be safe")
        }
    }

    @Test func deletionGuard() {
        let home = "/Users/sahil"
        for bad in ["/", "", "relative/path", ".", "..", "/Users", "/Users/", "/Users/sahil", "/Users/sahil/",
                    "//", "/tmp", "/Users/sahil/../other", "/Users/sahil/./x", "/a//b", "/a/..", "/x\0y"] {
            #expect(!PosixPath.isDeletable(bad, home: home), "\(bad.debugDescription) must not be deletable")
        }
        for good in ["/Users/sahil/work", "/Users/sahil/work/", "/tmp/build", "/home/tester/data/t-1", "/Users/other"] {
            #expect(PosixPath.isDeletable(good, home: home), "\(good) must be deletable")
        }
        // A parent of a deep home is refused even though it is not shallow.
        #expect(!PosixPath.isDeletable("/var/home", home: "/var/home/sahil"))
        #expect(!PosixPath.isDeletable("/var/home/sahil", home: "/var/home/sahil"))
        #expect(PosixPath.isDeletable("/var/home/other", home: "/var/home/sahil"))
        // A home with a trailing slash or double slash is still recognised.
        #expect(!PosixPath.isDeletable("/Users/sahil", home: "/Users/sahil/"))
        #expect(!PosixPath.isDeletable("/Users", home: "/Users//sahil"))
    }
}
