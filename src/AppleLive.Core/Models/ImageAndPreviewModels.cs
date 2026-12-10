namespace AppleLive.Core.Models;

public sealed record ImageDecodeResult(
    bool IsSuccess,
    byte[]? Bgra32Pixels,
    int Width,
    int Height,
    int Stride,
    DecodeFailureKind FailureKind,
    string? ErrorMessage);

public sealed record ThumbnailResult(
    bool IsSuccess,
    string? CachedImagePath,
    DecodeFailureKind FailureKind,
    string? ErrorMessage);

public sealed record VolumeStatusInfo(
    LibraryOnlineState OnlineState,
    bool IsWritable,
    string? FileSystemFormat,
    long? AvailableFreeBytes,
    long? SingleFileLimitBytes,
    Guid? VolumeMarkerUuid,
    string? DiagnosticMessage);

public sealed record TransactionRecoveryReport(
    int ResumedCommits,
    int CleanedIncompleteFiles,
    int FailedRecoveries,
    IReadOnlyList<string> Messages);

public sealed record ReceiptImportSummary(
    RestoreJobId JobId,
    int SucceededCount,
    int NeedsReviewCount,
    int FailedCount,
    IReadOnlyList<string> Messages);

public sealed record MediaBasicInfo(
    string? CameraDisplay,
    string? LensModel,
    string? FocalLengthDisplay,
    string? ApertureDisplay,
    string? ShutterSpeedDisplay,
    string? IsoDisplay,
    int? PixelWidth,
    int? PixelHeight,
    bool IsHdr,
    string? HdrBadgeLabel,
    string? HdrDetailDescription,
    string? FileFormat,
    long PrimarySizeBytes,
    long? PairedVideoSizeBytes,
    double? DurationSeconds,
    string? RelativePath);
