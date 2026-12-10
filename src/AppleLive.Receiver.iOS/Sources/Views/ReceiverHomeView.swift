import SwiftUI
import UIKit

@MainActor
final class ReceiverViewModel: ObservableObject {
    @Published var bundleURLs: [URL] = []
    @Published var statusMessage: String = "请通过 Windows Apple Devices 文件共享将 .zip 恢复包复制到本应用文档目录。"
    @Published var isImporting: Bool = false
    @Published var latestReceiptURL: URL?
    @Published var itemResults: [RestoreReceiptItem] = []

    private let documentsURL: URL
    private let ledger: ReceiptLedger
    private let importer = PhotoKitImporter()

    init() {
        self.documentsURL = FileManager.default.urls(for: .documentDirectory, in: .userDomainMask)[0]
        self.ledger = ReceiptLedger(documentsDirectory: documentsURL)
        refreshBundles()
    }

    func refreshBundles() {
        let items = (try? FileManager.default.contentsOfDirectory(
            at: documentsURL,
            includingPropertiesForKeys: [.fileSizeKey],
            options: .skipsHiddenFiles
        )) ?? []
        bundleURLs = items.filter { $0.pathExtension.lowercased() == "zip" }
            .sorted { $0.lastPathComponent < $1.lastPathComponent }
    }

    func importBundle(at zipURL: URL) async {
        guard !isImporting else { return }
        isImporting = true
        defer { isImporting = false }

        let tempWorkDir = FileManager.default.temporaryDirectory
            .appendingPathComponent("AppleLiveRestore_\(UUID().uuidString)", isDirectory: true)
        defer { try? FileManager.default.removeItem(at: tempWorkDir) }

        do {
            statusMessage = "正在解包并校验 SHA-256: \(zipURL.lastPathComponent)..."
            let manifest = try ZipExtractor.extractValidatedManifestEntries(from: zipURL, into: tempWorkDir)

            try await importer.ensureAuthorization()

            let prior = ledger.loadExistingReceipt(for: manifest.batchId)
            var existingByItemId = Dictionary(
                uniqueKeysWithValues: (prior?.results ?? []).map { ($0.itemId, $0) }
            )

            var results: [RestoreReceiptItem] = []
            for (idx, item) in manifest.items.enumerated() {
                if let already = existingByItemId[item.itemId], already.status == "succeeded" {
                    results.append(already)
                    continue
                }

                statusMessage = "正在写入系统「照片」 (\(idx + 1)/\(manifest.items.count))..."
                do {
                    let localId = try await importer.importItem(item, extractedRoot: tempWorkDir)
                    let ok = RestoreReceiptItem(
                        itemId: item.itemId,
                        status: "succeeded",
                        photoKitLocalIdentifier: localId,
                        errorCode: nil,
                        errorMessage: nil
                    )
                    results.append(ok)
                    existingByItemId[item.itemId] = ok
                } catch {
                    let fail = RestoreReceiptItem(
                        itemId: item.itemId,
                        status: "failed",
                        photoKitLocalIdentifier: nil,
                        errorCode: "PHOTOKIT_ERROR",
                        errorMessage: error.localizedDescription
                    )
                    results.append(fail)
                }
            }

            let receipt = RestoreReceipt(
                batchId: manifest.batchId,
                deviceName: UIDevice.current.name,
                results: results
            )
            let savedURL = try ledger.saveReceipt(receipt)
            latestReceiptURL = savedURL
            itemResults = results

            let okCount = results.filter { $0.status == "succeeded" }.count
            statusMessage = "导入完成：成功 \(okCount)/\(results.count)。回执已保存至 Receipts/\(savedURL.lastPathComponent)，请通过 Apple Devices 取回核验。"
        } catch {
            statusMessage = "恢复失败：\(error.localizedDescription)"
        }
    }
}

struct ReceiverHomeView: View {
    @StateObject private var vm = ReceiverViewModel()

    var body: some View {
        NavigationStack {
            List {
                Section("状态") {
                    Text(vm.statusMessage)
                        .font(.subheadline)
                    if let receiptURL = vm.latestReceiptURL {
                        Label("回执文件: Receipts/\(receiptURL.lastPathComponent)", systemImage: "checkmark.seal.fill")
                            .foregroundStyle(.green)
                    }
                }

                Section("Documents 中的恢复包") {
                    if vm.bundleURLs.isEmpty {
                        Text("未发现 .zip 恢复包")
                            .foregroundStyle(.secondary)
                    } else {
                        ForEach(vm.bundleURLs, id: \.self) { url in
                            HStack {
                                VStack(alignment: .leading) {
                                    Text(url.lastPathComponent)
                                        .font(.headline)
                                }
                                Spacer()
                                Button("导入到照片") {
                                    Task { await vm.importBundle(at: url) }
                                }
                                .buttonStyle(.borderedProminent)
                                .disabled(vm.isImporting)
                            }
                        }
                    }
                }

                if !vm.itemResults.isEmpty {
                    Section("最近一次回执明细") {
                        ForEach(vm.itemResults) { res in
                            HStack {
                                Text(res.itemId.uuidString.prefix(8))
                                    .font(.caption.monospaced())
                                Spacer()
                                Text(res.status == "succeeded" ? "已写入系统照片" : (res.errorMessage ?? "失败"))
                                    .foregroundStyle(res.status == "succeeded" ? .green : .red)
                                    .font(.caption)
                            }
                        }
                    }
                }
            }
            .navigationTitle("AppleLive 接收器")
            .toolbar {
                ToolbarItem(placement: .topBarTrailing) {
                    Button("刷新") { vm.refreshBundles() }
                }
            }
        }
    }
}
