using AppleLive.Core.Models;

namespace AppleLive.Core.Domain;

public sealed record ManifestValidationResult(bool IsValid, IReadOnlyList<string> Errors);

public static class RestoreManifestValidator
{
    public const long DefaultMaxSingleFileBytes = 16L * 1024 * 1024 * 1024; // 16 GiB
    public const long DefaultMaxBatchBytes = 64L * 1024 * 1024 * 1024;      // 64 GiB

    private static readonly HashSet<string> AllowedRoles = new(StringComparer.OrdinalIgnoreCase)
    {
        "photo", "video", "pairedVideo"
    };

    private static readonly HashSet<string> AllowedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".heic", ".heif", ".png", ".mov", ".mp4", ".m4v"
    };

    public static ManifestValidationResult Validate(
        RestoreManifest manifest,
        long maxSingleFileBytes = DefaultMaxSingleFileBytes,
        long maxBatchBytes = DefaultMaxBatchBytes)
    {
        var errors = new List<string>();

        if (manifest.SchemaVersion != 1)
        {
            errors.Add($"不支持的 manifest schemaVersion: {manifest.SchemaVersion}");
        }

        if (manifest.BatchId == Guid.Empty)
        {
            errors.Add("batchId 不能为空");
        }

        if (manifest.Items.Count == 0)
        {
            errors.Add("manifest items 不能为空");
        }

        var seenItemIds = new HashSet<Guid>();
        var seenArchivePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long computedTotalBytes = 0;

        foreach (var item in manifest.Items)
        {
            if (item.ItemId == Guid.Empty)
            {
                errors.Add("存在空 itemId");
            }
            else if (!seenItemIds.Add(item.ItemId))
            {
                errors.Add($"重复的 itemId: {item.ItemId}");
            }

            if (item.Files.Count == 0)
            {
                errors.Add($"条目 {item.ItemId} 缺少文件列表");
                continue;
            }

            if (string.Equals(item.Kind, "LivePhoto", StringComparison.OrdinalIgnoreCase))
            {
                var hasPhoto = item.Files.Any(f => string.Equals(f.Role, "photo", StringComparison.OrdinalIgnoreCase));
                var hasPairedVideo = item.Files.Any(f => string.Equals(f.Role, "pairedVideo", StringComparison.OrdinalIgnoreCase));
                if (!hasPhoto || !hasPairedVideo)
                {
                    errors.Add($"LivePhoto 条目 {item.ItemId} 必须同时包含 photo 与 pairedVideo");
                }
            }

            foreach (var file in item.Files)
            {
                if (!AllowedRoles.Contains(file.Role))
                {
                    errors.Add($"不允许的文件角色: {file.Role}");
                }

                if (!IsSafeArchiveRelativePath(file.ArchiveRelativePath))
                {
                    errors.Add($"非法归档路径: {file.ArchiveRelativePath}");
                }
                else if (!seenArchivePaths.Add(file.ArchiveRelativePath))
                {
                    errors.Add($"重复的归档路径: {file.ArchiveRelativePath}");
                }

                var ext = Path.GetExtension(file.OriginalFileName);
                if (!AllowedExtensions.Contains(ext))
                {
                    errors.Add($"不允许恢复的文件扩展名: {file.OriginalFileName}");
                }

                if (file.SizeBytes <= 0 || file.SizeBytes > maxSingleFileBytes)
                {
                    errors.Add($"文件大小超限或为0: {file.OriginalFileName} ({file.SizeBytes})");
                }

                if (string.IsNullOrWhiteSpace(file.Sha256) || file.Sha256.Length != 64)
                {
                    errors.Add($"无效 SHA-256: {file.OriginalFileName}");
                }

                computedTotalBytes += file.SizeBytes;
            }
        }

        if (computedTotalBytes > maxBatchBytes)
        {
            errors.Add($"批次总大小超过上限: {computedTotalBytes} > {maxBatchBytes}");
        }

        return new ManifestValidationResult(errors.Count == 0, errors);
    }

    public static bool IsSafeArchiveRelativePath(string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            return false;
        }

        if (relativePath.StartsWith('/') || relativePath.StartsWith('\\') || Path.IsPathRooted(relativePath))
        {
            return false;
        }

        if (relativePath.Contains('\\') || relativePath.Contains('\0') || relativePath.Contains(':'))
        {
            return false;
        }

        var segments = relativePath.Split('/');
        foreach (var seg in segments)
        {
            if (string.IsNullOrEmpty(seg) || seg == "." || seg == "..")
            {
                return false;
            }
        }

        return true;
    }
}
