using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using AppleLive.Core.Abstractions;
using AppleLive.Core.Domain;
using AppleLive.Core.Models;
using AppleLive.Infrastructure.Persistence;
using Microsoft.Win32;
using SharpCompress.Archives;
using SharpCompress.Common;
using SharpCompress.Readers;

namespace AppleLive.Infrastructure.Engines;

internal sealed record EngineArchiveSpec(
    string LockedVersion,
    string DownloadUrl,
    string Sha256,
    string TargetFileName);

public sealed class CoreEngineManager : IEngineManager
{
    private static readonly EngineArchiveSpec DefaultLibMpvSpec = new(
        LockedVersion: "20261210-git-afd3864",
        DownloadUrl: "https://github.com/shinchiro/mpv-winbuild-cmake/releases/download/20261210/mpv-dev-x86_64-20261210-git-afd386480c.7z",
        Sha256: "9f7cb0c52e4e1297aa5ab2e33fe59273b81646a8d93b9361042d8d4c875d3af5",
        TargetFileName: "libmpv-2.dll");

    private static readonly EngineArchiveSpec DefaultFFmpegSpec = new(
        LockedVersion: "N-129746-g840e827",
        DownloadUrl: "https://github.com/BtbN/FFmpeg-Builds/releases/download/autobuild-2026-12-09-12-43/ffmpeg-N-129746-g840e827cc0-win64-gpl.zip",
        Sha256: "f1bfd24b6396e5a0ca00d2eb6740aee2d742a63dd10b7e96eb193be449bb2d78",
        TargetFileName: "ffmpeg.exe");

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate uint MpvClientApiVersionDelegate();

    private readonly AppDataPaths _paths;
    private readonly IAppSettingsStore _settingsStore;
    private readonly IPhoneMediaSource? _phoneSource;
    private readonly HttpClient _httpClient;
    private readonly EngineArchiveSpec _libMpvSpec;
    private readonly EngineArchiveSpec _ffmpegSpec;
    private readonly Func<EngineKind, string, (bool Ok, string? Error)>? _smokeTestOverride;
    private readonly SemaphoreSlim _installGate = new(1, 1);

    private string? _cachedLibMpvPath;
    private string? _cachedFFmpegPath;

    public string ToolsDirectory => _paths.ToolsDirectory;

    public event EventHandler? EnginesChanged;

    static CoreEngineManager()
    {
        // Only invoked after strict SHA-256 verification on pinned engine archives.
        const long maxTrustedDictionaryBytes = 256L * 1024 * 1024;
        if (DictionarySizeLimits.Lzma2 < maxTrustedDictionaryBytes)
        {
            DictionarySizeLimits.Lzma2 = maxTrustedDictionaryBytes;
        }
        if (DictionarySizeLimits.Lzma < maxTrustedDictionaryBytes)
        {
            DictionarySizeLimits.Lzma = maxTrustedDictionaryBytes;
        }
    }

    public CoreEngineManager(
        AppDataPaths paths,
        IAppSettingsStore settingsStore,
        IPhoneMediaSource? phoneSource = null,
        HttpClient? httpClient = null)
        : this(paths, settingsStore, phoneSource, httpClient, DefaultLibMpvSpec, DefaultFFmpegSpec, null)
    {
    }

    internal CoreEngineManager(
        AppDataPaths paths,
        IAppSettingsStore settingsStore,
        IPhoneMediaSource? phoneSource,
        HttpClient? httpClient,
        EngineArchiveSpec libMpvSpec,
        EngineArchiveSpec ffmpegSpec,
        Func<EngineKind, string, (bool Ok, string? Error)>? smokeTestOverride = null)
    {
        _paths = paths;
        _settingsStore = settingsStore;
        _phoneSource = phoneSource;
        _httpClient = httpClient ?? CreateDefaultHttpClient();
        _libMpvSpec = libMpvSpec;
        _ffmpegSpec = ffmpegSpec;
        _smokeTestOverride = smokeTestOverride;
    }

