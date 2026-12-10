using System.ComponentModel;
using System.Diagnostics;
using AppleLive.App.Controls;
using AppleLive.Core.Abstractions;
using AppleLive.Core.Models;
using AppleLive.Presentation.ViewModels;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;

namespace AppleLive.App.Views;

public partial class MainWindow : Window
{
    private readonly IThumbnailService _thumbnailService;
    private readonly IEngineManager _engineManager;
    private readonly LibMpvVideoView _hoverPlayer = new()
    {
        VideoStretch = Stretch.UniformToFill,
        IsHitTestVisible = false
    };
    private MainWindowViewModel? _vm;
    private CancellationTokenSource? _hoverDebounceCts;
    private Panel? _activeHoverHost;
    private AssetTileViewModel? _activeHoverTile;

    public MainWindow()
    {
        _thumbnailService = null!;
        _engineManager = null!;
        InitializeComponent();
    }

    [ActivatorUtilitiesConstructor]
    public MainWindow(IThumbnailService thumbnailService, IEngineManager engineManager)
    {
        _thumbnailService = thumbnailService;
        _engineManager = engineManager;
        InitializeComponent();

        DataContextChanged += OnDataContextChanged;
        LightboxPlayer.PlaybackEnded += LightboxPlayer_PlaybackEnded;
        LightboxPlayer.MediaFailed += LightboxPlayer_MediaFailed;
        LightboxPlayer.EngineMissing += LightboxPlayer_EngineMissing;
        Closed += (_, _) =>
        {
            StopHoverPreview();
            _hoverPlayer.Dispose();
            LightboxPlayer.Dispose();
        };
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_vm is not null)
        {
            _vm.Lightbox.PlaybackStopRequested -= Lightbox_PlaybackStopRequested;
            _vm.Lightbox.ClosedAndRestoreFocusRequested -= Lightbox_ClosedAndRestoreFocusRequested;
            _vm.Lightbox.NavigateToEnginesRequested -= Lightbox_NavigateToEnginesRequested;
            _vm.Lightbox.PropertyChanged -= Lightbox_PropertyChanged;
            _vm.PropertyChanged -= MainVm_PropertyChanged;
        }

