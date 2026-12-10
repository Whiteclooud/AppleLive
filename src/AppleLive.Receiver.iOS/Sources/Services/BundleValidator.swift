import CryptoKit
import Foundation

public enum BundleValidationError: LocalizedError {
    case unsupportedSchemaVersion(Int)
    case emptyItems
    case duplicateItemId(UUID)
    case unsafePath(String)
    case disallowedRole(String)
    case disallowedExtension(String)
    case incompleteLivePhoto(UUID)
    case sizeExceeded(String)
    case checksumMismatch(String)
    case fileMissing(String)

    public var errorDescription: String? {
        switch self {
        case .unsupportedSchemaVersion(let v): return "不支持的恢复清单版本: \(v)"
        case .emptyItems: return "恢复清单不包含任何条目"
        case .duplicateItemId(let id): return "存在重复条目 ID: \(id.uuidString)"
        case .unsafePath(let p): return "非法或越界归档路径: \(p)"
        case .disallowedRole(let r): return "不允许的资源角色: \(r)"
        case .disallowedExtension(let f): return "不支持的媒体扩展名: \(f)"
        case .incompleteLivePhoto(let id): return "实况条目缺少配对原片: \(id.uuidString)"
        case .sizeExceeded(let msg): return msg
        case .checksumMismatch(let f): return "文件 SHA-256 校验失败: \(f)"
        case .fileMissing(let f): return "解包后文件缺失: \(f)"
        }
    }
}

public enum BundleValidator {
    public static let maxSingleFileBytes: Int64 = 16 * 1024 * 1024 * 1024
    public static let maxBatchBytes: Int64 = 64 * 1024 * 1024 * 1024
    private static let allowedRoles: Set<String> = ["photo", "video", "pairedVideo"]
    private static let allowedExtensions: Set<String> = ["jpg", "jpeg", "heic", "heif", "png", "mov", "mp4", "m4v"]

    public static func validateManifest(_ manifest: RestoreManifest) throws {
        guard manifest.schemaVersion == 1 else {
            throw BundleValidationError.unsupportedSchemaVersion(manifest.schemaVersion)
        }
        guard !manifest.items.isEmpty else {
            throw BundleValidationError.emptyItems
        }

        var seenIds = Set<UUID>()
        var totalBytes: Int64 = 0

        for item in manifest.items {
            guard seenIds.insert(item.itemId).inserted else {
                throw BundleValidationError.duplicateItemId(item.itemId)
            }

            if item.kind.caseInsensitiveCompare("LivePhoto") == .orderedSame {
                let hasPhoto = item.files.contains { $0.role == "photo" }
                let hasPairedVideo = item.files.contains { $0.role == "pairedVideo" }
                guard hasPhoto && hasPairedVideo else {
                    throw BundleValidationError.incompleteLivePhoto(item.itemId)
                }
            }

            for file in item.files {
                guard allowedRoles.contains(file.role) else {
                    throw BundleValidationError.disallowedRole(file.role)
                }
                guard isSafeRelativePath(file.archiveRelativePath) else {
                    throw BundleValidationError.unsafePath(file.archiveRelativePath)
                }
                let ext = URL(fileURLWithPath: file.originalFileName).pathExtension.lowercased()
                guard allowedExtensions.contains(ext) else {
                    throw BundleValidationError.disallowedExtension(file.originalFileName)
                }
                guard file.sizeBytes > 0 && file.sizeBytes <= maxSingleFileBytes else {
                    throw BundleValidationError.sizeExceeded("文件大小非法或超限: \(file.originalFileName)")
                }
                totalBytes += file.sizeBytes
            }
        }

        guard totalBytes <= maxBatchBytes else {
            throw BundleValidationError.sizeExceeded("恢复包总大小超过限制")
        }
    }

    public static func verifyExtractedFile(at url: URL, expectedFile: RestoreManifestFile) throws {
        let fm = FileManager.default
        guard fm.fileExists(atPath: url.path) else {
            throw BundleValidationError.fileMissing(expectedFile.originalFileName)
        }

        let attrs = try fm.attributesOfItem(atPath: url.path)
        if let type = attrs[.type] as? FileAttributeType, type == .typeSymbolicLink {
            throw BundleValidationError.unsafePath(expectedFile.archiveRelativePath)
        }

        let actualSize = (attrs[.size] as? NSNumber)?.int64Value ?? -1
        guard actualSize == expectedFile.sizeBytes else {
            throw BundleValidationError.sizeExceeded("文件大小不匹配: \(expectedFile.originalFileName)")
        }

        let actualSha = try streamingSha256Hex(of: url)
        guard actualSha.caseInsensitiveCompare(expectedFile.sha256) == .orderedSame else {
            throw BundleValidationError.checksumMismatch(expectedFile.originalFileName)
        }
    }

    public static func isSafeRelativePath(_ path: String) -> Bool {
        guard !path.isEmpty,
              !path.hasPrefix("/"),
              !path.hasPrefix("\\"),
              !path.contains("\\"),
              !path.contains(":"),
              !path.contains("\0") else {
            return false
        }
        let parts = path.split(separator: "/", omittingEmptySubsequences: false)
        return parts.allSatisfy { !$0.isEmpty && $0 != "." && $0 != ".." }
    }

    public static func streamingSha256Hex(of fileURL: URL) throws -> String {
        let handle = try FileHandle(forReadingFrom: fileURL)
        defer { try? handle.close() }

        var hasher = SHA256()
        let chunkSize = 128 * 1024
        while true {
            let data = try handle.read(upToCount: chunkSize) ?? Data()
            if data.isEmpty { break }
            hasher.update(data: data)
        }

        let digest = hasher.finalize()
        return digest.map { String(format: "%02x", $0) }.joined()
    }
}