    private static HttpClient CreateDefaultHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(10),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            AutomaticDecompression = DecompressionMethods.None
        };
        return new HttpClient(handler)
        {
            Timeout = TimeSpan.FromMinutes(15)
        };
    }

    public string? ResolveLibMpvDllPath()
    {
        if (!string.IsNullOrWhiteSpace(_cachedLibMpvPath) && File.Exists(_cachedLibMpvPath))
        {
            return _cachedLibMpvPath;
        }

        var settings = _settingsStore.LoadAsync().GetAwaiter().GetResult();
        var (resolved, _, _) = FindLibMpvCandidate(settings);
        _cachedLibMpvPath = resolved;
        return resolved;
    }

    public string? ResolveFFmpegExePath()
    {
        if (!string.IsNullOrWhiteSpace(_cachedFFmpegPath) && File.Exists(_cachedFFmpegPath))
        {
            return _cachedFFmpegPath;
        }

        var settings = _settingsStore.LoadAsync().GetAwaiter().GetResult();
        var (resolved, _, _) = FindFFmpegCandidate(settings);
        _cachedFFmpegPath = resolved;
        return resolved;
    }

    public async Task<IReadOnlyList<EngineInfo>> ScanAllAsync(CancellationToken cancellationToken = default)
    {
        var settings = await _settingsStore.LoadAsync(cancellationToken).ConfigureAwait(false);
        Directory.CreateDirectory(ToolsDirectory);

        var libMpvTask = Task.Run(() => ProbeLibMpv(settings), cancellationToken);
        var ffmpegTask = Task.Run(() => ProbeFFmpeg(settings, cancellationToken), cancellationToken);
        var heicTask = Task.FromResult(ProbeHeicDecoder());
        var driverTask = ProbeAppleDriverAsync(cancellationToken);

        await Task.WhenAll(libMpvTask, ffmpegTask, heicTask, driverTask).ConfigureAwait(false);

        return
        [
            libMpvTask.Result,
            ffmpegTask.Result,
            heicTask.Result,
            driverTask.Result
        ];
    }

    public async Task<EngineInfo> InstallEngineAsync(
        EngineKind kind,
        IProgress<EngineInstallProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (kind is not (EngineKind.LibMpv or EngineKind.FFmpeg))
        {
            throw new NotSupportedException($"引擎 {kind} 为系统内置或平台组件，无需一键安装。");
        }

        await _installGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var spec = kind == EngineKind.LibMpv ? _libMpvSpec : _ffmpegSpec;
            var engineDirName = kind == EngineKind.LibMpv ? "libmpv" : "ffmpeg";
            var settings = await _settingsStore.LoadAsync(cancellationToken).ConfigureAwait(false);

            Directory.CreateDirectory(ToolsDirectory);
            var stagingRoot = Path.Combine(ToolsDirectory, ".staging", Guid.NewGuid().ToString("N"));
            var extractDir = Path.Combine(stagingRoot, "extract");
            var readyDir = Path.Combine(stagingRoot, "ready");
            var backupDir = Path.Combine(ToolsDirectory, ".backup", Guid.NewGuid().ToString("N"));
            var targetDir = Path.Combine(ToolsDirectory, engineDirName);

            Directory.CreateDirectory(extractDir);
            Directory.CreateDirectory(readyDir);

            var ext = spec.DownloadUrl.EndsWith(".7z", StringComparison.OrdinalIgnoreCase) ? ".7z" : ".zip";
            var archivePath = Path.Combine(stagingRoot, $"engine{ext}");

            try
            {
                progress?.Report(new EngineInstallProgress(kind, "Downloading", 0.05, $"正在下载 {kind} ({spec.LockedVersion})..."));
                await DownloadArchiveWithProgressAsync(
                    spec.DownloadUrl,
                    settings.DownloadMirrorBaseUrl,
                    archivePath,
                    kind,
                    progress,
                    cancellationToken).ConfigureAwait(false);

                progress?.Report(new EngineInstallProgress(kind, "Verifying", 0.65, "正在校验 SHA-256 签名..."));
                var actualSha = await ComputeSha256HexAsync(archivePath, cancellationToken).ConfigureAwait(false);
                if (!string.Equals(actualSha, spec.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException($"下载包 SHA-256 校验失败（期望 {spec.Sha256[..12]}...，实际 {actualSha[..12]}...），已保留原有引擎版本。");
                }

                progress?.Report(new EngineInstallProgress(kind, "Extracting", 0.78, "正在解压锁定版本二进制..."));
                ExtractArchiveSafely(archivePath, extractDir);

                StageEngineBinaries(kind, extractDir, readyDir);

                progress?.Report(new EngineInstallProgress(kind, "Testing", 0.90, "正在试运行并校验引擎能力..."));
                var stagedBinary = Path.Combine(readyDir, spec.TargetFileName);
                var (smokeOk, mpvErr) = RunSmokeTest(kind, stagedBinary, cancellationToken);

                if (!smokeOk)
                {
                    throw new InvalidOperationException($"新引擎试运行失败，已保留原有版本：{mpvErr}");
                }

                progress?.Report(new EngineInstallProgress(kind, "Swapping", 0.96, "正在原子替换引擎目录..."));
                var movedOld = false;
                try
                {
                    if (Directory.Exists(targetDir))
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(backupDir)!);
                        Directory.Move(targetDir, backupDir);
                        movedOld = true;
                    }

                    Directory.Move(readyDir, targetDir);
                    if (movedOld && Directory.Exists(backupDir))
                    {
                        try { Directory.Delete(backupDir, recursive: true); } catch { /* ignore */ }
                    }
                }
                catch
                {
                    if (movedOld && Directory.Exists(backupDir) && !Directory.Exists(targetDir))
                    {
                        try { Directory.Move(backupDir, targetDir); } catch { /* ignore */ }
                    }
                    throw;
                }

                var updatedSettings = kind == EngineKind.LibMpv
                    ? settings with { CustomLibMpvPath = null }
                    : settings with { CustomFFmpegPath = null };
                await _settingsStore.SaveAsync(updatedSettings, cancellationToken).ConfigureAwait(false);

                _cachedLibMpvPath = null;
                _cachedFFmpegPath = null;

                var all = await ScanAllAsync(cancellationToken).ConfigureAwait(false);
                var result = all.First(e => e.Kind == kind);

                progress?.Report(new EngineInstallProgress(kind, "Completed", 1.0, $"{result.DisplayName} 已安装就绪"));
                EnginesChanged?.Invoke(this, EventArgs.Empty);
                return result;
            }
            finally
            {
                try { if (Directory.Exists(stagingRoot)) Directory.Delete(stagingRoot, recursive: true); } catch { /* ignore */ }
            }
        }
        finally
        {
            _installGate.Release();
        }
    }

    public async Task<EngineInfo> SetCustomPathAsync(
        EngineKind kind,
        string? customPath,
        CancellationToken cancellationToken = default)
    {
        if (kind is not (EngineKind.LibMpv or EngineKind.FFmpeg))
        {
            throw new NotSupportedException($"引擎 {kind} 不支持自定义路径。");
        }

        var clean = string.IsNullOrWhiteSpace(customPath) ? null : customPath.Trim();
        if (clean is not null && !File.Exists(clean))
        {
            throw new FileNotFoundException("指定路径的文件不存在。", clean);
        }

        if (clean is not null)
        {
            var (valid, err) = RunSmokeTest(kind, clean, cancellationToken);
            if (!valid)
            {
                throw new InvalidOperationException($"所选文件无法作为有效 {kind} 引擎运行：{err}");
            }
        }

        var settings = await _settingsStore.LoadAsync(cancellationToken).ConfigureAwait(false);
        var updated = kind == EngineKind.LibMpv
            ? settings with { CustomLibMpvPath = clean }
            : settings with { CustomFFmpegPath = clean };
        await _settingsStore.SaveAsync(updated, cancellationToken).ConfigureAwait(false);

        _cachedLibMpvPath = null;
        _cachedFFmpegPath = null;

        var all = await ScanAllAsync(cancellationToken).ConfigureAwait(false);
        EnginesChanged?.Invoke(this, EventArgs.Empty);
        return all.First(e => e.Kind == kind);
    }

    public async Task<MirrorConnectivityResult> TestMirrorConnectivityAsync(
        string? mirrorPrefix,
        CancellationToken cancellationToken = default)
    {
        var probeUrl = MirrorUrlBuilder.BuildDownloadUrl(
            "https://github.com/BtbN/FFmpeg-Builds/releases/download/autobuild-2026-12-09-12-43/checksums.sha256",
            mirrorPrefix);

        var sw = Stopwatch.StartNew();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(6));

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Head, probeUrl);
            using var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);

            if (resp.StatusCode == HttpStatusCode.MethodNotAllowed)
            {
                using var getReq = new HttpRequestMessage(HttpMethod.Get, probeUrl);
                getReq.Headers.Range = new RangeHeaderValue(0, 0);
                using var getResp = await _httpClient.SendAsync(getReq, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
                sw.Stop();
                var okGet = (int)getResp.StatusCode is >= 200 and < 400;
                return new MirrorConnectivityResult(
                    okGet,
                    (int)sw.ElapsedMilliseconds,
                    (int)getResp.StatusCode,
                    okGet ? $"连通正常 ({sw.ElapsedMilliseconds} ms)" : $"响应异常 HTTP {(int)getResp.StatusCode}");
            }

            sw.Stop();
            var ok = (int)resp.StatusCode is >= 200 and < 400;
            return new MirrorConnectivityResult(
                ok,
                (int)sw.ElapsedMilliseconds,
                (int)resp.StatusCode,
                ok ? $"连通正常 ({sw.ElapsedMilliseconds} ms)" : $"响应异常 HTTP {(int)resp.StatusCode}");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            sw.Stop();
            return new MirrorConnectivityResult(false, (int)sw.ElapsedMilliseconds, null, "连接超时（> 6s）");
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new MirrorConnectivityResult(false, (int)sw.ElapsedMilliseconds, null, $"连接失败：{ex.Message}");
        }
    }

    private EngineInfo ProbeLibMpv(AppSettings settings)
    {
        var (candidate, isCustom, isExternal) = FindLibMpvCandidate(settings);
        if (candidate is null)
        {
            _cachedLibMpvPath = null;
            return new EngineInfo(
                Kind: EngineKind.LibMpv,
                DisplayName: "libmpv 播放引擎",
                Description: "负责实况视频与 HEVC 10-bit / HDR 有声播放，原生支持 QuickTime 旋转自动校正。",
                State: EngineState.NotInstalled,
                InstalledVersion: null,
                LockedVersion: _libMpvSpec.LockedVersion,
                ActivePath: null,
                IsCustomPath: false,
                IsAutoDetectedExternal: false,
                CanOneClickInstall: true,
                CanConfigureCustomPath: true,
                Capabilities: ["HEVC 10-bit", "HDR 色调映射", "QuickTime 自动旋转"],
                StatusMessage: "未安装，点击「一键安装」下载锁定版本，或手动指定 libmpv-2.dll。");
        }

        if (TrySmokeTestWithOverride(EngineKind.LibMpv, candidate, CancellationToken.None, out var version, out var error))
        {
            _cachedLibMpvPath = candidate;
            return new EngineInfo(
                Kind: EngineKind.LibMpv,
                DisplayName: "libmpv 播放引擎",
                Description: "负责实况视频与 HEVC 10-bit / HDR 有声播放，原生支持 QuickTime 旋转自动校正。",
                State: isExternal ? EngineState.ExternalReused : EngineState.Ready,
                InstalledVersion: version,
                LockedVersion: _libMpvSpec.LockedVersion,
                ActivePath: candidate,
                IsCustomPath: isCustom,
                IsAutoDetectedExternal: isExternal,
                CanOneClickInstall: true,
                CanConfigureCustomPath: true,
                Capabilities: ["HEVC 10-bit", "HDR 色调映射", "QuickTime 自动旋转", "无遮挡帧渲染"],
                StatusMessage: isExternal ? "已自动探测并复用本机现有 libmpv 动态库" : "运行正常");
        }

        _cachedLibMpvPath = null;
        return new EngineInfo(
            Kind: EngineKind.LibMpv,
            DisplayName: "libmpv 播放引擎",
            Description: "负责实况视频与 HEVC 10-bit / HDR 有声播放，原生支持 QuickTime 旋转自动校正。",
            State: EngineState.Error,
            InstalledVersion: null,
            LockedVersion: _libMpvSpec.LockedVersion,
            ActivePath: candidate,
            IsCustomPath: isCustom,
            IsAutoDetectedExternal: isExternal,
            CanOneClickInstall: true,
            CanConfigureCustomPath: true,
            Capabilities: ["HEVC 10-bit", "HDR 色调映射"],
            StatusMessage: $"加载失败：{error}");
    }

    private EngineInfo ProbeFFmpeg(AppSettings settings, CancellationToken cancellationToken)
    {
        var (candidate, isCustom, isExternal) = FindFFmpegCandidate(settings);
        if (candidate is null)
        {
            _cachedFFmpegPath = null;
            return new EngineInfo(
                Kind: EngineKind.FFmpeg,
                DisplayName: "FFmpeg 视频封面与探测",
                Description: "用于在系统缩略图缺失或冷盘场景下提取高画质视频封面帧与流探测。",
                State: EngineState.NotInstalled,
                InstalledVersion: null,
                LockedVersion: _ffmpegSpec.LockedVersion,
                ActivePath: null,
                IsCustomPath: false,
                IsAutoDetectedExternal: false,
                CanOneClickInstall: true,
                CanConfigureCustomPath: true,
                Capabilities: ["高清封面截帧", "HDR 色调映射", "HEVC 10-bit"],
                StatusMessage: "未检测到可用 FFmpeg；系统 Shell 缩略图仍可工作，安装后增强兜底能力。");
        }

        if (TrySmokeTestWithOverride(EngineKind.FFmpeg, candidate, cancellationToken, out var version, out var error))
        {
            _cachedFFmpegPath = candidate;
            var caps = new List<string> { "高清封面截帧", "HEVC 10-bit" };
            var siblingProbe = Path.Combine(Path.GetDirectoryName(candidate) ?? string.Empty, "ffprobe.exe");
            if (File.Exists(siblingProbe))
            {
                caps.Add("ffprobe 流探测");
            }

            return new EngineInfo(
                Kind: EngineKind.FFmpeg,
                DisplayName: "FFmpeg 视频封面与探测",
                Description: "用于在系统缩略图缺失或冷盘场景下提取高画质视频封面帧与流探测。",
                State: isExternal ? EngineState.ExternalReused : EngineState.Ready,
                InstalledVersion: version,
                LockedVersion: _ffmpegSpec.LockedVersion,
                ActivePath: candidate,
                IsCustomPath: isCustom,
                IsAutoDetectedExternal: isExternal,
                CanOneClickInstall: true,
                CanConfigureCustomPath: true,
                Capabilities: caps,
                StatusMessage: isExternal ? "已自动探测并复用本机现有 FFmpeg" : "运行正常");
        }

        _cachedFFmpegPath = null;
        return new EngineInfo(
            Kind: EngineKind.FFmpeg,
            DisplayName: "FFmpeg 视频封面与探测",
            Description: "用于在系统缩略图缺失或冷盘场景下提取高画质视频封面帧与流探测。",
            State: EngineState.Error,
            InstalledVersion: null,
            LockedVersion: _ffmpegSpec.LockedVersion,
            ActivePath: candidate,
            IsCustomPath: isCustom,
            IsAutoDetectedExternal: isExternal,
            CanOneClickInstall: true,
            CanConfigureCustomPath: true,
            Capabilities: ["高清封面截帧"],
            StatusMessage: $"试运行失败：{error}");
    }

    private static EngineInfo ProbeHeicDecoder()
    {
        var ver = "libheif / Magick.NET";
        try
        {
            var raw = ImageMagick.MagickNET.Version;
            if (!string.IsNullOrWhiteSpace(raw))
            {
                ver = raw.Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).FirstOrDefault() ?? raw;
            }
        }
        catch
        {
            // keep default string
        }

        return new EngineInfo(
            Kind: EngineKind.HeicDecoder,
            DisplayName: "HEIC / 图像解码器",
            Description: "内置 Magick.NET (libheif) + SkiaSharp 离线解码，叠加 Windows Shell 快速缩略图通道。",
            State: EngineState.Ready,
            InstalledVersion: ver,
            LockedVersion: ver,
            ActivePath: "内置应用组件（无需额外安装）",
            IsCustomPath: false,
            IsAutoDetectedExternal: false,
            CanOneClickInstall: false,
            CanConfigureCustomPath: false,
            Capabilities: ["HEIC/HEIF 离线解码", "EXIF 1–8 全方向校正", "免商店付费扩展"],
            StatusMessage: "内置就绪");
    }

    private async Task<EngineInfo> ProbeAppleDriverAsync(CancellationToken cancellationToken)
    {
        var hasAppleService = HasAppleMobileDeviceSupport();
        DeviceStatus? status = null;
        if (_phoneSource is not null)
        {
            try
            {
                status = await _phoneSource.GetStatusAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                status = null;
            }
        }

        if (status?.State == DeviceConnectionState.DriverMissing && !hasAppleService)
        {
            return new EngineInfo(
                Kind: EngineKind.AppleDeviceDriver,
                DisplayName: "Apple 设备与 USB 驱动",
                Description: "用于通过 Windows WPD / Apple Devices 驱动安全读取 iPhone 原片，并预留阶段 B AFC 高速传输位。",
                State: EngineState.MissingDriver,
                InstalledVersion: null,
                LockedVersion: null,
                ActivePath: "未检测到 Apple Devices / WPD 驱动",
                IsCustomPath: false,
                IsAutoDetectedExternal: false,
                CanOneClickInstall: false,
                CanConfigureCustomPath: false,
                Capabilities: ["WPD 原片读取（当前）", "AFC 高速传输（阶段 B 预留）"],
                StatusMessage: "请从 Microsoft Store 安装「Apple Devices」或确保 WPD 驱动正常。");
        }

        var detail = status switch
        {
            { State: DeviceConnectionState.ConnectedReady } => $"已连接并就绪：{status.FriendlyName ?? "Apple iPhone"}",
            { State: DeviceConnectionState.LockedOrUntrusted } => status.Message,
            _ when hasAppleService => "Apple Mobile Device 驱动已就绪（等待 USB 连接 iPhone）",
            _ => "Windows WPD 驱动可用（安装 Apple Devices 可提升兼容性）"
        };

        return new EngineInfo(
            Kind: EngineKind.AppleDeviceDriver,
            DisplayName: "Apple 设备与 USB 驱动",
            Description: "用于通过 Windows WPD / Apple Devices 驱动安全读取 iPhone 原片，并预留阶段 B AFC 高速传输位。",
            State: EngineState.Ready,
            InstalledVersion: hasAppleService ? "Apple Mobile Device" : "Windows WPD",
            LockedVersion: null,
            ActivePath: hasAppleService ? "系统服务：Apple Mobile Device / WPD" : "系统内建：Windows Portable Devices",
            IsCustomPath: false,
            IsAutoDetectedExternal: false,
            CanOneClickInstall: false,
            CanConfigureCustomPath: false,
            Capabilities: ["WPD 原片读取（当前）", "AFC 高速传输（阶段 B 预留）"],
            StatusMessage: detail);
    }

    private (string? Path, bool IsCustom, bool IsExternal) FindLibMpvCandidate(AppSettings settings)
    {
        if (!string.IsNullOrWhiteSpace(settings.CustomLibMpvPath) && File.Exists(settings.CustomLibMpvPath))
        {
            return (settings.CustomLibMpvPath, true, true);
        }

        var managed = Path.Combine(ToolsDirectory, "libmpv", "libmpv-2.dll");
        if (File.Exists(managed))
        {
            return (managed, false, false);
        }

        var managedAlt = Path.Combine(ToolsDirectory, "libmpv", "mpv-2.dll");
        if (File.Exists(managedAlt))
        {
            return (managedAlt, false, false);
        }

        var candidates = new List<string>
        {
            Path.Combine(AppContext.BaseDirectory, "libmpv-2.dll"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "mpv", "libmpv-2.dll"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "mpv", "libmpv-2.dll")
        };

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                candidates.Add(Path.Combine(dir, "libmpv-2.dll"));
            }
        }

        foreach (var candidate in candidates)
        {
            if (File.Exists(candidate))
            {
                return (candidate, false, true);
            }
        }

        return (null, false, false);
    }

    private (string? Path, bool IsCustom, bool IsExternal) FindFFmpegCandidate(AppSettings settings)
    {
        if (!string.IsNullOrWhiteSpace(settings.CustomFFmpegPath) && File.Exists(settings.CustomFFmpegPath))
        {
            return (settings.CustomFFmpegPath, true, true);
        }

        var managed = Path.Combine(ToolsDirectory, "ffmpeg", "ffmpeg.exe");
        if (File.Exists(managed))
        {
            return (managed, false, false);
        }

        var candidates = new List<string>();

        // Detect existing LivePhotoConvert installations (D:\program\LivePhotoConvert\*\current\tools\ffmpeg\ffmpeg.exe)
        const string lpcRoot = @"D:\program\LivePhotoConvert";
        if (Directory.Exists(lpcRoot))
        {
            try
            {
                candidates.AddRange(Directory.GetFiles(lpcRoot, "ffmpeg.exe", SearchOption.AllDirectories));
            }
            catch
            {
                // ignore unreadable folders
            }
        }

        var localLpc = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LivePhotoConvert", "tools");
        if (Directory.Exists(localLpc))
        {
            try
            {
                candidates.AddRange(Directory.GetFiles(localLpc, "ffmpeg.exe", SearchOption.AllDirectories));
            }
            catch
            {
                // ignore
            }
        }

        candidates.Add(@"C:\ffmpeg\bin\ffmpeg.exe");
        candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "ffmpeg", "bin", "ffmpeg.exe"));

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                candidates.Add(Path.Combine(dir, "ffmpeg.exe"));
            }
        }

        foreach (var candidate in candidates)
        {
            if (File.Exists(candidate))
            {
                return (candidate, false, true);
            }
        }

        return (null, false, false);
    }

    private (bool Ok, string? Error) RunSmokeTest(EngineKind kind, string path, CancellationToken cancellationToken)
    {
        if (_smokeTestOverride is not null)
        {
            return _smokeTestOverride(kind, path);
        }

        var ok = kind == EngineKind.LibMpv
            ? TrySmokeTestLibMpv(path, out _, out var err)
            : TrySmokeTestFFmpeg(path, out _, out err, cancellationToken);
        return (ok, err);
    }

    private bool TrySmokeTestWithOverride(
        EngineKind kind,
        string path,
        CancellationToken cancellationToken,
        out string? version,
        out string? error)
    {
        if (_smokeTestOverride is not null)
        {
            var (ok, err) = _smokeTestOverride(kind, path);
            version = ok ? "test-ver" : null;
            error = err;
            return ok;
        }

        return kind == EngineKind.LibMpv
            ? TrySmokeTestLibMpv(path, out version, out error)
            : TrySmokeTestFFmpeg(path, out version, out error, cancellationToken);
    }

    private static bool TrySmokeTestLibMpv(string dllPath, out string? version, out string? error)
    {
        version = null;
        error = null;
        if (!NativeLibrary.TryLoad(dllPath, out var handle))
        {
            error = "无法加载原生 DLL";
            return false;
        }

        try
        {
            if (!NativeLibrary.TryGetExport(handle, "mpv_client_api_version", out var export))
            {
                error = "缺少 mpv_client_api_version 导出符号";
                return false;
            }

            var fn = Marshal.GetDelegateForFunctionPointer<MpvClientApiVersionDelegate>(export);
            var rawVer = fn();
            var major = rawVer >> 16;
            var minor = rawVer & 0xFFFF;
            version = $"API {major}.{minor}";
            return major >= 1;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
        finally
        {
            NativeLibrary.Free(handle);
        }
    }

    private static bool TrySmokeTestFFmpeg(string exePath, out string? version, out string? error, CancellationToken cancellationToken)
    {
        version = null;
        error = null;
        try
        {
            var psi = new ProcessStartInfo(exePath)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = false,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("-version");

            using var proc = Process.Start(psi);
            if (proc is null)
            {
                error = "无法启动进程";
                return false;
            }

            var output = proc.StandardOutput.ReadToEnd();
            if (!proc.WaitForExit(5000))
            {
                try { proc.Kill(entireProcessTree: true); } catch { /* ignore */ }
                error = "检测超时";
                return false;
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (proc.ExitCode != 0 || string.IsNullOrWhiteSpace(output))
            {
                error = $"退出码 {proc.ExitCode}";
                return false;
            }

            var firstLine = output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;
            var parts = firstLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            version = parts.Length >= 3 ? parts[2] : firstLine;
            return firstLine.Contains("ffmpeg", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            error = ex.Message;
            return false;
        }
    }

    private static bool HasAppleMobileDeviceSupport()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\Apple Mobile Device Service")
                ?? Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\usbaapl64");
            return key is not null;
        }
        catch
        {
            return false;
        }
    }

    private async Task DownloadArchiveWithProgressAsync(
        string originalUrl,
        string? configuredMirrorPrefix,
        string destinationPath,
        EngineKind kind,
        IProgress<EngineInstallProgress>? progress,
        CancellationToken cancellationToken)
    {
        var candidates = MirrorUrlBuilder.BuildCandidateDownloadUrls(originalUrl, configuredMirrorPrefix);
        var buffer = new byte[65536];
        long downloaded = 0;
        long? expectedTotalBytes = null;
        Exception? lastError = null;
        var nodeErrors = new List<string>();

        await using var output = new FileStream(destinationPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None, 65536, useAsync: true);

        for (var urlIdx = 0; urlIdx < candidates.Count; urlIdx++)
        {
            var candidateUrl = candidates[urlIdx];
            var candidateHost = Uri.TryCreate(candidateUrl, UriKind.Absolute, out var parsedUri)
                ? parsedUri.Host
                : candidateUrl;

            if (urlIdx > 0)
            {
                progress?.Report(new EngineInstallProgress(
                    kind,
                    "Downloading",
                    expectedTotalBytes is > 0 ? 0.05 + 0.58 * Math.Clamp((double)downloaded / expectedTotalBytes.Value, 0, 1) : 0.10,
                    $"当前节点不稳定，自动切换备用节点 ({candidateHost}) 继续下载 {kind}..."));
            }

            const int maxResumesAfterData = 5;
            var attempt = 0;
            while (true)
            {
                attempt++;
                cancellationToken.ThrowIfCancellationRequested();

                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Get, candidateUrl);
                    req.Headers.UserAgent.ParseAdd("AppleLive/1.0");
                    if (downloaded > 0)
                    {
                        req.Headers.Range = new RangeHeaderValue(downloaded, null);
                    }

                    using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    headerCts.CancelAfter(downloaded > 0 ? TimeSpan.FromSeconds(20) : TimeSpan.FromSeconds(10));

                    using var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, headerCts.Token)
                        .ConfigureAwait(false);

                    if (resp.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
                    {
                        if (expectedTotalBytes is > 0 && downloaded >= expectedTotalBytes.Value)
                        {
                            await output.FlushAsync(cancellationToken).ConfigureAwait(false);
                            return;
                        }

                        output.SetLength(0);
                        output.Position = 0;
                        downloaded = 0;
                        expectedTotalBytes = null;
                        continue;
                    }

                    if (!resp.IsSuccessStatusCode)
                    {
                        throw new HttpRequestException($"HTTP {(int)resp.StatusCode} ({resp.ReasonPhrase})", null, resp.StatusCode);
                    }

                    if (resp.StatusCode == HttpStatusCode.PartialContent && downloaded > 0)
                    {
                        expectedTotalBytes ??= resp.Content.Headers.ContentRange?.Length
                            ?? (resp.Content.Headers.ContentLength is { } rem ? downloaded + rem : null);
                        output.Position = downloaded;
                    }
                    else
                    {
                        output.SetLength(0);
                        output.Position = 0;
                        downloaded = 0;
                        expectedTotalBytes = resp.Content.Headers.ContentLength;
                    }

                    await using var input = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                    var lastReportTick = Environment.TickCount64;

                    while (true)
                    {
                        using var chunkCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                        chunkCts.CancelAfter(TimeSpan.FromSeconds(25));

                        var read = await input.ReadAsync(buffer, chunkCts.Token).ConfigureAwait(false);
                        if (read == 0) break;

                        await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                        downloaded += read;

                        var now = Environment.TickCount64;
                        if (now - lastReportTick >= 120)
                        {
                            lastReportTick = now;
                            var ratio = expectedTotalBytes is > 0
                                ? 0.05 + 0.58 * Math.Clamp((double)downloaded / expectedTotalBytes.Value, 0, 1)
                                : 0.30;
                            var mb = downloaded / (1024.0 * 1024.0);
                            var msg = expectedTotalBytes is > 0
                                ? $"正在下载 {kind}：{mb:F1} / {expectedTotalBytes.Value / (1024.0 * 1024.0):F1} MB"
                                : $"正在下载 {kind}：{mb:F1} MB";
                            progress?.Report(new EngineInstallProgress(kind, "Downloading", ratio, msg));
                        }
                    }

                    await output.FlushAsync(cancellationToken).ConfigureAwait(false);

                    if (expectedTotalBytes is > 0 && downloaded < expectedTotalBytes.Value)
                    {
                        throw new IOException($"连接提前中断（已接收 {downloaded}/{expectedTotalBytes.Value} 字节）");
                    }

                    if (downloaded == 0)
                    {
                        throw new IOException("服务器返回空响应体");
                    }

                    return;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
                {
                    await output.FlushAsync(cancellationToken).ConfigureAwait(false);
                    lastError = ex;
                    var errSummary = ex is OperationCanceledException ? "连接或读取超时" : ex.Message;

                    if (downloaded == 0)
                    {
                        var hasFallback = urlIdx < candidates.Count - 1;
                        if (!hasFallback && attempt < 2)
                        {
                            await Task.Delay(400, cancellationToken).ConfigureAwait(false);
                            continue;
                        }

                        nodeErrors.Add($"{candidateHost}: {errSummary}");
                        break;
                    }

                    if (attempt < maxResumesAfterData)
                    {
                        var mb = downloaded / (1024.0 * 1024.0);
                        progress?.Report(new EngineInstallProgress(
                            kind,
                            "Downloading",
                            expectedTotalBytes is > 0 ? 0.05 + 0.58 * Math.Clamp((double)downloaded / expectedTotalBytes.Value, 0, 1) : 0.25,
                            $"连接中断，正在从 {mb:F1} MB 断点续传（第 {attempt}/{maxResumesAfterData} 次重试）..."));
                        await Task.Delay(400 * attempt, cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    nodeErrors.Add($"{candidateHost}: {errSummary}");
                    break;
                }
            }
        }

        throw new HttpRequestException(
            $"已尝试 {candidates.Count} 个下载节点均失败：{string.Join("；", nodeErrors)}",
            lastError);
    }

    private static async Task<string> ComputeSha256HexAsync(string path, CancellationToken cancellationToken)
    {
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
        var hash = await SHA256.HashDataAsync(fs, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexStringLower(hash);
    }

    private static void ExtractArchiveSafely(string archivePath, string extractDir)
    {
        var fullRoot = Path.GetFullPath(extractDir) + Path.DirectorySeparatorChar;
        if (archivePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            using var zip = ZipFile.OpenRead(archivePath);
            foreach (var entry in zip.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name)) continue;
                var dest = Path.GetFullPath(Path.Combine(extractDir, entry.FullName));
                if (!dest.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException($"检测到不安全的压缩包路径：{entry.FullName}");
                }
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                entry.ExtractToFile(dest, overwrite: true);
            }
        }
        else
        {
            using var archive = ArchiveFactory.OpenArchive(archivePath);
            using var reader = archive.ExtractAllEntries();
            while (reader.MoveToNextEntry())
            {
                var entry = reader.Entry;
                if (entry.IsDirectory || string.IsNullOrWhiteSpace(entry.Key)) continue;
                var normalized = entry.Key.Replace('\\', '/').TrimStart('/');
                var dest = Path.GetFullPath(Path.Combine(extractDir, normalized));
                if (!dest.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException($"检测到不安全的压缩包路径：{entry.Key}");
                }
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                reader.WriteEntryToFile(dest, new ExtractionOptions { ExtractFullPath = false, Overwrite = true });
            }
        }
    }

    private static void StageEngineBinaries(EngineKind kind, string extractDir, string readyDir)
    {
        if (kind == EngineKind.LibMpv)
        {
            var dll = Directory.GetFiles(extractDir, "libmpv-2.dll", SearchOption.AllDirectories).FirstOrDefault()
                ?? Directory.GetFiles(extractDir, "mpv-2.dll", SearchOption.AllDirectories).FirstOrDefault()
                ?? throw new FileNotFoundException("压缩包内未找到 libmpv-2.dll。");

            var srcDir = Path.GetDirectoryName(dll)!;
            foreach (var siblingDll in Directory.GetFiles(srcDir, "*.dll"))
            {
                var name = Path.GetFileName(siblingDll);
                File.Copy(siblingDll, Path.Combine(readyDir, name), overwrite: true);
            }

            if (!string.Equals(Path.GetFileName(dll), "libmpv-2.dll", StringComparison.OrdinalIgnoreCase))
            {
                File.Copy(dll, Path.Combine(readyDir, "libmpv-2.dll"), overwrite: true);
            }
        }
        else
        {
            var exe = Directory.GetFiles(extractDir, "ffmpeg.exe", SearchOption.AllDirectories).FirstOrDefault()
                ?? throw new FileNotFoundException("压缩包内未找到 ffmpeg.exe。");

            var srcDir = Path.GetDirectoryName(exe)!;
            File.Copy(exe, Path.Combine(readyDir, "ffmpeg.exe"), overwrite: true);

            var ffprobe = Path.Combine(srcDir, "ffprobe.exe");
            if (File.Exists(ffprobe))
            {
                File.Copy(ffprobe, Path.Combine(readyDir, "ffprobe.exe"), overwrite: true);
            }

            foreach (var siblingDll in Directory.GetFiles(srcDir, "*.dll"))
            {
                File.Copy(siblingDll, Path.Combine(readyDir, Path.GetFileName(siblingDll)), overwrite: true);
            }
        }
    }
}
