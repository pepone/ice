// swift-tools-version: 6.1

import PackageDescription

let ice: [Target.Dependency] = [
    "EchoIce",
    .product(name: "Ice", package: "ice"),
    .product(name: "PerfCommon", package: "common"),
]

let package = Package(
    name: "perf-ice",
    platforms: [.macOS(.v15)],
    dependencies: [
        .package(path: "../common"),
        .package(name: "ice", path: "../../.."),
    ],
    targets: [
        .target(
            name: "EchoIce",
            dependencies: [.product(name: "Ice", package: "ice")],
            plugins: [.plugin(name: "CompileSlice", package: "ice")]
        ),
        .executableTarget(name: "ice_server", dependencies: ice, path: "Sources/Server"),
        .executableTarget(name: "ice_client", dependencies: ice, path: "Sources/Client"),
    ],
    swiftLanguageModes: [.v6]
)
