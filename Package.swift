// swift-tools-version:6.0
import PackageDescription

let package = Package(
    name: "MacSCP",
    platforms: [.macOS(.v14)],
    products: [
        .library(name: "SFTPKit", targets: ["SFTPKit"]),
        .executable(name: "MacSCP", targets: ["MacSCP"]),
    ],
    targets: [
        .target(name: "SFTPKit"),
        .target(name: "FileSystemKit", dependencies: ["SFTPKit"]),
        .target(name: "TransferKit", dependencies: ["FileSystemKit"]),
        .target(name: "SiteStore"),
        .executableTarget(name: "MacSCP", dependencies: ["SFTPKit", "FileSystemKit", "TransferKit", "SiteStore"]),
        .testTarget(name: "SFTPKitTests", dependencies: ["SFTPKit"]),
        .testTarget(name: "FileSystemKitTests", dependencies: ["FileSystemKit"]),
        .testTarget(name: "TransferKitTests", dependencies: ["TransferKit"]),
        .testTarget(name: "SiteStoreTests", dependencies: ["SiteStore"]),
    ]
)
