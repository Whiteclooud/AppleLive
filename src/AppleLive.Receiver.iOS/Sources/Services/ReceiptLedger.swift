import Foundation

public final class ReceiptLedger {
    private let receiptsDir: URL
    private let encoder: JSONEncoder
    private let decoder: JSONDecoder

    public init(documentsDirectory: URL) {
        self.receiptsDir = documentsDirectory.appendingPathComponent("Receipts", isDirectory: true)
        self.encoder = JSONEncoder()
        self.encoder.outputFormatting = [.prettyPrinted, .sortedKeys]
        self.encoder.dateEncodingStrategy = .iso8601

        self.decoder = JSONDecoder()
        self.decoder.dateDecodingStrategy = .iso8601
    }

    public func receiptURL(for batchId: UUID) -> URL {
        receiptsDir.appendingPathComponent("\(batchId.uuidString).receipt.json")
    }

    public func loadExistingReceipt(for batchId: UUID) -> RestoreReceipt? {
        let url = receiptURL(for: batchId)
        guard let data = try? Data(contentsOf: url) else { return nil }
        return try? decoder.decode(RestoreReceipt.self, from: data)
    }

    public func saveReceipt(_ receipt: RestoreReceipt) throws -> URL {
        try FileManager.default.createDirectory(at: receiptsDir, withIntermediateDirectories: true)
        let url = receiptURL(for: receipt.batchId)
        let tmp = receiptsDir.appendingPathComponent(".\(receipt.batchId.uuidString).tmp")
        let data = try encoder.encode(receipt)
        try data.write(to: tmp, options: .atomic)
        if FileManager.default.fileExists(atPath: url.path) {
            _ = try FileManager.default.replaceItemAt(url, withItemAt: tmp)
        } else {
            try FileManager.default.moveItem(at: tmp, to: url)
        }
        return url
    }
}
