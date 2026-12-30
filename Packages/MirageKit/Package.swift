// swift-tools-version: 6.0
import PackageDescription

let package = Package(
    name: "MirageKit",
    products: [
        .library(name: "MirageKit", targets: ["MirageKit"]),
        .executable(name: "MirageHost", targets: ["MirageHost"])
    ],
    targets: [
        .target(name: "CLittleFS", exclude: ["LICENSE.md"], cSettings: [
            .define("LFS_MULTIVERSION"), .define("LFS_NO_DEBUG"), .define("LFS_NO_WARN")
        ]),
        .target(name: "MirageKit", dependencies: ["CLittleFS"],
                resources: [.copy("Resources/BindTemplate")],
                linkerSettings: [.linkedLibrary("ntdll"), .linkedLibrary("shell32"), .linkedLibrary("ws2_32")]),
        .executableTarget(name: "MirageHost", dependencies: ["MirageKit"])
    ],
    swiftLanguageModes: [.v5]
)
