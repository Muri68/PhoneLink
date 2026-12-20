// swift-tools-version:5.9
import PackageDescription
let package = Package(
    name: "PhoneLink",
    platforms: [.macOS(.v14)],
    targets: [
        .target(name: "PhoneLinkCore"),
        .executableTarget(name: "PhoneLink", dependencies: ["PhoneLinkCore"]),
        .testTarget(name: "PhoneLinkCoreTests", dependencies: ["PhoneLinkCore"]),
    ]
)
