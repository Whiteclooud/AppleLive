namespace AppleLive.Core.Models;

public enum AssetKind
{
    Still = 0,
    Video = 1,
    LivePhoto = 2,
    Unpaired = 3
}

public enum FileRole
{
    Photo = 0,
    Video = 1,
    PairedVideo = 2,
    Sidecar = 3,
    Other = 4
}

public enum CaptureTimeSource
{
    Unknown = 0,
    ExifDateTimeOriginal = 1,
    QuickTimeCreationDate = 2,
    FileModifiedUtc = 3
}

public enum PairingConfidence
{
    NotApplicable = 0,
    AppleContentIdentifier = 1,
    FilenameAndTimestamp = 2,
    UnpairedMissingPartner = 3,
    AmbiguousMultipleCandidates = 4
}

public enum JobItemStatus
{
    Pending = 0,
    InProgress = 1,
    Succeeded = 2,
    SkippedDuplicate = 3,
    AwaitingPartner = 4,
    AwaitingPhoneConfirmation = 5,
    NeedsReview = 6,
    Failed = 7,
    Cancelled = 8
}

public enum LibraryOnlineState
{
    Online = 0,
    Offline = 1,
    ReadOnly = 2
}

public enum DecodeFailureKind
{
    None = 0,
    MissingHeifCodec = 1,
    MissingHevcCodec = 2,
    CorruptedFile = 3,
    FileMissing = 4,
    DriveOffline = 5,
    UnsupportedFormat = 6
}

public enum MediaKindFilter
{
    All = 0,
    LivePhoto = 1,
    Video = 2,
    Still = 3,
    Unpaired = 4
}

public enum DeviceConnectionState
{
    Disconnected = 0,
    ConnectedReady = 1,
    LockedOrUntrusted = 2,
    DriverMissing = 3,
    Error = 4
}

public enum FailureCategory
{
    None = 0,
    DeviceDisconnected = 1,
    DeviceLocked = 2,
    CloudOnlyNotDownloaded = 3,
    InsufficientDiskSpace = 4,
    FileSystemLimitExceeded = 5,
    ReadPermissionDenied = 6,
    WritePermissionDenied = 7,
    ChecksumMismatch = 8,
    CorruptedSource = 9,
    TargetCollision = 10,
    Cancelled = 11,
    Unknown = 12
}
