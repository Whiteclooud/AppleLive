using AppleLive.Core.Models;

namespace AppleLive.Core.Abstractions;

public interface IClock
{
    DateTimeOffset UtcNow { get; }
    TimeZoneInfo LocalTimeZone { get; }
}

public interface IAppSettingsStore
{
    Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default);
    Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default);
}

public interface ILibraryVolumeMonitor
{
    Task<VolumeStatusInfo> InspectAsync(LibraryRecord library, CancellationToken cancellationToken = default);
    Task<Guid?> TryReadVolumeMarkerUuidAsync(string rootPath, CancellationToken cancellationToken = default);
    Task<Guid> EnsureVolumeMarkerAsync(string rootPath, Guid? preferredUuid = null, CancellationToken cancellationToken = default);
}

public interface ILibraryStore
{
    Task<IReadOnlyList<LibraryRecord>> ListLibrariesAsync(CancellationToken cancellationToken = default);
    Task<LibraryRecord> RegisterOrOpenLibraryAsync(string rootPath, Guid? markerUuid, CancellationToken cancellationToken = default);
    Task UpdateLibraryRootPathAsync(LibraryId libraryId, string newRootPath, CancellationToken cancellationToken = default);
    Task MarkLibraryScannedAsync(LibraryId libraryId, DateTimeOffset scannedAtUtc, CancellationToken cancellationToken = default);
    Task<LibraryStatus> GetStatusAsync(LibraryId libraryId, CancellationToken cancellationToken = default);

    Task UpsertScannedAssetsAsync(
        LibraryId libraryId,
        IReadOnlyList<(AssetRecord Asset, IReadOnlyList<AssetFileRecord> Files)> entries,
        CancellationToken cancellationToken = default);

    Task RemoveMissingPathsNotInSetAsync(
        LibraryId libraryId,
        IReadOnlySet<string> seenRelativePaths,
        CancellationToken cancellationToken = default);

    Task ClearLibraryIndexAsync(LibraryId libraryId, CancellationToken cancellationToken = default);

