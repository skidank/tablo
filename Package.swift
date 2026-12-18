// swift-tools-version: 5.10
import PackageDescription

let package = Package(
    name: "TabloTV",
    platforms: [.macOS(.v14)],
    targets: [
        .executableTarget(name: "TabloTV", path: "Sources/TabloTV"),
        .testTarget(name: "TabloTVTests", dependencies: ["TabloTV"], path: "Tests/TabloTVTests"),
    ]
)
