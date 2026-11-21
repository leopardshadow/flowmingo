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
packageProducts.append(contentsOf: [
    .library(
        name: "FlowmingoMacKit",
        targets: ["FlowmingoMacKit"]
    ),
    .executable(
        name: "FlowmingoMac",
        targets: ["FlowmingoMac"]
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
