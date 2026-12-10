import Foundation

public struct RestoreReceipt: Codable, Sendable {
    public let receiptVersion: Int
    public let batchId: UUID
    public let completedAtUtc: Date
    public let deviceName: String?
    public let receiverVersion: String?
    public var results: [RestoreReceiptItem]

    public init(
        receiptVersion: Int = 1,
        batchId: UUID,
        completedAtUtc: Date = Date(),
        deviceName: String?,
        receiverVersion: String? = "0.1.0",
        results: [RestoreReceiptItem]
    ) {
        self.receiptVersion = receiptVersion
        self.batchId = batchId
        self.completedAtUtc = completedAtUtc
        self.deviceName = deviceName
        self.receiverVersion = receiverVersion
        self.results = results
    }
}

public struct RestoreReceiptItem: Codable, Sendable, Identifiable {
    public var id: UUID { itemId }
    public let itemId: UUID
    public let status: String
    public let photoKitLocalIdentifier: String?
    public let errorCode: String?
    public let errorMessage: String?
}
