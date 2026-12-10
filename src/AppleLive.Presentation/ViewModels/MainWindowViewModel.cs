using AppleLive.Core.Abstractions;
using AppleLive.Core.Models;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AppleLive.Presentation.ViewModels;

public enum NavigationTab
{
    Timeline = 0,
    Folders = 1,
    Tasks = 2,
    Engines = 3,
    Settings = 4
}

public sealed partial class MainWindowViewModel : ObservableObject
{
    private readonly ILibraryStore _store;
    private readonly ILibraryScanner _scanner;
    private readonly ILibraryVolumeMonitor _volumeMonitor;
    private readonly IImportCoordinator _importCoordinator;
    private readonly IRestoreCoordinator _restoreCoordinator;
    private readonly IAppSettingsStore _settingsStore;
    private readonly string _appDataBaseDir;

    private CancellationTokenSource? _scanCts;

    public TimelineViewModel Timeline { get; }
    public FoldersViewModel Folders { get; }
    public LightboxViewModel Lightbox { get; }
    public TasksViewModel Tasks { get; }
    public EnginesViewModel Engines { get; }
    public SettingsViewModel Settings { get; }

    public event EventHandler<string>? ThemePreferenceChanged;

    [ObservableProperty]
    private string _themePreference = "System";

    [ObservableProperty]
    private LibraryRecord? _currentLibrary;

    [ObservableProperty]
    private LibraryStatus? _currentLibraryStatus;

    [ObservableProperty]
    private NavigationTab _activeTab = NavigationTab.Timeline;

    [ObservableProperty]
    private MediaKindFilter _selectedKindFilter = MediaKindFilter.All;

    [ObservableProperty]
    private bool _isScanning;

    [ObservableProperty]
    private string _scanStatusText = string.Empty;

    [ObservableProperty]
    private string _libraryHeaderLabel = "未选择图库";

    [ObservableProperty]
    private string _libraryOnlineBadge = "未打开";

    [ObservableProperty]
    private bool _isLibraryOnline;

    [ObservableProperty]
    private string? _bannerMessage;

    public MainWindowViewModel(
        ILibraryStore store,
        ILibraryScanner scanner,
        ILibraryVolumeMonitor volumeMonitor,
        IImportCoordinator importCoordinator,
        IRestoreCoordinator restoreCoordinator,
        IAppSettingsStore settingsStore,
        TimelineViewModel timeline,
        FoldersViewModel folders,
        LightboxViewModel lightbox,
        TasksViewModel tasks,
        EnginesViewModel engines,
        SettingsViewModel settings,
        string appDataBaseDir)
    {
        _store = store;
        _scanner = scanner;
        _volumeMonitor = volumeMonitor;
        _importCoordinator = importCoordinator;
        _restoreCoordinator = restoreCoordinator;
        _settingsStore = settingsStore;
        _appDataBaseDir = appDataBaseDir;
        Timeline = timeline;
        Folders = folders;
        Lightbox = lightbox;
        Tasks = tasks;
        Engines = engines;
        Settings = settings;
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        var settings = await _settingsStore.LoadAsync(cancellationToken);
        ThemePreference = NormalizeTheme(settings.ThemePreference);
        ThemePreferenceChanged?.Invoke(this, ThemePreference);

        var libraries = await _store.ListLibrariesAsync(cancellationToken);
        LibraryRecord? target = null;

        if (settings.LastLibraryId is { } lastId)
        {
            target = libraries.FirstOrDefault(l => l.Id.Value == lastId);
        }

        target ??= libraries.FirstOrDefault();
        if (target is not null)
        {
            await OpenExistingRegisteredLibraryAsync(target, runScanIfOnline: false, cancellationToken);
        }

        await Engines.ScanAllAsync(cancellationToken);
    }

    [RelayCommand]
    public async Task CycleThemeAsync()
    {
        var next = ThemePreference switch
        {
            "System" => "Dark",
            "Dark" => "Light",
            _ => "System"
        };
        await SetThemePreferenceAsync(next);
    }

