// swift-tools-version: 6.0
import PackageDescription

var packageProducts: [Product] = [
    .library(
        name: "FlowmingoCore",
        targets: ["FlowmingoCore"]
    )
]

var packageTargets: [Target] = [
    .target(
        name: "CSQLite",
        path: "Sources/CSQLite",
        publicHeadersPath: "include",
        linkerSettings: [
            .linkedLibrary("sqlite3")
        ]
    ),
    .target(
        name: "FlowmingoCore",
        dependencies: ["CSQLite"],
        path: "Sources/FlowmingoCore"
    ),
    .testTarget(
        name: "FlowmingoCoreTests",
        dependencies: ["FlowmingoCore"],
        path: "Tests/FlowmingoCoreTests"
    )
]

#if os(macOS)
packageProducts.append(
    .executable(
        name: "FlowmingoMac",
        targets: ["FlowmingoMac"]
    )
)
packageTargets.append(
    .executableTarget(
        name: "FlowmingoMac",
        dependencies: ["FlowmingoCore"],
        path: "Sources/FlowmingoMac"
    )
)
#endif

let package = Package(
    name: "Flowmingo",
    platforms: [
        .macOS(.v15)
    ],
    products: packageProducts,
    targets: packageTargets
)
