using AppleLive.Core.Abstractions;
using AppleLive.Core.Domain;
using AppleLive.Core.Models;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AppleLive.Presentation.ViewModels;

public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly ILibraryStore _store;
    private readonly ILibraryScanner _scanner;
    private readonly IThumbnailService _thumbnailService;
    private readonly IAppSettingsStore _settingsStore;

    private LibraryRecord? _library;

    [ObservableProperty]
    private string _libraryRootPath = "未选择";

    [ObservableProperty]
    private string _managedOriginalsPath = "-";

    [ObservableProperty]
    private string _databasePath = "-";

    [ObservableProperty]
    private string _cacheDirectoryPath = "-";

    [ObservableProperty]
    private string _logsDirectoryPath = "-";

    [ObservableProperty]
    private string _cacheSizeDisplay = "0 MB";

    [ObservableProperty]
    private bool _diagnosticsLoggingEnabled;

    [ObservableProperty]
    private string? _actionMessage;

    public SettingsViewModel(
        ILibraryStore store,
        ILibraryScanner scanner,
        IThumbnailService thumbnailService,
        IAppSettingsStore settingsStore)
    {
        _store = store;
        _scanner = scanner;
        _thumbnailService = thumbnailService;
        _settingsStore = settingsStore;
    }

    public async Task RefreshAsync(
        LibraryRecord? library,
        string appDataBaseDir,
        CancellationToken cancellationToken = default)
    {
        _library = library;
        var settings = await _settingsStore.LoadAsync(cancellationToken);
        DiagnosticsLoggingEnabled = settings.DiagnosticsLoggingEnabled;
        LogsDirectoryPath = Path.Combine(appDataBaseDir, "logs");

        if (library is null)
        {
            LibraryRootPath = "未选择";
            ManagedOriginalsPath = "-";
            DatabasePath = "-";
            CacheDirectoryPath = "-";
            CacheSizeDisplay = "0 MB";
            return;
        }

        LibraryRootPath = library.RootPath;
        ManagedOriginalsPath = Path.Combine(library.RootPath, ImportTargetPathPlanner.ManagedOriginalsRootFolder);
        DatabasePath = Path.Combine(appDataBaseDir, "libraries", library.Id.Value.ToString("D"), "catalog.sqlite");
        CacheDirectoryPath = string.IsNullOrWhiteSpace(settings.CustomCacheDirectory)
            ? Path.Combine(appDataBaseDir, "libraries", library.Id.Value.ToString("D"), "cache")
            : Path.Combine(settings.CustomCacheDirectory, library.Id.Value.ToString("D"), "cache");

        var bytes = await _thumbnailService.GetCacheSizeBytesAsync(library.Id, cancellationToken);
        CacheSizeDisplay = $"{bytes / (1024.0 * 1024.0):F2} MB";
    }

    [RelayCommand]
    public async Task ClearCacheAsync()
    {
        if (_library is null) return;
        await _thumbnailService.ClearCacheAsync(_library.Id);
        CacheSizeDisplay = "0.00 MB";
        ActionMessage = "已清理缩略图缓存（原片与图库文件未受影响）。";
    }

    [RelayCommand]
    public async Task RebuildIndexAsync()
    {
        if (_library is null) return;
        await _store.ClearLibraryIndexAsync(_library.Id);
        await _scanner.ScanAsync(_library);
        ActionMessage = "已从原文件夹重新建立本地 SQLite 索引。";
    }

    public async Task SetDiagnosticsLoggingAsync(bool enabled)
    {
        DiagnosticsLoggingEnabled = enabled;
        var current = await _settingsStore.LoadAsync();
        await _settingsStore.SaveAsync(current with { DiagnosticsLoggingEnabled = enabled });
    }
}
