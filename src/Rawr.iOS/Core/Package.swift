// swift-tools-version: 6.0
import PackageDescription

let package = Package(
    name: "RawrCore",
    platforms: [.iOS(.v18), .macOS(.v15)],
    products: [
        .library(name: "RawrCore", targets: ["RawrCore"])
    ],
    targets: [
        .target(name: "RawrCore"),
        .testTarget(name: "RawrCoreTests", dependencies: ["RawrCore"])
    ],
    swiftLanguageModes: [.v5]
)
