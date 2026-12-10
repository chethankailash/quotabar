// swift-tools-version:5.9
// QuotaBar menu bar app for macOS. Build with `swift build -c release`; bundle with
// scripts/install-macos.sh. The app only runs `quotabar status --json`.
import PackageDescription

let package = Package(
    name: "QuotaBarMenu",
    platforms: [.macOS(.v13)],
    targets: [
        // Pure logic shared by the app and the tests (no AppKit/SwiftUI).
        .target(name: "QuotaBarCore"),
        .executableTarget(name: "QuotaBarMenu", dependencies: ["QuotaBarCore"]),
        .testTarget(name: "QuotaBarCoreTests", dependencies: ["QuotaBarCore"]),
    ]
)
