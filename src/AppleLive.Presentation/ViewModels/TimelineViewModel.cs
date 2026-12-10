using System.Collections.ObjectModel;
using AppleLive.Core.Abstractions;
using AppleLive.Core.Domain;
using AppleLive.Core.Models;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AppleLive.Presentation.ViewModels;

public abstract class TimelineRowViewModel;

public sealed class TimelineDateHeaderRow(string dateLabel, int itemCount) : TimelineRowViewModel
{
    public string DateLabel { get; } = dateLabel;
    public int ItemCount { get; } = itemCount;
}

public sealed class TimelineAssetChunkRow(IReadOnlyList<AssetTileViewModel> tiles) : TimelineRowViewModel
{
    public IReadOnlyList<AssetTileViewModel> Tiles { get; } = tiles;
}

public sealed partial class TimelineViewModel : ObservableObject
{
    private const int DefaultPageSize = 150;
    public const int DefaultColumnsPerRow = 5;

    private readonly ILibraryStore _store;
    private readonly IClock _clock;

    private LibraryRecord? _library;
    private MediaKindFilter _filter = MediaKindFilter.All;
    private string? _folderFilter;
    private DateTimeOffset? _cursorTime;
    private AssetId? _cursorId;
    private bool _hasMore = true;
    private bool _isLoading;
    private DateOnly? _lastHeaderDate;
    private readonly List<AssetTileViewModel> _bufferForLastDate = [];
    private readonly List<AssetSummary> _loadedAssets = [];
    private readonly HashSet<AssetId> _selectedIds = [];

    public ObservableCollection<TimelineRowViewModel> Rows { get; } = [];

    [ObservableProperty]
    private int _loadedCount;

    [ObservableProperty]
    private int _selectedCount;

    [ObservableProperty]
    private AssetId? _focusedAssetId;

    [ObservableProperty]
    private bool _isEmpty;

    public IReadOnlyList<AssetSummary> LoadedAssets => _loadedAssets;
    public IReadOnlyCollection<AssetId> SelectedAssetIds => _selectedIds;
    public bool HasMore => _hasMore;

    public TimelineViewModel(ILibraryStore store, IClock clock)
    {
        _store = store;
        _clock = clock;
    }

    public async Task ReloadAsync(
        LibraryRecord library,
        MediaKindFilter filter,
        string? folderRelativePath = null,
        CancellationToken cancellationToken = default)
    {
        _library = library;
        _filter = filter;
        _folderFilter = folderRelativePath;
        _cursorTime = null;
        _cursorId = null;
        _hasMore = true;
        _lastHeaderDate = null;
        _bufferForLastDate.Clear();
        _loadedAssets.Clear();
        Rows.Clear();
        LoadedCount = 0;

        await LoadNextPageAsync(cancellationToken);
        IsEmpty = _loadedAssets.Count == 0;
    }

    public async Task LoadNextPageAsync(CancellationToken cancellationToken = default)
    {
        if (_library is null || !_hasMore || _isLoading)
        {
            return;
        }

        _isLoading = true;
        try
        {
            var page = await _store.QueryAsync(
                new AssetQuery(
                    _library.Id,
                    _filter,
                    _folderFilter,
                    CursorCaptureSortTimeUtc: _cursorTime,
                    CursorAssetId: _cursorId,
                    PageSize: DefaultPageSize),
                cancellationToken);

            _hasMore = page.HasMore;
            _cursorTime = page.NextCursorCaptureSortTimeUtc;
            _cursorId = page.NextCursorAssetId;

            if (page.Items.Count > 0)
            {
                AppendAssetsToRows(page.Items);
                _loadedAssets.AddRange(page.Items);
                LoadedCount = _loadedAssets.Count;
                IsEmpty = false;
            }
        }
        finally
        {
            _isLoading = false;
        }
    }

    public void ToggleSelection(AssetTileViewModel tile)
    {
        if (_selectedIds.Contains(tile.Id))
        {
            _selectedIds.Remove(tile.Id);
            tile.IsSelected = false;
        }
        else
        {
            _selectedIds.Add(tile.Id);
            tile.IsSelected = true;
        }

        SelectedCount = _selectedIds.Count;
    }

    public void ClearSelection()
    {
        _selectedIds.Clear();
        SelectedCount = 0;
        foreach (var row in Rows.OfType<TimelineAssetChunkRow>())
        {
            foreach (var tile in row.Tiles)
            {
                tile.IsSelected = false;
            }
        }
    }

    public int IndexOfAsset(AssetId id)
    {
        for (var i = 0; i < _loadedAssets.Count; i++)
        {
            if (_loadedAssets[i].Id == id) return i;
        }
        return -1;
    }

    public TimelineRowViewModel? FindRowContainingAsset(AssetId id)
    {
        foreach (var row in Rows)
        {
            if (row is TimelineAssetChunkRow chunk && chunk.Tiles.Any(t => t.Id == id))
            {
                return chunk;
            }
        }
        return null;
    }

    private void AppendAssetsToRows(IReadOnlyList<AssetSummary> newItems)
    {
        // Group chronologically by local capture date
        foreach (var item in newItems)
        {
            var localDt = TimeZoneInfo.ConvertTime(item.CaptureSortTimeUtc, _clock.LocalTimeZone);
            var localDate = DateOnly.FromDateTime(localDt.DateTime);
            var tile = new AssetTileViewModel(item, _selectedIds.Contains(item.Id));

            if (_lastHeaderDate is null || _lastHeaderDate != localDate)
            {
                FlushTrailingPartialRow();
                _lastHeaderDate = localDate;
                var label = FormatDateHeader(localDate, item.CaptureTimeSource);
                Rows.Add(new TimelineDateHeaderRow(label, 0));
            }
            else
            {
                // If last row was a partial chunk for the same date, replace it with a fuller chunk
                if (Rows.Count > 0 && Rows[^1] is TimelineAssetChunkRow lastChunk &&
                    lastChunk.Tiles.Count < DefaultColumnsPerRow &&
                    _bufferForLastDate.Count == 0)
                {
                    Rows.RemoveAt(Rows.Count - 1);
                    _bufferForLastDate.AddRange(lastChunk.Tiles);
                }
            }

            _bufferForLastDate.Add(tile);
            if (_bufferForLastDate.Count == DefaultColumnsPerRow)
            {
                Rows.Add(new TimelineAssetChunkRow(_bufferForLastDate.ToArray()));
                _bufferForLastDate.Clear();
            }
        }

        FlushTrailingPartialRow();
    }

    private void FlushTrailingPartialRow()
    {
        if (_bufferForLastDate.Count > 0)
        {
            Rows.Add(new TimelineAssetChunkRow(_bufferForLastDate.ToArray()));
            _bufferForLastDate.Clear();
        }
    }

    private string FormatDateHeader(DateOnly date, CaptureTimeSource source)
    {
        var dayName = date.DayOfWeek switch
        {
            DayOfWeek.Monday => "周一",
            DayOfWeek.Tuesday => "周二",
            DayOfWeek.Wednesday => "周三",
            DayOfWeek.Thursday => "周四",
            DayOfWeek.Friday => "周五",
            DayOfWeek.Saturday => "周六",
            _ => "周日"
        };

        var suffix = source == CaptureTimeSource.FileModifiedUtc ? " · 文件修改时间" : string.Empty;
        return $"{date:yyyy年M月d日} · {dayName}{suffix}";
    }
}