    Task<AssetPageResult> QueryAsync(AssetQuery query, CancellationToken cancellationToken = default);
    Task<AssetDetail?> GetAssetDetailAsync(LibraryId libraryId, AssetId assetId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<FolderNode>> GetFolderTreeAsync(LibraryId libraryId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<Domain.KnownSourceIndexEntry>> GetKnownSourcesAsync(LibraryId libraryId, DeviceId deviceId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<Domain.KnownLibraryFileEntry>> GetKnownFilesAsync(LibraryId libraryId, CancellationToken cancellationToken = default);
    Task UpdateAssetFileSha256Async(LibraryId libraryId, AssetFileId fileId, string sha256, CancellationToken cancellationToken = default);

    Task RecordImportJobStartAsync(ImportJobRecord job, IReadOnlyList<ImportItemRecord> items, CancellationToken cancellationToken = default);
    Task UpsertImportItemsAsync(LibraryId libraryId, IReadOnlyList<ImportItemRecord> items, CancellationToken cancellationToken = default);
    Task UpdateImportItemAsync(ImportItemRecord item, CancellationToken cancellationToken = default);
    Task CompleteImportJobAsync(ImportJobRecord job, CancellationToken cancellationToken = default);
    Task RecordVerifiedSourceLinkAsync(
        LibraryId libraryId,
        DeviceId deviceId,
        string sourceKey,
        AssetFileId assetFileId,
        AssetId assetId,
        string fileName,
        long sizeBytes,
        DateTimeOffset? modifiedUtc,
        CancellationToken cancellationToken = default);
    Task RegisterImportedGroupAsync(
        LibraryId libraryId,
        DeviceId deviceId,
        AssetRecord asset,
        IReadOnlyList<AssetFileRecord> files,
        IReadOnlyList<(string SourceKey, AssetFileId AssetFileId, string FileName, long SizeBytes, DateTimeOffset? ModifiedUtc)> sourceLinks,
        IReadOnlyList<ImportItemRecord> updatedItems,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ImportJobRecord>> ListImportJobsAsync(LibraryId libraryId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ImportItemRecord>> ListImportItemsAsync(ImportJobId jobId, CancellationToken cancellationToken = default);

    Task CreateRestoreJobAsync(RestoreJobRecord job, IReadOnlyList<RestoreItemRecord> items, CancellationToken cancellationToken = default);
    Task UpdateRestoreJobAndItemsAsync(RestoreJobRecord job, IReadOnlyList<RestoreItemRecord> items, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<RestoreJobRecord>> ListRestoreJobsAsync(LibraryId libraryId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<RestoreItemRecord>> ListRestoreItemsAsync(RestoreJobId jobId, CancellationToken cancellationToken = default);
    Task<RestoreJobRecord?> GetRestoreJobByBatchIdAsync(Guid batchId, CancellationToken cancellationToken = default);
}

public interface ILibraryScanner
{
    Task ScanAsync(
        LibraryRecord library,
        IProgress<ScanProgress>? progress = null,
        CancellationToken cancellationToken = default);
}

public interface IImageMetadataReader
{
    Task<MediaMetadata> ReadMetadataAsync(string fullPath, SniffedMediaInfo sniffed, CancellationToken cancellationToken = default);

    Task<MediaBasicInfo> ReadBasicInfoAsync(
        string fullPath,
        SniffedMediaInfo sniffed,
        long primarySizeBytes,
        long? pairedVideoSizeBytes,
        double? durationSeconds,
        string relativePath,
        CancellationToken cancellationToken = default);
}

public interface IThumbnailService
{
    Task<ThumbnailResult> GetOrCreateThumbnailAsync(
        LibraryId libraryId,
        string fullFilePath,
        string relativePath,
        long sizeBytes,
        DateTimeOffset modifiedUtc,
        SniffedMediaInfo sniffed,
        int maxPixelSize = 360,
        CancellationToken cancellationToken = default);

    Task<ImageDecodeResult> DecodeFullImageAsync(
        string fullFilePath,
        SniffedMediaInfo sniffed,
        int maxPixelWidth = 3840,
        CancellationToken cancellationToken = default);

    Task<long> GetCacheSizeBytesAsync(LibraryId libraryId, CancellationToken cancellationToken = default);
    Task ClearCacheAsync(LibraryId libraryId, CancellationToken cancellationToken = default);
}

public interface IPhoneMediaSource
{
    string ProviderName { get; }
    Task<DeviceStatus> GetStatusAsync(CancellationToken cancellationToken = default);
    IAsyncEnumerable<DeviceMediaCandidate> EnumerateAsync(CancellationToken cancellationToken = default);
    Task<Stream> OpenReadAsync(DeviceResourceId resourceId, CancellationToken cancellationToken = default);
}

public interface IFolderStreamingPhoneMediaSource : IPhoneMediaSource
{
    IAsyncEnumerable<DeviceFolderBatch> EnumerateByFolderAsync(
        int? maxCandidates = null,
        IProgress<string>? scanProgress = null,
        CancellationToken cancellationToken = default);
}

public interface IImportCoordinator
{
    Task<ImportPlan> BuildPlanAsync(
        LibraryRecord library,
        int? maxCandidates = null,
        IProgress<string>? scanStatusProgress = null,
        CancellationToken cancellationToken = default);
    Task<ImportJobRecord> StartAsync(ImportRequest request, IProgress<ImportProgress>? progress = null, CancellationToken cancellationToken = default);
    Task<ImportJobRecord> RunStreamingImportAsync(
        LibraryRecord library,
        bool userConfirmedTargetDirectory,
        int? maxCandidates = null,
        Func<CancellationToken, Task>? waitIfPausedAsync = null,
        IProgress<ImportProgress>? progress = null,
        CancellationToken cancellationToken = default);
    Task<ImportJobRecord> RetryFailedItemsAsync(LibraryRecord library, ImportJobId jobId, IProgress<ImportProgress>? progress = null, CancellationToken cancellationToken = default);
    Task<TransactionRecoveryReport> RecoverInterruptedTransactionsAsync(LibraryRecord library, CancellationToken cancellationToken = default);
}

public interface IRestoreCoordinator
{
    Task<RestoreJobRecord> CreateRestoreBundleAsync(RestoreRequest request, CancellationToken cancellationToken = default);
    Task<ReceiptImportSummary> ImportReceiptAsync(LibraryId libraryId, string receiptFilePath, CancellationToken cancellationToken = default);
    Task<ExportOriginalsResult> ExportOriginalsToFolderAsync(LibraryRecord library, IReadOnlyList<AssetId> assetIds, string destinationDirectory, CancellationToken cancellationToken = default);
}

public interface IEngineManager
{
    string ToolsDirectory { get; }
    event EventHandler? EnginesChanged;
    Task<IReadOnlyList<EngineInfo>> ScanAllAsync(CancellationToken cancellationToken = default);
    Task<EngineInfo> InstallEngineAsync(EngineKind kind, IProgress<EngineInstallProgress>? progress = null, CancellationToken cancellationToken = default);
    Task<EngineInfo> SetCustomPathAsync(EngineKind kind, string? customPath, CancellationToken cancellationToken = default);
    Task<MirrorConnectivityResult> TestMirrorConnectivityAsync(string? mirrorPrefix, CancellationToken cancellationToken = default);
    string? ResolveLibMpvDllPath();
    string? ResolveFFmpegExePath();
}