    public async Task SetThemePreferenceAsync(string themePreference, CancellationToken cancellationToken = default)
    {
        var normalized = NormalizeTheme(themePreference);
        ThemePreference = normalized;
        var current = await _settingsStore.LoadAsync(cancellationToken);
        if (!string.Equals(current.ThemePreference, normalized, StringComparison.Ordinal))
        {
            await _settingsStore.SaveAsync(current with { ThemePreference = normalized }, cancellationToken);
        }
        ThemePreferenceChanged?.Invoke(this, normalized);
    }

    [RelayCommand]
    public Task SwitchToEnginesTabAsync() => SwitchTabAsync(NavigationTab.Engines);

    private static string NormalizeTheme(string? raw) => raw?.Trim() switch
    {
        "Dark" or "dark" => "Dark",
        "Light" or "light" => "Light",
        _ => "System"
    };

    public async Task OpenLibraryDirectoryAsync(string folderPath, CancellationToken cancellationToken = default)
    {
        var markerUuid = await _volumeMonitor.TryReadVolumeMarkerUuidAsync(folderPath, cancellationToken);
        var library = await _store.RegisterOrOpenLibraryAsync(folderPath, markerUuid, cancellationToken);

        var settings = await _settingsStore.LoadAsync(cancellationToken);
        await _settingsStore.SaveAsync(settings with { LastLibraryId = library.Id.Value }, cancellationToken);

        await OpenExistingRegisteredLibraryAsync(library, runScanIfOnline: true, cancellationToken);
    }

    public async Task OpenExistingRegisteredLibraryAsync(
        LibraryRecord library,
        bool runScanIfOnline,
        CancellationToken cancellationToken = default)
    {
        CurrentLibrary = library;
        LibraryHeaderLabel = library.RootPath;

        var status = await _store.GetStatusAsync(library.Id, cancellationToken);
        CurrentLibraryStatus = status;
        IsLibraryOnline = status.OnlineState != LibraryOnlineState.Offline;
        LibraryOnlineBadge = status.OnlineState switch
        {
            LibraryOnlineState.Online => "在线",
            LibraryOnlineState.ReadOnly => "只读",
            _ => "离线（显示缓存）"
        };

        if (status.OnlineState == LibraryOnlineState.Offline)
        {
            BannerMessage = $"目录当前离线：{library.RootPath}。仅可浏览已缓存缩略图与索引；重新连接硬盘后可恢复原片操作。";
        }
        else
        {
            BannerMessage = status.OnlineState == LibraryOnlineState.ReadOnly ? status.StatusMessage : null;
            var recovery = await _importCoordinator.RecoverInterruptedTransactionsAsync(library, cancellationToken);
            if (recovery.ResumedCommits > 0 || recovery.CleanedIncompleteFiles > 0)
            {
                BannerMessage = $"启动恢复完成：续传提交 {recovery.ResumedCommits} 组，清理未完成暂存 {recovery.CleanedIncompleteFiles} 项。";
            }
        }

        var folderFilter = ActiveTab == NavigationTab.Folders ? Folders.SelectedFolderRelativePath : null;
        await Timeline.ReloadAsync(library, SelectedKindFilter, folderFilter, cancellationToken);
        await Folders.LoadTreeAsync(library.Id, cancellationToken);
        await Tasks.InitializeForLibraryAsync(library, cancellationToken);
        await Settings.RefreshAsync(library, _appDataBaseDir, cancellationToken);

        if (runScanIfOnline && IsLibraryOnline)
        {
            await StartScanAsync(cancellationToken);
        }
    }

    [RelayCommand]
    public async Task StartScanAsync(CancellationToken externalCancellation = default)
    {
        if (CurrentLibrary is null || !IsLibraryOnline) return;

        _scanCts?.Cancel();
        _scanCts?.Dispose();
        _scanCts = CancellationTokenSource.CreateLinkedTokenSource(externalCancellation);
        var ct = _scanCts.Token;

        IsScanning = true;
        ScanStatusText = "正在扫描图库...";
        try
        {
            var progress = new Progress<ScanProgress>(p =>
            {
                ScanStatusText = p.IsCompleted
                    ? $"扫描完成：已索引 {p.IndexedAssets} 项素材"
                    : $"扫描中：已发现 {p.DiscoveredFiles} 文件 · 已索引 {p.IndexedAssets} 项";
            });

            await _scanner.ScanAsync(CurrentLibrary, progress, ct);

            var folderFilter = ActiveTab == NavigationTab.Folders ? Folders.SelectedFolderRelativePath : null;
            await Timeline.ReloadAsync(CurrentLibrary, SelectedKindFilter, folderFilter, ct);
            await Folders.LoadTreeAsync(CurrentLibrary.Id, ct);
            CurrentLibraryStatus = await _store.GetStatusAsync(CurrentLibrary.Id, ct);
        }
        catch (OperationCanceledException)
        {
            ScanStatusText = "扫描已取消（原有文件未改变）";
        }
        finally
        {
            IsScanning = false;
        }
    }

