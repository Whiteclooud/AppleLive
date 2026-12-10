import Foundation

public struct RestoreManifest: Codable, Sendable {
    public let schemaVersion: Int
    public let batchId: UUID
    public let createdAtUtc: Date
    public let totalPayloadBytes: Int64
    public let items: [RestoreManifestItem]
}

public struct RestoreManifestItem: Codable, Sendable, Identifiable {
    public var id: UUID { itemId }
    public let itemId: UUID
    public let assetId: UUID
    public let kind: String
    public let captureTimeUtc: Date?
    public let files: [RestoreManifestFile]
}

public struct RestoreManifestFile: Codable, Sendable {
    public let role: String
    public let archiveRelativePath: String
    public let originalFileName: String
    public let sizeBytes: Int64
    public let sha256: String
}
