import Foundation
import ZIPFoundation

public enum ZipExtractor {
    public static func extractValidatedManifestEntries(
        from zipURL: URL,
        into destinationDir: URL
    ) throws -> RestoreManifest {
        let fm = FileManager.default
        if fm.fileExists(atPath: destinationDir.path) {
            try fm.removeItem(at: destinationDir)
        }
        try fm.createDirectory(at: destinationDir, withIntermediateDirectories: true)

        guard let archive = Archive(url: zipURL, accessMode: .read) else {
            throw BundleValidationError.fileMissing(zipURL.lastPathComponent)
        }

        guard let manifestEntry = archive["manifest.json"] else {
            throw BundleValidationError.fileMissing("manifest.json")
        }

        var manifestData = Data()
        _ = try archive.extract(manifestEntry) { chunk in
            manifestData.append(chunk)
        }

        let decoder = JSONDecoder()
        decoder.dateDecodingStrategy = .iso8601
        let manifest = try decoder.decode(RestoreManifest.self, from: manifestData)
        try BundleValidator.validateManifest(manifest)

        let canonicalDest = destinationDir.standardizedFileURL.path
        for item in manifest.items {
            for file in item.files {
                guard let entry = archive[file.archiveRelativePath] else {
                    throw BundleValidationError.fileMissing(file.archiveRelativePath)
                }

                // Refuse symlinks or entries outside destination directory
                guard entry.type == .file else {
                    throw BundleValidationError.unsafePath(file.archiveRelativePath)
                }

                let targetURL = destinationDir.appendingPathComponent(file.archiveRelativePath).standardizedFileURL
                guard targetURL.path.hasPrefix(canonicalDest + "/") else {
                    throw BundleValidationError.unsafePath(file.archiveRelativePath)
                }

                try fm.createDirectory(at: targetURL.deletingLastPathComponent(), withIntermediateDirectories: true)
                _ = try archive.extract(entry, to: targetURL)
                try BundleValidator.verifyExtractedFile(at: targetURL, expectedFile: file)
            }
        }

        return manifest
    }
}
