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
        dependencies: ["FlowmingoCore", "CSQLite"],
        path: "Tests/FlowmingoCoreTests"
    )
]

#if os(macOS)
packageProducts.append(contentsOf: [
    .library(
        name: "FlowmingoMacKit",
        targets: ["FlowmingoMacKit"]
    ),
    .executable(
        name: "FlowmingoMac",
        targets: ["FlowmingoMac"]
    ),
    .executable(
        name: "FlowmingoLiveE2E",
        targets: ["FlowmingoLiveE2E"]
    )
])
packageTargets.append(contentsOf: [
    .target(
        name: "FlowmingoMacKit",
        dependencies: ["FlowmingoCore"],
        path: "Sources/FlowmingoMacKit"
    ),
    .executableTarget(
        name: "FlowmingoMac",
        dependencies: ["FlowmingoCore", "FlowmingoMacKit"],
        path: "Sources/FlowmingoMac"
    ),
    .executableTarget(
        name: "FlowmingoLiveE2E",
        dependencies: ["FlowmingoCore", "FlowmingoMacKit"],
        path: "Sources/FlowmingoLiveE2E"
    ),
    .testTarget(
        name: "FlowmingoMacTests",
        dependencies: ["FlowmingoCore", "FlowmingoMacKit"],
        path: "Tests/FlowmingoMacTests"
    )
])
#endif

let package = Package(
    name: "Flowmingo",
    platforms: [
        .macOS(.v15)
    ],
    products: packageProducts,
    targets: packageTargets
)
