// swift-tools-version: 6.0
import PackageDescription

let package = Package(
    name: "MailCore",
    platforms: [.macOS(.v15)],
    products: [.library(name: "MailCore", targets: ["MailCore"])],
    targets: [
        .target(
            name: "MailCore",
            resources: [.copy("Resources/providers.json"), .copy("Resources/editor-firma.html"), .copy("Resources/contraste.js")],
            linkerSettings: [.linkedLibrary("sqlite3")]
        ),
        .testTarget(name: "MailCoreTests", dependencies: ["MailCore"]),
    ]
)
