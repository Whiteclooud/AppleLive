namespace AppleLive.Core.Models;

public sealed record DeviceStatus(
    DeviceId? DeviceId,
    string? FriendlyName,
    DeviceConnectionState State,
    string Message,
    bool CanEnumerateMedia);

public sealed record DeviceMediaCandidate(
    DeviceId DeviceId,
    DeviceResourceId ResourceId,
    string SourceKey,
    string FileName,
    string FolderHint,
    FileRole Role,
    long SizeBytes,
    DateTimeOffset? ModifiedUtc,
    DateTimeOffset? CaptureTimeUtc,
    string? AppleContentIdentifier,
    bool IsCloudOnlyOrUnreadable,
    string? UnreadableReason);

public sealed record DeviceFolderBatch(
    int FolderIndex,
    int TotalFolders,
    int TotalDeviceObjects,
    string FolderPath,
    int RawObjectCount,
    IReadOnlyList<DeviceMediaCandidate> Candidates);

public sealed record ImportPlanItem(
    Guid GroupId,
    AssetKind PlannedKind,
    IReadOnlyList<DeviceMediaCandidate> Resources,
    bool IsSkippedDuplicate,
    string? SkipReason,
    bool IsBlocked,
    string? BlockReason);

public sealed record ImportPlan(
    ImportJobId JobId,
    LibraryId LibraryId,
    DeviceId DeviceId,
    string DeviceName,
    DateTimeOffset CreatedAtUtc,
    IReadOnlyList<ImportPlanItem> Items,
    long TotalBytesToCopy);

public sealed record ImportRequest(
    LibraryId LibraryId,
    ImportPlan Plan,
    bool UserConfirmedTargetDirectory);

public sealed record ImportJobRecord(
    ImportJobId Id,
    LibraryId LibraryId,
    DeviceId DeviceId,
    string DeviceName,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset? CompletedAtUtc,
    bool IsCancelled,
    int TotalItems,
    int SucceededItems,
    int SkippedDuplicateItems,
    int AwaitingPartnerItems,
    int FailedItems);

public sealed record ImportItemRecord(
    Guid Id,
    ImportJobId JobId,
    Guid GroupId,
    string SourceKey,
    string FileName,
    FileRole Role,
    JobItemStatus Status,
    FailureCategory FailureCategory,
    string? TargetRelativePath,
    string? StagingRelativePath,
    long ExpectedSizeBytes,
    long CopiedSizeBytes,
    string? ComputedSha256,
    AssetId? CommittedAssetId,
    string? ErrorMessage,
    DateTimeOffset UpdatedAtUtc);

public sealed record ImportProgress(
    ImportJobId JobId,
    int TotalItems,
    int CompletedItems,
    int SucceededItems,
    int SkippedDuplicateItems,
    int AwaitingPartnerItems,
    int FailedItems,
    string? CurrentFileName,
    long CurrentFileBytesCopied,
    long CurrentFileTotalBytes,
    string? PhaseDescription = null,
    int CurrentFolderIndex = 0,
    int TotalFolders = 0,
    string? CurrentFolderName = null,
    int ScannedObjects = 0,
    int TotalDeviceObjects = 0,
    long TotalBytesCopiedSoFar = 0,
    double BytesPerSecond = 0,
    bool IsPaused = false);

public sealed record GroupCommitJournal(
    Guid GroupId,
    ImportJobId JobId,
    LibraryId LibraryId,
    AssetKind PlannedKind,
    DateTimeOffset CreatedAtUtc,
    IReadOnlyList<GroupCommitFileEntry> Files,
    bool FilesMovedToTarget,
    bool DatabaseCommitted);

public sealed record GroupCommitFileEntry(
    Guid ImportItemId,
    string SourceKey,
    FileRole Role,
    string FileName,
    string StagingRelativePath,
    string TargetRelativePath,
    long SizeBytes,
    string Sha256,
    DateTimeOffset CaptureTimeUtc,
    int? CaptureOffsetMinutes,
    CaptureTimeSource CaptureTimeSource,
    string? AppleContentIdentifier,
    int? Width,
    int? Height,
    double? DurationSeconds,
    DateTimeOffset? DeviceModifiedUtc = null);

public sealed record RestoreRequest(
    LibraryId LibraryId,
    IReadOnlyList<AssetId> AssetIds,
    string OutputZipPath);

public sealed record RestoreJobRecord(
    RestoreJobId Id,
    LibraryId LibraryId,
    string BundlePath,
    DateTimeOffset CreatedAtUtc,
    int TotalItems,
    int SucceededItems,
    int AwaitingConfirmationItems,
    int NeedsReviewItems,
    int FailedItems);

public sealed record RestoreItemRecord(
    Guid Id,
    RestoreJobId JobId,
    AssetId AssetId,
    AssetKind Kind,
    string DisplayName,
    JobItemStatus Status,
    string? PhoneAssetLocalIdentifier,
    string? ErrorMessage,
    DateTimeOffset UpdatedAtUtc);

public sealed record RestoreManifest(
    int SchemaVersion,
    Guid BatchId,
    DateTimeOffset CreatedAtUtc,
    long TotalPayloadBytes,
    IReadOnlyList<RestoreManifestItem> Items);

public sealed record RestoreManifestItem(
    Guid ItemId,
    Guid AssetId,
    string Kind,
    DateTimeOffset? CaptureTimeUtc,
    IReadOnlyList<RestoreManifestFile> Files);

public sealed record RestoreManifestFile(
    string Role,
    string ArchiveRelativePath,
    string OriginalFileName,
    long SizeBytes,
    string Sha256);

public sealed record RestoreReceipt(
    int ReceiptVersion,
    Guid BatchId,
    DateTimeOffset CompletedAtUtc,
    string? DeviceName,
    string? ReceiverVersion,
    IReadOnlyList<RestoreReceiptItem> Results);

public sealed record RestoreReceiptItem(
    Guid ItemId,
    string Status,
    string? PhotoKitLocalIdentifier,
    string? ErrorCode,
    string? ErrorMessage);

public sealed record ExportOriginalsResult(
    int RequestedAssets,
    int ExportedAssets,
    int ExportedFiles,
    string DestinationDirectory,
    IReadOnlyList<string> ExportedPaths,
    IReadOnlyList<string> Failures,
    string Notice);

public sealed record AppSettings(
    bool AutoImportOnConnect = false,
    long ThumbnailCacheMaxBytes = 1024L * 1024 * 1024,
    bool DiagnosticsLoggingEnabled = false,
    Guid? LastLibraryId = null,
    string? CustomCacheDirectory = null,
    string ThemePreference = "System",
    string? CustomLibMpvPath = null,
    string? CustomFFmpegPath = null,
    string DownloadMirrorPreset = "gh-proxy.com",
    string DownloadMirrorBaseUrl = "https://gh-proxy.com/");
