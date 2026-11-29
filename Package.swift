// swift-tools-version:5.10
import PackageDescription

let package = Package(
    name: "ClipFox",
    platforms: [.macOS(.v13)],
    products: [
        .executable(name: "ClipFox", targets: ["ClipFox"]),
        .library(name: "ClipFoxCore", targets: ["ClipFoxCore"]),
    ],
    targets: [
        .target(
            name: "ClipFoxCore",
            path: "Sources/ClipFoxCore",
            linkerSettings: [.linkedLibrary("sqlite3")]
        ),
        .executableTarget(
            name: "ClipFox",
            dependencies: ["ClipFoxCore"],
            path: "Sources/ClipFox",
            linkerSettings: [
                .linkedFramework("AppKit"),
                .linkedFramework("Carbon"),
                .linkedFramework("ServiceManagement"),
                .linkedFramework("Network"),
                .linkedFramework("CoreImage"),
            ]
        ),
        .testTarget(
            name: "ClipFoxCoreTests",
            dependencies: ["ClipFoxCore"],
            path: "Tests/ClipFoxCoreTests"
        ),
    ]
)
