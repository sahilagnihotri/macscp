// swift-tools-version:6.0
import PackageDescription
import Foundation

let root = URL(fileURLWithPath: #filePath).deletingLastPathComponent().path
let prefixLib = root + "/Vendor/prefix/lib"

let package = Package(
    name: "MacSCP",
    platforms: [.macOS(.v14)],
    products: [
        .library(name: "SFTPKit", targets: ["SFTPKit"]),
        .executable(name: "MacSCP", targets: ["MacSCP"]),
    ],
    targets: [
        .target(
            name: "CSSH",
            publicHeadersPath: "include",
            linkerSettings: [
                .unsafeFlags(["-L" + prefixLib]),
                .linkedLibrary("ssh2"), .linkedLibrary("ssl"), .linkedLibrary("crypto"),
            ]),
        .target(name: "SFTPKit", dependencies: ["CSSH"]),
        .target(name: "FileSystemKit", dependencies: ["SFTPKit"]),
        .target(name: "TransferKit", dependencies: ["FileSystemKit"]),
        .target(name: "SiteStore", dependencies: ["SFTPKit"]),
        .executableTarget(name: "MacSCP", dependencies: ["SFTPKit", "FileSystemKit", "TransferKit", "SiteStore"]),
        .target(name: "TestSupport", dependencies: ["SFTPKit"], path: "Tests/TestSupport"),
        .testTarget(name: "SFTPKitTests", dependencies: ["SFTPKit", "TestSupport"]),
        .testTarget(name: "FileSystemKitTests", dependencies: ["FileSystemKit", "TestSupport"]),
        .testTarget(name: "TransferKitTests", dependencies: ["TransferKit", "TestSupport"]),
        .testTarget(name: "SiteStoreTests", dependencies: ["SiteStore", "TestSupport"]),
    ]
)
