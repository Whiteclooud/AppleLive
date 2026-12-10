// swift-tools-version: 5.9
import PackageDescription

let package = Package(
    name: "AppleLiveReceiver",
    platforms: [
        .iOS(.v16)
    ],
    products: [
        .library(
            name: "AppleLiveReceiverCore",
            targets: ["AppleLiveReceiverCore"])
    ],
    dependencies: [
        .package(url: "https://github.com/weichsel/ZIPFoundation.git", from: "0.9.19")
    ],
    targets: [
        .target(
            name: "AppleLiveReceiverCore",
            dependencies: [
                .product(name: "ZIPFoundation", package: "ZIPFoundation")
            ],
            path: "Sources")
    ]
)
