import Foundation
import Photos

public enum PhotoKitImportError: LocalizedError {
    case authorizationDenied
    case missingCreatedAssetIdentifier
    case missingRequiredFiles

    public var errorDescription: String? {
        switch self {
        case .authorizationDenied:
            return "未获得系统「照片」写入权限，请在 iOS 设置中允许 AppleLive 添加照片。"
        case .missingCreatedAssetIdentifier:
            return "PhotoKit 未返回已创建素材的标识。"
        case .missingRequiredFiles:
            return "找不到待导入的原片文件。"
        }
    }
}

public final class PhotoKitImporter {
    public init() {}

    public func ensureAuthorization() async throws {
        let current = PHPhotoLibrary.authorizationStatus(for: .addOnly)
        if current == .authorized || current == .limited {
            return
        }

        let status = await PHPhotoLibrary.requestAuthorization(for: .addOnly)
        guard status == .authorized || status == .limited else {
            throw PhotoKitImportError.authorizationDenied
        }
    }

    public func importItem(
        _ item: RestoreManifestItem,
        extractedRoot: URL
    ) async throws -> String {
        var createdLocalId: String?

        try await PHPhotoLibrary.shared().performChanges {
            let request = PHAssetCreationRequest.forAsset()
            let options = PHAssetResourceCreationOptions()
            options.shouldMoveFile = false

            if item.kind.caseInsensitiveCompare("LivePhoto") == .orderedSame {
                guard let photo = item.files.first(where: { $0.role == "photo" }),
                      let paired = item.files.first(where: { $0.role == "pairedVideo" }) else {
                    return
                }
                let photoURL = extractedRoot.appendingPathComponent(photo.archiveRelativePath)
                let videoURL = extractedRoot.appendingPathComponent(paired.archiveRelativePath)

                let photoOpts = PHAssetResourceCreationOptions()
                photoOpts.originalFilename = photo.originalFileName
                let videoOpts = PHAssetResourceCreationOptions()
                videoOpts.originalFilename = paired.originalFileName

                request.addResource(with: .photo, fileURL: photoURL, options: photoOpts)
                request.addResource(with: .pairedVideo, fileURL: videoURL, options: videoOpts)
            } else if let video = item.files.first(where: { $0.role == "video" }) {
                let videoURL = extractedRoot.appendingPathComponent(video.archiveRelativePath)
                options.originalFilename = video.originalFileName
                request.addResource(with: .video, fileURL: videoURL, options: options)
            } else if let photo = item.files.first(where: { $0.role == "photo" }) {
                let photoURL = extractedRoot.appendingPathComponent(photo.archiveRelativePath)
                options.originalFilename = photo.originalFileName
                request.addResource(with: .photo, fileURL: photoURL, options: options)
            }

            if let captureDate = item.captureTimeUtc {
                request.creationDate = captureDate
            }

            createdLocalId = request.placeholderForCreatedAsset?.localIdentifier
        }

        guard let localId = createdLocalId, !localId.isEmpty else {
            throw PhotoKitImportError.missingCreatedAssetIdentifier
        }

        return localId
    }
}
