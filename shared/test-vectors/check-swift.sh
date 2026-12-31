#!/bin/bash
# Runs the Swift vector tests in a Linux container, for PCs without Swift: bash shared/test-vectors/check-swift.sh
# Only the sources that need no Mac framework are compiled, and the Keychain part of SecretStore.swift is left out.
# This is no replacement for platform/osx/scripts/test.sh: Foundation on the Mac can differ in small ways.
set -euo pipefail
repo=$(cd "$(dirname "$0")/../.." && { pwd -W 2>/dev/null || pwd; })
MSYS_NO_PATHCONV=1 docker run --rm -i --network none -v "$repo:/repo:ro" swift:6.2 bash -s <<'IN'
set -euo pipefail
from=/repo/platform/osx to=/tmp/w/platform/osx
mkdir -p $to/Sources/{SFTPKit,FileSystemKit,TransferKit,SiteStore} $to/Tests/{TestSupport,SiteStoreTests} /tmp/w/shared
cp -r /repo/shared/test-vectors /tmp/w/shared/
cp $from/Sources/SFTPKit/Types.swift $to/Sources/SFTPKit/
cp $from/Sources/FileSystemKit/PosixPath.swift $to/Sources/FileSystemKit/
cp $from/Sources/TransferKit/{ConflictNaming,SpeedMeter,TransferModel}.swift $to/Sources/TransferKit/
cp $from/Sources/SiteStore/{SSHConfigImporter,Site,SiteStore}.swift $to/Sources/SiteStore/
{ echo 'import Foundation'
  sed -n '/^public protocol SecretStore/,/^}/p' $from/Sources/SiteStore/SecretStore.swift
  echo 'public struct SecretStoreError: Error { public let status: Int32; public var message: String { "\(status)" } }'
  sed -n '/^public final class InMemorySecretStore/,/^}/p' $from/Sources/SiteStore/SecretStore.swift
} > $to/Sources/SiteStore/SecretStore.swift
echo 'public func testTemporaryDirectory() -> String { "/tmp/" }' > $to/Tests/TestSupport/Support.swift
cp $from/Tests/SiteStoreTests/SiteVectorTests.swift $to/Tests/SiteStoreTests/
transfer=
if [ -f $from/Tests/TransferKitTests/VectorTests.swift ]; then
  mkdir $to/Tests/TransferKitTests; cp $from/Tests/TransferKitTests/VectorTests.swift $to/Tests/TransferKitTests/
  transfer='.testTarget(name: "TransferKitTests", dependencies: ["TransferKit", "TestSupport"]),'
fi
cat > $to/Package.swift <<END
// swift-tools-version:6.0
import PackageDescription
let package = Package(name: "Vectors", targets: [
    .target(name: "SFTPKit"), .target(name: "FileSystemKit", dependencies: ["SFTPKit"]),
    .target(name: "TransferKit", dependencies: ["FileSystemKit"]), .target(name: "SiteStore", dependencies: ["SFTPKit"]),
    .target(name: "TestSupport", dependencies: ["SFTPKit"], path: "Tests/TestSupport"), $transfer
    .testTarget(name: "SiteStoreTests", dependencies: ["SiteStore", "TestSupport"]),
])
END
cd $to && swift test
IN
