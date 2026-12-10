using System.Collections.ObjectModel;
using AppleLive.Core.Abstractions;
using AppleLive.Core.Domain;
using AppleLive.Core.Models;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AppleLive.Presentation.ViewModels;

public sealed partial class LightboxViewModel : ObservableObject
{
    private readonly ILibraryStore _store;
    private readonly IThumbnailService _thumbnailService;
    private readonly IClock _clock;
    private readonly IImageMetadataReader? _metadataReader;

    private LibraryRecord? _library;
    private IReadOnlyList<AssetSummary> _filteredSequence = Array.Empty<AssetSummary>();
    private CancellationTokenSource? _loadCts;

    public event EventHandler? PlaybackStopRequested;
    public event EventHandler<AssetId?>? ClosedAndRestoreFocusRequested;
    public event EventHandler? NavigateToEnginesRequested;

    public ObservableCollection<AssetTileViewModel> FilmstripItems { get; } = [];

    [ObservableProperty]
    private bool _isOpen;

    [ObservableProperty]
    private int _currentIndex = -1;

    [ObservableProperty]
    private AssetSummary? _currentSummary;

    [ObservableProperty]
    private AssetDetail? _currentDetail;

    [ObservableProperty]
    private string _captionText = string.Empty;

    [ObservableProperty]
    private string _fileNamesDisplay = string.Empty;

    [ObservableProperty]
    private string _captureDateDisplay = string.Empty;

    [ObservableProperty]
    private string _kindDisplay = string.Empty;

    [ObservableProperty]
    private string _pairingDisplay = string.Empty;

    [ObservableProperty]
    private bool _isHdr;

    [ObservableProperty]
    private string _hdrBadgeText = "HDR";

    [ObservableProperty]
    private string _quickInfoSummary = string.Empty;

    [ObservableProperty]
    private string? _quickExposureSummary;

    [ObservableProperty]
    private string _resolutionDisplay = "-";

    [ObservableProperty]
    private string _fileSizeDisplay = "-";

    [ObservableProperty]
    private string _formatAndHdrDisplay = "-";

    [ObservableProperty]
    private string _cameraModelDisplay = "未知设备";

    [ObservableProperty]
    private string? _lensDisplay;

    [ObservableProperty]
    private string _exposureDisplay = "-";

    [ObservableProperty]
    private string? _durationDisplay;

    [ObservableProperty]
    private string? _primaryFullPath;

    [ObservableProperty]
    private bool _isDetailsOpen;

    [ObservableProperty]
    private ImageDecodeResult? _decodedImage;

    [ObservableProperty]
    private string? _imageDecodeError;

    [ObservableProperty]
    private bool _isVideoOrLive;

    [ObservableProperty]
    private Uri? _playbackMediaUri;

    [ObservableProperty]
    private double _videoRotationDegrees;

    [ObservableProperty]
    private double _videoScaleX = 1.0;

    [ObservableProperty]
    private bool _isPlaying;

    [ObservableProperty]
    private bool _isMuted;

    [ObservableProperty]
    private double _volume = 0.8;

    [ObservableProperty]
    private string? _playbackError;

    [ObservableProperty]
    private bool _isEngineMissingPromptVisible;

    [ObservableProperty]
    private bool _hasPrevious;

    [ObservableProperty]
    private bool _hasNext;

    public LightboxViewModel(
        ILibraryStore store,
        IThumbnailService thumbnailService,
        IClock clock,
        IImageMetadataReader? metadataReader = null)
    {
        _store = store;
        _thumbnailService = thumbnailService;
        _clock = clock;
        _metadataReader = metadataReader;
    }

    public async Task OpenAsync(
        LibraryRecord library,
        IReadOnlyList<AssetSummary> filteredSequence,
        int selectedIndex,
        CancellationToken cancellationToken = default)
    {
        _library = library;
        _filteredSequence = filteredSequence;
        IsDetailsOpen = false;
        IsOpen = true;
        await NavigateToIndexAsync(selectedIndex, cancellationToken);
    }

