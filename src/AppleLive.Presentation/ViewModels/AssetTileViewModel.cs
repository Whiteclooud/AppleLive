using AppleLive.Core.Abstractions;
using AppleLive.Core.Domain;
using AppleLive.Core.Models;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AppleLive.Presentation.ViewModels;

public sealed partial class AssetTileViewModel : ObservableObject
{
    public AssetSummary Summary { get; }

    [ObservableProperty]
    private string? _thumbnailPath;

    [ObservableProperty]
    private bool _isSelected;

    [ObservableProperty]
    private bool _hasDecodeIssue;

    [ObservableProperty]
    private string? _decodeIssueMessage;

    [ObservableProperty]
    private bool _isHdr;

    [ObservableProperty]
    private string _hdrBadgeText = "HDR";

    [ObservableProperty]
    private bool _isHoverPlaying;

    private int _thumbRequested;

    public AssetTileViewModel(AssetSummary summary, bool isSelected = false)
    {
        Summary = summary;
        _isSelected = isSelected;
        _hasDecodeIssue = summary.DecodeStatus != DecodeFailureKind.None;
    }

    public AssetId Id => Summary.Id;
    public string FileName => Summary.PrimaryFileName;
    public bool HasBadge => Summary.Kind is AssetKind.LivePhoto or AssetKind.Video or AssetKind.Unpaired;

    public string BadgeText => Summary.Kind switch
    {
        AssetKind.LivePhoto => "实况",
        AssetKind.Video => FormatDuration(Summary.DurationSeconds),
        AssetKind.Unpaired => "待核对",
        _ => string.Empty
    };

    public string KindLabel => Summary.Kind switch
    {
        AssetKind.LivePhoto => "实况照片",
        AssetKind.Video => "视频",
        AssetKind.Unpaired => "待核对媒体",
        _ => "普通照片"
    };

    public async Task EnsureThumbnailLoadedAsync(
        IThumbnailService thumbnailService,
        LibraryRecord library,
        bool isLibraryOnline,
        CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _thumbRequested, 1) == 1)
        {
            return;
        }

        if (!isLibraryOnline && ThumbnailPath is not null)
        {
            return;
        }

        var fullPath = Path.Combine(library.RootPath, Summary.PrimaryRelativePath);
        var sniffed = MediaTypeSniffer.Sniff(Summary.PrimaryFileName, ReadOnlySpan<byte>.Empty);
        var result = await thumbnailService.GetOrCreateThumbnailAsync(
            library.Id,
            fullPath,
            Summary.PrimaryRelativePath,
            Summary.PrimaryFileSizeBytes,
            Summary.PrimaryModifiedUtc,
            sniffed,
            360,
            cancellationToken).ConfigureAwait(false);

        if (result.IsSuccess && !string.IsNullOrEmpty(result.CachedImagePath))
        {
            ThumbnailPath = result.CachedImagePath;
            HasDecodeIssue = false;
            DecodeIssueMessage = null;
        }
        else if (result.FailureKind != DecodeFailureKind.None)
        {
            HasDecodeIssue = true;
            DecodeIssueMessage = result.ErrorMessage;
        }

        if (isLibraryOnline && File.Exists(fullPath))
        {
            var badge = await Task.Run(() => MediaBadgeInspector.TryInspectFile(fullPath), cancellationToken)
                .ConfigureAwait(false);
            if (badge.IsHdr)
            {
                IsHdr = true;
                HdrBadgeText = badge.HdrBadgeLabel ?? "HDR";
            }
        }
    }

    public static string FormatDuration(double? seconds)
    {
        if (seconds is not { } s || s <= 0) return "视频";
        var ts = TimeSpan.FromSeconds(s);
        return ts.TotalHours >= 1
            ? $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}"
            : $"{ts.Minutes}:{ts.Seconds:D2}";
    }
}