    [RelayCommand]
    public void CancelScan()
    {
        _scanCts?.Cancel();
    }

    public async Task SwitchTabAsync(NavigationTab tab)
    {
        ActiveTab = tab;
        if (tab == NavigationTab.Engines)
        {
            await Engines.ScanAllAsync();
            return;
        }

        if (CurrentLibrary is null) return;

        var folderFilter = tab == NavigationTab.Folders ? Folders.SelectedFolderRelativePath : null;
        if (tab is NavigationTab.Timeline or NavigationTab.Folders)
        {
            await Timeline.ReloadAsync(CurrentLibrary, SelectedKindFilter, folderFilter);
        }
        else if (tab == NavigationTab.Tasks)
        {
            await Tasks.ReloadJobHistoryAsync();
        }
        else if (tab == NavigationTab.Settings)
        {
            await Settings.RefreshAsync(CurrentLibrary, _appDataBaseDir);
        }
    }

    public async Task ChangeFilterAsync(MediaKindFilter filter)
    {
        SelectedKindFilter = filter;
        if (CurrentLibrary is null) return;
        var folderFilter = ActiveTab == NavigationTab.Folders ? Folders.SelectedFolderRelativePath : null;
        await Timeline.ReloadAsync(CurrentLibrary, filter, folderFilter);
    }

    public async Task SelectFolderAsync(string? folderRelativePath)
    {
        Folders.SelectedFolderRelativePath = folderRelativePath;
        Folders.SelectedFolderDisplay = string.IsNullOrEmpty(folderRelativePath) ? "根目录" : folderRelativePath;
        if (CurrentLibrary is null) return;
        await Timeline.ReloadAsync(CurrentLibrary, SelectedKindFilter, folderRelativePath);
    }

    public async Task<RestoreJobRecord> CreateRestoreBundleFromSelectionAsync(string outputZipPath)
    {
        if (CurrentLibrary is null)
        {
            throw new InvalidOperationException("未打开图库");
        }

        var selected = Timeline.SelectedAssetIds.ToList();
        var job = await _restoreCoordinator.CreateRestoreBundleAsync(
            new RestoreRequest(CurrentLibrary.Id, selected, outputZipPath));
        await Tasks.ReloadJobHistoryAsync();
        BannerMessage = $"已生成恢复包：{outputZipPath}（请在手机 iOS 接收器导入并导出回执核验）";
        return job;
    }

    public async Task<ExportOriginalsResult> ExportSelectionToFolderAsync(string destinationDirectory)
    {
        if (CurrentLibrary is null)
        {
            throw new InvalidOperationException("未打开图库");
        }

        var selected = Timeline.SelectedAssetIds.ToList();
        var res = await _restoreCoordinator.ExportOriginalsToFolderAsync(
            CurrentLibrary, selected, destinationDirectory);
        BannerMessage = $"{res.Notice} 已导出 {res.ExportedAssets} 项（{res.ExportedFiles} 个文件）。";
        return res;
    }

    public async Task TryAutoImportIfEnabledAsync()
    {
        if (CurrentLibrary is null || !IsLibraryOnline) return;
        var settings = await _settingsStore.LoadAsync();
        if (!settings.AutoImportOnConnect) return;

        var status = await Tasks.RefreshDeviceAsync().ContinueWith(_ => Tasks.DeviceStatus);
        if (status?.CanEnumerateMedia == true)
        {
            await Tasks.StartManualImportAsync(userConfirmedTarget: true);
        }
    }
}