    [RelayCommand]
    public async Task PreviousAsync()
    {
        if (HasPrevious)
        {
            await NavigateToIndexAsync(CurrentIndex - 1);
        }
    }

    [RelayCommand]
    public async Task NextAsync()
    {
        if (HasNext)
        {
            await NavigateToIndexAsync(CurrentIndex + 1);
        }
    }

    [RelayCommand]
    public async Task SelectFilmstripAsync(AssetTileViewModel? tile)
    {
        if (tile is null) return;
        for (var i = 0; i < _filteredSequence.Count; i++)
        {
            if (_filteredSequence[i].Id == tile.Id)
            {
                await NavigateToIndexAsync(i);
                break;
            }
        }
    }

    [RelayCommand]
    public void ToggleDetails() => IsDetailsOpen = !IsDetailsOpen;

    [RelayCommand]
    public void ToggleMute() => IsMuted = !IsMuted;

    [RelayCommand]
    public void TogglePlay()
    {
        if (!IsVideoOrLive || PlaybackMediaUri is null) return;
        IsPlaying = !IsPlaying;
    }

    [RelayCommand]
    public void GoToEngines()
    {
        Close();
        NavigateToEnginesRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    public void Close()
    {
        StopPlaybackImmediately();
        _loadCts?.Cancel();
        var restoreId = CurrentSummary?.Id;
        IsOpen = false;
        DecodedImage = null;
        VideoRotationDegrees = 0;
        VideoScaleX = 1.0;
        IsEngineMissingPromptVisible = false;
        IsHdr = false;
        QuickInfoSummary = string.Empty;
        QuickExposureSummary = null;
        PrimaryFullPath = null;
        CurrentDetail = null;
        ClosedAndRestoreFocusRequested?.Invoke(this, restoreId);
    }

    public void ReportMissingPlaybackEngine()
    {
        IsPlaying = false;
        IsEngineMissingPromptVisible = true;
        PlaybackError = "尚未安装 libmpv 播放引擎，请前往「依赖引擎」一键安装后即可播放实况原声与视频。";
    }

    public void ReportPlaybackFailure(string message)
    {
        IsPlaying = false;
        PlaybackError = $"视频/实况音画播放失败（仍可查看静态封面）：{message}";
    }

    public void StopPlaybackImmediately()
    {
        IsPlaying = false;
        PlaybackStopRequested?.Invoke(this, EventArgs.Empty);
        PlaybackMediaUri = null;
    }

    public async Task NavigateToIndexAsync(int index, CancellationToken externalCancellation = default)
    {
        if (_library is null || index < 0 || index >= _filteredSequence.Count)
        {
            return;
        }

        // Always halt any active playback before switching asset (FR-010)
        StopPlaybackImmediately();

        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = CancellationTokenSource.CreateLinkedTokenSource(externalCancellation);
        var ct = _loadCts.Token;

        CurrentIndex = index;
        var summary = _filteredSequence[index];
        CurrentSummary = summary;
        HasPrevious = index > 0;
        HasNext = index < _filteredSequence.Count - 1;
        PlaybackError = null;
        IsEngineMissingPromptVisible = false;
        ImageDecodeError = null;
        DecodedImage = null;
        VideoRotationDegrees = 0;
        VideoScaleX = 1.0;
        IsHdr = false;
        HdrBadgeText = "HDR";
        QuickInfoSummary = string.Empty;
        QuickExposureSummary = null;
        ResolutionDisplay = "-";
        FileSizeDisplay = "-";
        FormatAndHdrDisplay = "-";
        CameraModelDisplay = "未知设备";
        LensDisplay = null;
        ExposureDisplay = "-";
        DurationDisplay = null;
        PrimaryFullPath = null;

        KindDisplay = summary.Kind switch
        {
            AssetKind.LivePhoto => "实况照片",
            AssetKind.Video => "视频",
            AssetKind.Unpaired => "待核对媒体",
            _ => "普通照片"
        };

        PairingDisplay = summary.PairingConfidence switch
        {
            PairingConfidence.AppleContentIdentifier => "Apple Content Identifier 精确配对",
            PairingConfidence.FilenameAndTimestamp => "文件名主干与拍摄时间配对",
            PairingConfidence.UnpairedMissingPartner => "缺少配对文件，仅保留原文件",
            PairingConfidence.AmbiguousMultipleCandidates => "发现多个候选视频，已保守分离展示",
            _ => "单文件素材"
        };

        CaptureDateDisplay = CaptureTimeResolver.FormatLocalDisplayTime(
            summary.CaptureSortTimeUtc,
            summary.CaptureOffsetMinutes,
            _clock.LocalTimeZone);
        CaptionText = $"{summary.PrimaryFileName} · {CaptureDateDisplay}";

        RebuildFilmstripWindow(index);

        var detail = await _store.GetAssetDetailAsync(_library.Id, summary.Id, ct);
        if (ct.IsCancellationRequested) return;
        CurrentDetail = detail;

        if (detail is not null)
        {
            FileNamesDisplay = string.Join(" + ", detail.Files.Select(f => f.FileName));
            var photoOrPrimary = detail.Files.FirstOrDefault(f => f.Role == FileRole.Photo) ?? detail.Files.FirstOrDefault();
            var videoFile = detail.Files.FirstOrDefault(f => f.Role is FileRole.PairedVideo or FileRole.Video);
            var pairedVideoFile = detail.Files.FirstOrDefault(f => f.Role == FileRole.PairedVideo);

            IsVideoOrLive = videoFile is not null;
            if (videoFile is not null)
            {
                var videoAbs = Path.Combine(detail.LibraryRootPath, videoFile.RelativePath);
                if (File.Exists(videoAbs))
                {
                    var transform = await Task.Run(() => QuickTimeTransformReader.TryReadFromFile(videoAbs), ct);
                    if (ct.IsCancellationRequested) return;
                    VideoRotationDegrees = transform.RotationDegrees;
                    VideoScaleX = transform.ScaleX;
                    PlaybackMediaUri = new Uri(videoAbs, UriKind.Absolute);
                }
                else
                {
                    PlaybackError = "视频文件不存在或外置硬盘当前离线";
                }
            }
            else
            {
                PlaybackMediaUri = null;
            }

            MediaBasicInfo? basicInfo = null;
            if (photoOrPrimary is not null)
            {
                var primaryAbs = Path.Combine(detail.LibraryRootPath, photoOrPrimary.RelativePath);
                PrimaryFullPath = primaryAbs;
                var primarySniffed = MediaTypeSniffer.Sniff(photoOrPrimary.FileName, ReadOnlySpan<byte>.Empty);
                var pairedSize = pairedVideoFile?.SizeBytes;

                if (_metadataReader is not null)
                {
                    basicInfo = await _metadataReader.ReadBasicInfoAsync(
                        primaryAbs,
                        primarySniffed,
                        photoOrPrimary.SizeBytes,
                        pairedSize,
                        detail.Asset.DurationSeconds,
                        photoOrPrimary.RelativePath,
                        ct);
                }
                else
                {
                    var badge = await Task.Run(() => MediaBadgeInspector.TryInspectFile(primaryAbs), ct);
                    basicInfo = new MediaBasicInfo(
                        null, null, null, null, null, null,
                        detail.Asset.Width, detail.Asset.Height,
                        badge.IsHdr, badge.HdrBadgeLabel, badge.HdrDetailDescription,
                        photoOrPrimary.MimeOrFormat ?? primarySniffed.FormatName,
                        photoOrPrimary.SizeBytes,
                        pairedSize,
                        detail.Asset.DurationSeconds,
                        photoOrPrimary.RelativePath);
                }

                if (ct.IsCancellationRequested) return;
                ApplyBasicInfo(basicInfo, decodedWidth: null, decodedHeight: null);
            }

            if (photoOrPrimary is not null && photoOrPrimary.Role is FileRole.Photo or FileRole.Video or FileRole.PairedVideo)
            {
                var imgAbs = Path.Combine(detail.LibraryRootPath, photoOrPrimary.RelativePath);
                var sniffed = MediaTypeSniffer.Sniff(photoOrPrimary.FileName, ReadOnlySpan<byte>.Empty);
                var maxWidth = photoOrPrimary.Role == FileRole.Photo ? 3840 : 1920;
                var decoded = await _thumbnailService.DecodeFullImageAsync(imgAbs, sniffed, maxWidth, ct);
                if (!ct.IsCancellationRequested)
                {
                    DecodedImage = decoded;
                    ImageDecodeError = decoded.IsSuccess ? null : decoded.ErrorMessage;
                    if (basicInfo is not null && decoded.IsSuccess &&
                        (basicInfo.PixelWidth is null or <= 0 || basicInfo.PixelHeight is null or <= 0))
                    {
                        ApplyBasicInfo(basicInfo, decoded.Width, decoded.Height);
                    }
                }
            }
        }
    }

    private void ApplyBasicInfo(MediaBasicInfo info, int? decodedWidth, int? decodedHeight)
    {
        var w = info.PixelWidth is > 0 ? info.PixelWidth : decodedWidth;
        var h = info.PixelHeight is > 0 ? info.PixelHeight : decodedHeight;

        IsHdr = info.IsHdr;
        HdrBadgeText = info.HdrBadgeLabel ?? "HDR";

        ResolutionDisplay = (w is > 0 && h is > 0)
            ? $"{w} × {h}（{w.Value * h.Value / 1_000_000.0:F1} MP）"
            : "未知分辨率";

        var primarySize = FormatBytes(info.PrimarySizeBytes);
        FileSizeDisplay = info.PairedVideoSizeBytes is { } pv && pv > 0
            ? $"{primarySize} + 实况视频 {FormatBytes(pv)}"
            : primarySize;

        var fmt = string.IsNullOrWhiteSpace(info.FileFormat) ? "未知" : info.FileFormat!;
        FormatAndHdrDisplay = !string.IsNullOrWhiteSpace(info.HdrDetailDescription)
            ? $"{fmt} · {info.HdrDetailDescription}"
            : fmt;

        CameraModelDisplay = string.IsNullOrWhiteSpace(info.CameraDisplay) ? "未知设备" : info.CameraDisplay!;
        LensDisplay = info.LensModel;

        var exposureParts = new[]
        {
            info.FocalLengthDisplay,
            info.ApertureDisplay,
            info.ShutterSpeedDisplay,
            info.IsoDisplay
        }.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!).ToList();

        ExposureDisplay = exposureParts.Count > 0 ? string.Join(" · ", exposureParts) : "-";
        DurationDisplay = info.DurationSeconds is { } d && d > 0 ? $"{d:F1} 秒" : null;

        var topParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(info.CameraDisplay)) topParts.Add(info.CameraDisplay);
        if (w is > 0 && h is > 0) topParts.Add($"{w} × {h}");
        topParts.Add(fmt);
        topParts.Add(FileSizeDisplay);
        if (DurationDisplay is not null) topParts.Add(DurationDisplay);
        QuickInfoSummary = string.Join(" · ", topParts);

        var subParts = new List<string>(exposureParts);
        if (!string.IsNullOrWhiteSpace(info.HdrDetailDescription))
        {
            subParts.Add(info.HdrDetailDescription!);
        }
        QuickExposureSummary = subParts.Count > 0 ? string.Join(" · ", subParts) : null;
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):F2} MB";
        return $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB";
    }

    private void RebuildFilmstripWindow(int centerIndex)
    {
        FilmstripItems.Clear();
        var start = Math.Max(0, centerIndex - 6);
        var end = Math.Min(_filteredSequence.Count - 1, centerIndex + 6);
        for (var i = start; i <= end; i++)
        {
            FilmstripItems.Add(new AssetTileViewModel(_filteredSequence[i], isSelected: i == centerIndex));
        }
    }
}
