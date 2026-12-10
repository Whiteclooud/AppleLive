namespace AppleLive.Core.Models;

public sealed record LibraryRecord(
    LibraryId Id,
    string DisplayName,
    string RootPath,
    Guid? VolumeMarkerUuid,
    int IndexSchemaVersion,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset LastOpenedAtUtc,
    DateTimeOffset? LastScannedAtUtc);

public sealed record LibraryStatus(
    LibraryRecord Library,
    LibraryOnlineState OnlineState,
    bool IsWritable,
    string? FileSystemFormat,
    long? AvailableFreeBytes,
    long? SingleFileLimitBytes,
    int TotalAssets,
    string? StatusMessage);

public sealed record FolderNode(
    string Name,
    string RelativePath,
    int DirectAssetCount,
    IReadOnlyList<FolderNode> Children);

public sealed record ScanProgress(
    int DiscoveredFiles,
    int IndexedAssets,
    int SkippedOrFailedFiles,
    string? CurrentRelativePath,
    bool IsCompleted);

public sealed record AssetFileRecord(
    AssetFileId Id,
    AssetId AssetId,
    LibraryId LibraryId,
    FileRole Role,
    string RelativePath,
    string FileName,
    long SizeBytes,
    DateTimeOffset ModifiedUtc,
    string? FileIdentity,
    string? ContentSha256,
    string? AppleContentIdentifier,
    string? MimeOrFormat,
    bool IsImportedByApp,
    DecodeFailureKind DecodeStatus);

public sealed record AssetRecord(
    AssetId Id,
    LibraryId LibraryId,
    AssetKind Kind,
    PairingConfidence PairingConfidence,
    DateTimeOffset CaptureSortTimeUtc,
    int? CaptureOffsetMinutes,
    CaptureTimeSource CaptureTimeSource,
    int? Width,
    int? Height,
    double? DurationSeconds,
    string FolderRelativePath,
    string PrimaryFileName,
    DateTimeOffset IndexedAtUtc);

public sealed record AssetSummary(
    AssetId Id,
    AssetKind Kind,
    PairingConfidence PairingConfidence,
    DateTimeOffset CaptureSortTimeUtc,
    int? CaptureOffsetMinutes,
    CaptureTimeSource CaptureTimeSource,
    int? Width,
    int? Height,
    double? DurationSeconds,
    string FolderRelativePath,
    string PrimaryFileName,
    string PrimaryRelativePath,
    string? PairedVideoRelativePath,
    long PrimaryFileSizeBytes,
    DateTimeOffset PrimaryModifiedUtc,
    DecodeFailureKind DecodeStatus);

public sealed record AssetDetail(
    AssetRecord Asset,
    IReadOnlyList<AssetFileRecord> Files,
    bool IsLibraryOnline,
    string LibraryRootPath);

public sealed record AssetQuery(
    LibraryId LibraryId,
    MediaKindFilter KindFilter = MediaKindFilter.All,
    string? FolderRelativePath = null,
    DateTimeOffset? DateFromUtc = null,
    DateTimeOffset? DateToUtc = null,
    DateTimeOffset? CursorCaptureSortTimeUtc = null,
    AssetId? CursorAssetId = null,
    int PageSize = 120);

public sealed record AssetPageResult(
    IReadOnlyList<AssetSummary> Items,
    bool HasMore,
    DateTimeOffset? NextCursorCaptureSortTimeUtc,
    AssetId? NextCursorAssetId);

public sealed record MediaMetadata(
    DateTimeOffset? CaptureTimeUtc,
    int? CaptureOffsetMinutes,
    CaptureTimeSource CaptureTimeSource,
    int? Width,
    int? Height,
    int ExifOrientation,
    double? DurationSeconds,
    string? AppleContentIdentifier,
    string? DetectedFormat,
    DecodeFailureKind DecodeIssue,
    string? ErrorMessage);

public sealed record SniffedMediaInfo(
    bool IsSupportedMedia,
    FileRole SuggestedRole,
    string FormatName,
    bool IsStillImage,
    bool IsVideo,
    bool IsAppleMov,
    bool IsHeaderValid);
