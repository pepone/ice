// swift-tools-version: 6.1

import PackageDescription

let package = Package(
    name: "common",
    platforms: [.macOS(.v15)],
    products: [.library(name: "PerfCommon", targets: ["PerfCommon"])],
    targets: [.target(name: "PerfCommon")],
    swiftLanguageModes: [.v6]
)