        _vm = DataContext as MainWindowViewModel;
        if (_vm is not null)
        {
            _vm.Lightbox.PlaybackStopRequested += Lightbox_PlaybackStopRequested;
            _vm.Lightbox.ClosedAndRestoreFocusRequested += Lightbox_ClosedAndRestoreFocusRequested;
            _vm.Lightbox.NavigateToEnginesRequested += Lightbox_NavigateToEnginesRequested;
            _vm.Lightbox.PropertyChanged += Lightbox_PropertyChanged;
            _vm.PropertyChanged += MainVm_PropertyChanged;

            UpdateNavHighlight(_vm.ActiveTab);
            UpdateFilterButtons(_vm.SelectedKindFilter);
            UpdateThemeButtons(_vm.ThemePreference);
        }
    }

    private void MainVm_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_vm is null) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (e.PropertyName == nameof(MainWindowViewModel.ActiveTab))
            {
                UpdateNavHighlight(_vm.ActiveTab);
                GalleryPanel.IsVisible = _vm.ActiveTab is NavigationTab.Timeline or NavigationTab.Folders;
            }
            else if (e.PropertyName == nameof(MainWindowViewModel.ThemePreference))
            {
                UpdateThemeButtons(_vm.ThemePreference);
            }
            else if (e.PropertyName == nameof(MainWindowViewModel.SelectedKindFilter))
            {
                UpdateFilterButtons(_vm.SelectedKindFilter);
            }
        });
    }

    private void HeaderBar_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (e.Source is Control c && c.FindAncestorOfType<Button>() is null && c.FindAncestorOfType<TextBox>() is null)
        {
            BeginMoveDrag(e);
        }
    }

    private void Lightbox_PlaybackStopRequested(object? sender, EventArgs e)
    {
        Dispatcher.UIThread.Post(() => LightboxPlayer.Stop());
    }

    private void Lightbox_ClosedAndRestoreFocusRequested(object? sender, AssetId? assetId)
    {
        if (_vm is null || assetId is not { } id) return;
        Dispatcher.UIThread.Post(() =>
        {
            var row = _vm.Timeline.FindRowContainingAsset(id);
            if (row is not null)
            {
                TimelineListBox.ScrollIntoView(row);
            }
            TimelineListBox.Focus();
        });
    }

    private async void Lightbox_NavigateToEnginesRequested(object? sender, EventArgs e)
    {
        if (_vm is null) return;
        await _vm.SwitchTabAsync(NavigationTab.Engines);
        GalleryPanel.IsVisible = false;
        UpdateNavHighlight(NavigationTab.Engines);
    }

    private void Lightbox_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_vm is null) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (e.PropertyName == nameof(LightboxViewModel.IsPlaying))
            {
                if (_vm.Lightbox.IsPlaying && _vm.Lightbox.PlaybackMediaUri is { } uri)
                {
                    var libMpvDll = _engineManager.ResolveLibMpvDllPath();
                    LightboxPlayer.Play(uri.LocalPath, libMpvDll, _vm.Lightbox.Volume, _vm.Lightbox.IsMuted, maxRenderDimension: 1440);
                }
                else
                {
                    LightboxPlayer.Stop();
                }
            }
            else if (e.PropertyName == nameof(LightboxViewModel.Volume))
            {
                LightboxPlayer.SetVolume(_vm.Lightbox.Volume);
            }
            else if (e.PropertyName == nameof(LightboxViewModel.IsMuted))
            {
                LightboxPlayer.SetMuted(_vm.Lightbox.IsMuted);
            }
        });
    }

    private void LightboxPlayer_PlaybackEnded(object? sender, EventArgs e)
    {
        if (_vm is not null)
        {
            _vm.Lightbox.IsPlaying = false;
        }
    }

    private void LightboxPlayer_MediaFailed(object? sender, string message)
    {
        _vm?.Lightbox.ReportPlaybackFailure(message);
    }

    private void LightboxPlayer_EngineMissing(object? sender, EventArgs e)
    {
        _vm?.Lightbox.ReportMissingPlaybackEngine();
    }

    private async void OpenLibrary_Click(object? sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "选择本地照片图库文件夹（原位读取，不会格式化硬盘）",
            AllowMultiple = false
        });

        var path = folders.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(path))
        {
            await _vm.OpenLibraryDirectoryAsync(path);
        }
    }

    private async void NavTab_Click(object? sender, RoutedEventArgs e)
    {
        if (_vm is null || sender is not Button btn || btn.Tag is not string tabName) return;
        if (!Enum.TryParse<NavigationTab>(tabName, out var tab)) return;

        StopHoverPreview();
        UpdateNavHighlight(tab);
        GalleryPanel.IsVisible = tab is NavigationTab.Timeline or NavigationTab.Folders;
        GalleryHeadingText.Text = tab == NavigationTab.Folders ? _vm.Folders.SelectedFolderDisplay : "照片";

        await _vm.SwitchTabAsync(tab);
    }

    private void UpdateNavHighlight(NavigationTab tab)
    {
        NavTimelineBtn.Classes.Set("active", tab == NavigationTab.Timeline);
        NavFoldersBtn.Classes.Set("active", tab == NavigationTab.Folders);
        NavTasksBtn.Classes.Set("active", tab == NavigationTab.Tasks);
        NavEnginesBtn.Classes.Set("active", tab == NavigationTab.Engines);
        NavSettingsBtn.Classes.Set("active", tab == NavigationTab.Settings);
    }

    private async void MediaFilter_Click(object? sender, RoutedEventArgs e)
    {
        if (_vm is null || sender is not Button btn || btn.Tag is not string tag) return;
        if (!Enum.TryParse<MediaKindFilter>(tag, out var filter)) return;

        StopHoverPreview();
        UpdateFilterButtons(filter);
        await _vm.ChangeFilterAsync(filter);
    }

    private void UpdateFilterButtons(MediaKindFilter filter)
    {
        FilterAllBtn.Classes.Set("active", filter == MediaKindFilter.All);
        FilterLiveBtn.Classes.Set("active", filter == MediaKindFilter.LivePhoto);
        FilterVideoBtn.Classes.Set("active", filter == MediaKindFilter.Video);
        FilterStillBtn.Classes.Set("active", filter == MediaKindFilter.Still);
    }

    private async void ThemeOption_Click(object? sender, RoutedEventArgs e)
    {
        if (_vm is null || sender is not Button { Tag: string pref }) return;
        await _vm.SetThemePreferenceAsync(pref);
    }

    private void UpdateThemeButtons(string preference)
    {
        ThemeSystemBtn.Classes.Set("active", string.Equals(preference, "System", StringComparison.OrdinalIgnoreCase));
        ThemeDarkBtn.Classes.Set("active", string.Equals(preference, "Dark", StringComparison.OrdinalIgnoreCase));
        ThemeLightBtn.Classes.Set("active", string.Equals(preference, "Light", StringComparison.OrdinalIgnoreCase));
    }

    private async void FolderTree_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_vm is null || sender is not TreeView tv || tv.SelectedItem is not FolderNodeViewModel node) return;
        GalleryHeadingText.Text = node.Name;
        await _vm.SelectFolderAsync(node.RelativePath);
    }

    private void OpenFolderInExplorer_Click(object? sender, RoutedEventArgs e)
    {
        if (_vm?.CurrentLibrary is null) return;
        var rel = _vm.Folders.SelectedFolderRelativePath;
        var full = string.IsNullOrEmpty(rel)
            ? _vm.CurrentLibrary.RootPath
            : Path.Combine(_vm.CurrentLibrary.RootPath, rel.Replace('/', Path.DirectorySeparatorChar));

        if (Directory.Exists(full))
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{full}\"") { UseShellExecute = true });
        }
    }

    private async void TimelineList_ScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (Math.Abs(e.OffsetDelta.Y) > 0.5)
        {
            StopHoverPreview();
        }

        if (_vm is null || !_vm.Timeline.HasMore) return;
        var sv = (e.Source as ScrollViewer) ?? TimelineListBox.FindDescendantOfType<ScrollViewer>();
        if (sv is not null && sv.Offset.Y + sv.Viewport.Height >= sv.Extent.Height - 240)
        {
            await _vm.Timeline.LoadNextPageAsync();
        }
    }

    private async void TileBorder_PointerEntered(object? sender, PointerEventArgs e)
    {
        if (_vm?.CurrentLibrary is not { } library ||
            !_vm.IsLibraryOnline ||
            _vm.Lightbox.IsOpen ||
            sender is not Border tileBorder ||
            tileBorder.DataContext is not AssetTileViewModel tile ||
            tile.Summary.Kind != AssetKind.LivePhoto ||
            string.IsNullOrWhiteSpace(tile.Summary.PairedVideoRelativePath))
        {
            return;
        }

        var videoAbs = Path.Combine(
            library.RootPath,
            tile.Summary.PairedVideoRelativePath.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(videoAbs))
        {
            return;
        }

        StopHoverPreview();
        var cts = new CancellationTokenSource();
        _hoverDebounceCts = cts;

        try
        {
            await Task.Delay(260, cts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (cts.IsCancellationRequested ||
            !tileBorder.IsPointerOver ||
            _vm is null ||
            _vm.Lightbox.IsOpen ||
            _vm.CurrentLibrary?.Id != library.Id)
        {
            return;
        }

        var libMpvDll = _engineManager.ResolveLibMpvDllPath();
        if (string.IsNullOrWhiteSpace(libMpvDll) || !File.Exists(libMpvDll))
        {
            return;
        }

        var host = tileBorder.GetVisualDescendants()
            .OfType<Panel>()
            .FirstOrDefault(p => p.Name == "HoverVideoHost");
        if (host is null)
        {
            return;
        }

        if (_hoverPlayer.Parent is Panel prevParent)
        {
            prevParent.Children.Remove(_hoverPlayer);
        }

        host.Children.Add(_hoverPlayer);
        _activeHoverHost = host;
        _activeHoverTile = tile;
        tile.IsHoverPlaying = true;
        _hoverPlayer.Play(videoAbs, libMpvDll, volume: 0, isMuted: true, loop: true, maxRenderDimension: 480);
    }

    private void TileBorder_PointerExited(object? sender, PointerEventArgs e)
    {
        if (sender is Border { DataContext: AssetTileViewModel tile } &&
            (_activeHoverTile == tile || _hoverDebounceCts is not null))
        {
            StopHoverPreview();
        }
    }

    private void StopHoverPreview()
    {
        _hoverDebounceCts?.Cancel();
        _hoverDebounceCts?.Dispose();
        _hoverDebounceCts = null;

        _hoverPlayer.Stop();

        if (_hoverPlayer.Parent is Panel parent)
        {
            parent.Children.Remove(_hoverPlayer);
        }
        _activeHoverHost?.Children.Remove(_hoverPlayer);
        _activeHoverHost = null;

        if (_activeHoverTile is not null)
        {
            _activeHoverTile.IsHoverPlaying = false;
            _activeHoverTile = null;
        }
    }

    private async void TileBorder_Loaded(object? sender, RoutedEventArgs e)
    {
        if (_vm?.CurrentLibrary is null || sender is not Control { DataContext: AssetTileViewModel tile })
        {
            return;
        }

        await tile.EnsureThumbnailLoadedAsync(
            _thumbnailService,
            _vm.CurrentLibrary,
            _vm.IsLibraryOnline,
            CancellationToken.None);
    }

    private async void TileBorder_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.InitialPressMouseButton != MouseButton.Left) return;
        if (_vm?.CurrentLibrary is null || sender is not Control { DataContext: AssetTileViewModel tile }) return;
        if (e.Source is Control c && c.FindAncestorOfType<Button>() is not null) return;

        if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            _vm.Timeline.ToggleSelection(tile);
            return;
        }

        var idx = _vm.Timeline.IndexOfAsset(tile.Id);
        if (idx >= 0)
        {
            StopHoverPreview();
            await _vm.Lightbox.OpenAsync(_vm.CurrentLibrary, _vm.Timeline.LoadedAssets, idx);
            LightboxCloseBtn.Focus();
        }
    }

    private void TileSelectToggle_Click(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (_vm is null || sender is not Control { DataContext: AssetTileViewModel tile }) return;
        _vm.Timeline.ToggleSelection(tile);
    }

    private async void FilmstripTile_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.InitialPressMouseButton != MouseButton.Left) return;
        if (_vm is null || sender is not Control { DataContext: AssetTileViewModel tile }) return;
        await _vm.Lightbox.SelectFilmstripAsync(tile);
    }

    private async void Window_KeyDown(object? sender, KeyEventArgs e)
    {
        if (_vm is null || !_vm.Lightbox.IsOpen) return;

        switch (e.Key)
        {
            case Key.Escape:
                e.Handled = true;
                _vm.Lightbox.Close();
                break;
            case Key.Left:
                e.Handled = true;
                await _vm.Lightbox.PreviousAsync();
                break;
            case Key.Right:
                e.Handled = true;
                await _vm.Lightbox.NextAsync();
                break;
            case Key.Space:
                e.Handled = true;
                _vm.Lightbox.TogglePlay();
                break;
            case Key.I:
                e.Handled = true;
                _vm.Lightbox.ToggleDetails();
                break;
        }
    }

    private async void ExportSelection_Click(object? sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "选择导出原片的目标文件夹",
            AllowMultiple = false
        });

        var dest = folders.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(dest))
        {
            var result = await _vm.ExportSelectionToFolderAsync(dest);
            await ShowDialogAsync(
                "原片导出完成",
                $"{result.Notice}\n\n成功导出：{result.ExportedAssets} 项素材（{result.ExportedFiles} 个文件）\n目标目录：{result.DestinationDirectory}",
                confirmMode: false);
        }
    }

    private async void CreateRestoreBundle_Click(object? sender, RoutedEventArgs e)
    {
        if (_vm?.CurrentLibrary is null) return;
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "保存 ZIP64 恢复包（通过 Apple Devices 传入 iPhone 接收器）",
            SuggestedFileName = $"AppleLive_Restore_{DateTime.Now:yyyyMMdd_HHmmss}.zip",
            DefaultExtension = "zip",
            FileTypeChoices =
            [
                new FilePickerFileType("ZIP 恢复包") { Patterns = ["*.zip"] }
            ]
        });

        var savePath = file?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(savePath))
        {
            var job = await _vm.CreateRestoreBundleFromSelectionAsync(savePath);
            await ShowDialogAsync(
                "恢复包已就绪",
                $"已生成恢复包：{job.BundlePath}\n共 {job.TotalItems} 项素材（当前状态：待手机确认）。\n请通过 Apple Devices 文件共享将恢复包复制到 iPhone 接收器，导入照片后将回执文件导回核验。",
                confirmMode: false);
        }
    }

    private void ClearSelection_Click(object? sender, RoutedEventArgs e) => _vm?.Timeline.ClearSelection();

    private void DismissBanner_Click(object? sender, RoutedEventArgs e)
    {
        if (_vm is not null) _vm.BannerMessage = null;
    }

    private async void StartManualImport_Click(object? sender, RoutedEventArgs e)
    {
        if (_vm?.CurrentLibrary is null)
        {
            await ShowDialogAsync("提示", "请先选择或打开一个本地图库目录。", confirmMode: false);
            return;
        }

        var confirm = await ShowDialogAsync(
            "确认增量导入目标图库",
            $"将从已解锁并信任的 iPhone 增量备份新原片到：\n{_vm.CurrentLibrary.RootPath}\\iPhone 原片\n\n源手机照片不会修改或删除。是否继续？",
            confirmMode: true);

        if (confirm)
        {
            await _vm.Tasks.RunImportAsync(userConfirmedTarget: true, maxCandidates: null);
            await _vm.StartScanAsync();
        }
    }

    private async void StartTrialImport_Click(object? sender, RoutedEventArgs e)
    {
        if (_vm?.CurrentLibrary is null)
        {
            await ShowDialogAsync("提示", "请先选择或打开一个本地图库目录。", confirmMode: false);
            return;
        }

        var confirm = await ShowDialogAsync(
            "确认试备前 20 组",
            $"将先从 iPhone 读取最多 40 个媒体文件（约 20 组照片/实况）备份到：\n{_vm.CurrentLibrary.RootPath}\\iPhone 原片\n\n方便你快速查看浏览和实况效果；后续执行全量增量导入时会自动跳过已备份项。是否开始？",
            confirmMode: true);

        if (confirm)
        {
            await _vm.Tasks.RunImportAsync(userConfirmedTarget: true, maxCandidates: 40);
            await _vm.StartScanAsync();
        }
    }

    private async void AutoImportCheckBox_Click(object? sender, RoutedEventArgs e)
    {
        if (_vm is null || sender is not CheckBox cb) return;
        var wantEnable = cb.IsChecked == true;
        if (wantEnable)
        {
            if (_vm.CurrentLibrary is null)
            {
                cb.IsChecked = false;
                await ShowDialogAsync("需要目标图库", "请先打开一个目标图库文件夹后再开启自动增量导入。", confirmMode: false);
                return;
            }

            var res = await ShowDialogAsync(
                "确认开启自动增量导入",
                $"开启后，连接已信任的 iPhone 时将自动增量拷贝新原片到：\n{_vm.CurrentLibrary.RootPath}\\iPhone 原片\n\n是否确认开启？",
                confirmMode: true);

            await _vm.Tasks.SetAutoImportAsync(res, res);
            cb.IsChecked = _vm.Tasks.AutoImportOnConnect;
        }
        else
        {
            await _vm.Tasks.SetAutoImportAsync(false, false);
        }
    }

    private async void RetryImportJob_Click(object? sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        await _vm.Tasks.RetryImportJobAsync(_vm.Tasks.SelectedImportJob);
    }

    private async void ImportJobs_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_vm is null) return;
        await _vm.Tasks.LoadImportItemsAsync(_vm.Tasks.SelectedImportJob);
    }

    private async void RestoreJobs_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_vm is null) return;
        await _vm.Tasks.LoadRestoreItemsAsync(_vm.Tasks.SelectedRestoreJob);
    }

    private async void ImportReceipt_Click(object? sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "选择 iOS 接收器导出的恢复回执 (.json)",
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("JSON 回执文件") { Patterns = ["*.json"] }
            ]
        });

        var receiptPath = files.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(receiptPath))
        {
            try
            {
                var summary = await _vm.Tasks.ImportRestoreReceiptAsync(receiptPath);
                if (summary is not null)
                {
                    await ShowDialogAsync(
                        "恢复回执核验",
                        $"回执核验完成：成功 {summary.SucceededCount}，待核对 {summary.NeedsReviewCount}，失败 {summary.FailedCount}",
                        confirmMode: false);
                }
            }
            catch (Exception ex)
            {
                await ShowDialogAsync("错误", $"导入回执失败：{ex.Message}", confirmMode: false);
            }
        }
    }

    private async void InstallEngineCard_Click(object? sender, RoutedEventArgs e)
    {
        if (_vm is null || sender is not Button { Tag: EngineCardViewModel card }) return;
        await _vm.Engines.InstallEngineAsync(card);
    }

    private async void BrowseCustomEnginePath_Click(object? sender, RoutedEventArgs e)
    {
        if (_vm is null || sender is not Button { Tag: EngineCardViewModel card }) return;

        var isMpv = card.Kind == EngineKind.LibMpv;
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = isMpv ? "选择 libmpv-2.dll" : "选择 ffmpeg.exe",
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType(isMpv ? "libmpv 动态库" : "FFmpeg 可执行文件")
                {
                    Patterns = isMpv ? ["libmpv-2.dll", "*.dll"] : ["ffmpeg.exe", "*.exe"]
                }
            ]
        });

        var selected = files.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(selected))
        {
            await _vm.Engines.SetCustomPathAsync(card.Kind, selected);
        }
    }

    private async void ResetCustomEnginePath_Click(object? sender, RoutedEventArgs e)
    {
        if (_vm is null || sender is not Button { Tag: EngineCardViewModel card }) return;
        await _vm.Engines.ResetCustomPathAsync(card);
    }

    private void OpenPath_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string path } || string.IsNullOrWhiteSpace(path) || path == "-") return;
        if (File.Exists(path))
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
        }
        else if (Directory.Exists(path))
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
        }
    }

    private async Task<bool> ShowDialogAsync(string title, string message, bool confirmMode)
    {
        var confirmed = false;
        var dialog = new Window
        {
            Title = title,
            Width = 460,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false,
            ShowInTaskbar = false
        };

        var root = new StackPanel
        {
            Margin = new Thickness(22),
            Spacing = 16
        };

        root.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 16,
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap
        });

        root.Children.Add(new TextBlock
        {
            Text = message,
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap
        });

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 10
        };

        if (confirmMode)
        {
            var cancelBtn = new Button { Content = "取消", Classes = { "ios-pill" }, MinWidth = 82 };
            cancelBtn.Click += (_, _) =>
            {
                confirmed = false;
                dialog.Close();
            };
            var okBtn = new Button { Content = "确认继续", Classes = { "ios-primary" }, MinWidth = 96 };
            okBtn.Click += (_, _) =>
            {
                confirmed = true;
                dialog.Close();
            };
            actions.Children.Add(cancelBtn);
            actions.Children.Add(okBtn);
        }
        else
        {
            var okBtn = new Button { Content = "确定", Classes = { "ios-primary" }, MinWidth = 86 };
            okBtn.Click += (_, _) =>
            {
                confirmed = true;
                dialog.Close();
            };
            actions.Children.Add(okBtn);
        }

        root.Children.Add(actions);
        dialog.Content = root;
        await dialog.ShowDialog(this);
        return confirmed;
    }
}
