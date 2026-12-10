namespace AppleLive.Core.Models;

public enum EngineKind
{
    LibMpv = 0,
    FFmpeg = 1,
    HeicDecoder = 2,
    AppleDeviceDriver = 3
}

public enum EngineState
{
    Ready = 0,
    ExternalReused = 1,
    NotInstalled = 2,
    Installing = 3,
    MissingDriver = 4,
    Error = 5
}

public sealed record EngineInfo(
    EngineKind Kind,
    string DisplayName,
    string Description,
    EngineState State,
    string? InstalledVersion,
    string? LockedVersion,
    string? ActivePath,
    bool IsCustomPath,
    bool IsAutoDetectedExternal,
    bool CanOneClickInstall,
    bool CanConfigureCustomPath,
    IReadOnlyList<string> Capabilities,
    string? StatusMessage);

public sealed record EngineInstallProgress(
    EngineKind Kind,
    string Stage,
    double ProgressRatio,
    string Message);

public sealed record MirrorPreset(
    string Id,
    string DisplayName,
    string PrefixUrl);

public sealed record MirrorConnectivityResult(
    bool IsReachable,
    int? LatencyMs,
    int? StatusCode,
    string Message);
