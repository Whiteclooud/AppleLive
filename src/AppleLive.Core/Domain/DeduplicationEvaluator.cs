using AppleLive.Core.Models;

namespace AppleLive.Core.Domain;

public sealed record KnownSourceIndexEntry(
    string SourceKey,
    long SizeBytes,
    string? ContentSha256,
    AssetId AssetId);

public sealed record KnownLibraryFileEntry(
    AssetFileId FileId,
    AssetId AssetId,
    string RelativePath,
    string FileName,
    long SizeBytes,
    string? ContentSha256);

public sealed record DeduplicationDecision(
    bool IsDuplicate,
    bool RequiresContentHashCheck,
    AssetId? MatchedAssetId,
    string Reason,
    AssetFileId? MatchedAssetFileId = null);

public static class DeduplicationEvaluator
{
    /// <summary>
    /// Builds a deterministic WPD source key that survives USB reconnects where Apple's WPD driver
    /// regenerates volatile PTP session handles in WPD_OBJECT_PERSISTENT_UNIQUE_ID.
    /// Used strictly as a fast pre-check after an initial SHA-256-verified commit.
    /// </summary>
    public static string BuildStableWpdSourceKey(
        string folderHint,
        string fileName,
        long sizeBytes,
        DateTimeOffset? deviceTimeUtc,
        string fallbackPersistentId)
    {
        if (sizeBytes > 0 && deviceTimeUtc.HasValue)
        {
            var normalizedFolder = (folderHint ?? string.Empty).Trim().Replace('\\', '/').Trim('/').ToLowerInvariant();
            var normalizedFile = (fileName ?? string.Empty).Trim().ToLowerInvariant();
            var ticks = deviceTimeUtc.Value.ToUniversalTime().UtcTicks;
            return $"wpd:{normalizedFolder}/{normalizedFile}|{sizeBytes}|{ticks}";
        }

        return fallbackPersistentId;
    }
    /// <summary>
    /// Evaluates whether a device candidate is already backed up.
    /// Never skips solely on filename! If hash is available, exact SizeBytes + ContentSha256
    /// is authoritative regardless of filename/rename. If hash is not yet computed, requires
    /// streaming content check before declaring duplicate unless an exact verified source entry matches.
    /// </summary>
    public static DeduplicationDecision Evaluate(
        DeviceMediaCandidate candidate,
        string? candidateSha256,
        IReadOnlyList<KnownSourceIndexEntry> knownSources,
        IReadOnlyList<KnownLibraryFileEntry> knownFiles)
    {
        if (candidate.SizeBytes <= 0 || candidate.IsCloudOnlyOrUnreadable)
        {
            return new DeduplicationDecision(false, false, null, "资源大小为0或仅在云端，不判定为重复");
        }

        // 1. Authoritative content hash match (handles renamed/moved files cleanly)
        if (!string.IsNullOrWhiteSpace(candidateSha256))
        {
            var matchedByHash = knownFiles.FirstOrDefault(f =>
                f.SizeBytes == candidate.SizeBytes &&
                string.Equals(f.ContentSha256, candidateSha256, StringComparison.OrdinalIgnoreCase));

            if (matchedByHash is not null)
            {
                return new DeduplicationDecision(
                    true,
                    false,
                    matchedByHash.AssetId,
                    $"大小与 SHA-256 与已有文件 {matchedByHash.RelativePath} 一致",
                    matchedByHash.FileId);
            }

            // Same filename but different SHA-256 MUST NOT be skipped!
            return new DeduplicationDecision(false, false, null, "内容校验未匹配，需作为独立原片保留");
        }

        // 2. Fast pre-check before streaming: source key + size match with recorded verified hash
        var sourceMatch = knownSources.FirstOrDefault(s =>
            string.Equals(s.SourceKey, candidate.SourceKey, StringComparison.Ordinal) &&
            s.SizeBytes == candidate.SizeBytes &&
            !string.IsNullOrWhiteSpace(s.ContentSha256));

        if (sourceMatch is not null)
        {
            return new DeduplicationDecision(
                true,
                false,
                sourceMatch.AssetId,
                "设备源标识与已验证文件大小及记录匹配");
        }

        // 3. Same filename + size exists in library without verified source key -> require streaming hash verification
        var potentialNameCollision = knownFiles.Any(f =>
            f.SizeBytes == candidate.SizeBytes &&
            string.Equals(f.FileName, candidate.FileName, StringComparison.OrdinalIgnoreCase));

        if (potentialNameCollision)
        {
            return new DeduplicationDecision(
                false,
                true,
                null,
                "存在同名同大小文件，需逐块读取并校验 SHA-256 后决定是否跳过");
        }

        return new DeduplicationDecision(false, true, null, "待读取并计算 SHA-256");
    }
}
