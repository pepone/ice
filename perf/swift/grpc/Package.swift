// swift-tools-version: 6.1

import PackageDescription

let grpc: [Target.Dependency] = [
    "EchoGrpc",
    .product(name: "PerfCommon", package: "common"),
    .product(name: "GRPCNIOTransportHTTP2", package: "grpc-swift-nio-transport"),
]

let package = Package(
    name: "perf-grpc",
    platforms: [.macOS(.v15)],
    dependencies: [
        .package(path: "../common"),
        .package(url: "https://github.com/grpc/grpc-swift-2.git", from: "2.4.4"),
        .package(url: "https://github.com/grpc/grpc-swift-nio-transport.git", from: "2.13.3"),
        .package(url: "https://github.com/grpc/grpc-swift-protobuf.git", from: "2.5.0"),
    ],
    targets: [
        .target(
            name: "EchoGrpc",
            dependencies: [
                .product(name: "GRPCCore", package: "grpc-swift-2"),
                .product(name: "GRPCProtobuf", package: "grpc-swift-protobuf"),
            ],
            plugins: [.plugin(name: "GRPCProtobufGenerator", package: "grpc-swift-protobuf")]
        ),
        .executableTarget(name: "grpc_server", dependencies: grpc, path: "Sources/Server"),
        .executableTarget(name: "grpc_client", dependencies: grpc, path: "Sources/Client"),
    ],
    swiftLanguageModes: [.v6]
)
