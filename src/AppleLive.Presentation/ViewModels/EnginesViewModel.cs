using System.Collections.ObjectModel;
using AppleLive.Core.Abstractions;
using AppleLive.Core.Domain;
using AppleLive.Core.Models;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AppleLive.Presentation.ViewModels;

public sealed partial class EngineCardViewModel : ObservableObject
{
    public EngineKind Kind => Info.Kind;
    public EngineInfo Info { get; private set; }

    public string DisplayName => Info.DisplayName;
    public string Description => Info.Description;
    public string? InstalledVersion => Info.InstalledVersion;
    public string? LockedVersion => Info.LockedVersion;
    public string VersionPillText => Info.InstalledVersion ?? Info.LockedVersion ?? "内置";
    public string ActivePathDisplay => string.IsNullOrWhiteSpace(Info.ActivePath) ? "尚未配置路径" : Info.ActivePath!;
    public bool HasActivePath => !string.IsNullOrWhiteSpace(Info.ActivePath) && File.Exists(Info.ActivePath);
    public bool CanOneClickInstall => Info.CanOneClickInstall;
    public bool CanConfigureCustomPath => Info.CanConfigureCustomPath;
    public bool IsCustomPath => Info.IsCustomPath;
    public IReadOnlyList<string> Capabilities => Info.Capabilities;
    public string? StatusMessage => Info.StatusMessage;

    public bool IsReady => Info.State == EngineState.Ready;
    public bool IsExternalReused => Info.State == EngineState.ExternalReused;
    public bool IsNotInstalled => Info.State == EngineState.NotInstalled;
    public bool IsMissingDriver => Info.State == EngineState.MissingDriver;
    public bool IsError => Info.State == EngineState.Error;
    public bool IsHealthy => Info.State is EngineState.Ready or EngineState.ExternalReused;

    public string StatusBadgeText => Info.State switch
    {
        EngineState.Ready => "已就绪",
        EngineState.ExternalReused => "已复用本机",
        EngineState.NotInstalled => "未安装",
        EngineState.Installing => "安装中",
        EngineState.MissingDriver => "缺少驱动",
        _ => "异常"
    };

    public string InstallButtonText => IsHealthy ? "重新安装锁定版本" : "一键安装";

    [ObservableProperty]
    private bool _isThisEngineInstalling;

    public EngineCardViewModel(EngineInfo info)
    {
        Info = info;
    }

    public void UpdateFrom(EngineInfo info)
    {
        Info = info;
        OnPropertyChanged(string.Empty);
    }
}

public sealed partial class EnginesViewModel : ObservableObject
{
    private readonly IEngineManager _engineManager;
    private readonly IAppSettingsStore _settingsStore;
    private CancellationTokenSource? _installCts;
    private bool _initialized;

    public ObservableCollection<EngineCardViewModel> Cards { get; } = [];
    public IReadOnlyList<MirrorPreset> MirrorPresets => MirrorUrlBuilder.DefaultPresets;

    [ObservableProperty]
    private MirrorPreset _selectedMirrorPreset;

    [ObservableProperty]
    private string _mirrorBaseUrl = "https://gh-proxy.com/";

    [ObservableProperty]
    private string? _mirrorTestResult;

    [ObservableProperty]
    private bool _isTestingMirror;

    [ObservableProperty]
    private bool _isScanning;

    [ObservableProperty]
    private bool _isInstalling;

    [ObservableProperty]
    private double _installProgressRatio;

    [ObservableProperty]
    private string _installStageText = string.Empty;

    [ObservableProperty]
    private string? _statusBanner;

    [ObservableProperty]
    private string _toolsDirectoryPath;

    [ObservableProperty]
    private bool _libMpvReady;

    [ObservableProperty]
    private bool _ffmpegReady;

    [ObservableProperty]
    private string _libMpvStatusShort = "检测中";

    [ObservableProperty]
    private string _ffmpegStatusShort = "检测中";

    [ObservableProperty]
    private bool _anyCoreEngineMissing;

    public EnginesViewModel(IEngineManager engineManager, IAppSettingsStore settingsStore)
    {
        _engineManager = engineManager;
        _settingsStore = settingsStore;
        _toolsDirectoryPath = engineManager.ToolsDirectory;
        _selectedMirrorPreset = MirrorUrlBuilder.DefaultPresets[0];
    }

    partial void OnSelectedMirrorPresetChanged(MirrorPreset value)
    {
        if (value is not null && !string.Equals(value.Id, "custom", StringComparison.OrdinalIgnoreCase))
        {
            MirrorBaseUrl = value.PrefixUrl;
        }
    }

    public async Task ScanAllAsync(CancellationToken cancellationToken = default)
    {
        if (IsScanning) return;
        IsScanning = true;
        try
        {
            if (!_initialized)
            {
                var settings = await _settingsStore.LoadAsync(cancellationToken);
                var preset = MirrorPresets.FirstOrDefault(p =>
                    string.Equals(p.Id, settings.DownloadMirrorPreset, StringComparison.OrdinalIgnoreCase))
                    ?? MirrorPresets[0];
                SelectedMirrorPreset = preset;
                MirrorBaseUrl = settings.DownloadMirrorBaseUrl;
                _initialized = true;
            }

            var infos = await _engineManager.ScanAllAsync(cancellationToken);
            ApplyEngineInfos(infos);
        }
        finally
        {
            IsScanning = false;
        }
    }

    [RelayCommand]
    public Task RefreshEnginesAsync() => ScanAllAsync();

    [RelayCommand]
    public async Task InstallEngineAsync(EngineCardViewModel? card)
    {
        if (card is null || !card.CanOneClickInstall || IsInstalling) return;

        await SaveMirrorSettingsAsync();

        _installCts?.Cancel();
        _installCts?.Dispose();
        _installCts = new CancellationTokenSource();

        IsInstalling = true;
        card.IsThisEngineInstalling = true;
        InstallProgressRatio = 0.02;
        InstallStageText = $"准备安装 {card.DisplayName}...";
        StatusBanner = null;

        try
        {
            var progress = new Progress<EngineInstallProgress>(p =>
            {
                InstallProgressRatio = p.ProgressRatio;
                InstallStageText = p.Message;
            });

            var updated = await _engineManager.InstallEngineAsync(card.Kind, progress, _installCts.Token);
            card.UpdateFrom(updated);
            var infos = await _engineManager.ScanAllAsync();
            ApplyEngineInfos(infos);
            StatusBanner = $"{updated.DisplayName}（{updated.InstalledVersion}）已安装并校验通过。";
        }
        catch (OperationCanceledException)
        {
            StatusBanner = "引擎安装已取消（原有版本未改动）。";
        }
        catch (Exception ex)
        {
            StatusBanner = $"安装失败：{ex.Message}";
        }
        finally
        {
            card.IsThisEngineInstalling = false;
            IsInstalling = false;
            InstallStageText = string.Empty;
        }
    }

    [RelayCommand]
    public void CancelInstall()
    {
        _installCts?.Cancel();
    }

    public async Task SetCustomPathAsync(EngineKind kind, string? customPath, CancellationToken cancellationToken = default)
    {
        StatusBanner = null;
        try
        {
            var updated = await _engineManager.SetCustomPathAsync(kind, customPath, cancellationToken);
            var infos = await _engineManager.ScanAllAsync(cancellationToken);
            ApplyEngineInfos(infos);
            StatusBanner = updated.IsCustomPath
                ? $"已指定 {updated.DisplayName} 路径：{updated.ActivePath}"
                : $"已恢复 {updated.DisplayName} 自动检测。";
        }
        catch (Exception ex)
        {
            StatusBanner = $"自定义路径校验失败：{ex.Message}";
        }
    }

    [RelayCommand]
    public Task ResetCustomPathAsync(EngineCardViewModel? card) =>
        card is null ? Task.CompletedTask : SetCustomPathAsync(card.Kind, null);

    [RelayCommand]
    public async Task SaveMirrorSettingsAsync()
    {
        var current = await _settingsStore.LoadAsync();
        var presetId = SelectedMirrorPreset?.Id ?? "custom";
        var baseUrl = MirrorBaseUrl?.Trim() ?? string.Empty;
        await _settingsStore.SaveAsync(current with
        {
            DownloadMirrorPreset = presetId,
            DownloadMirrorBaseUrl = baseUrl
        });
    }

    [RelayCommand]
    public async Task TestMirrorAsync()
    {
        if (IsTestingMirror) return;
        IsTestingMirror = true;
        MirrorTestResult = "正在测试连通性...";
        try
        {
            await SaveMirrorSettingsAsync();
            var res = await _engineManager.TestMirrorConnectivityAsync(MirrorBaseUrl);
            MirrorTestResult = res.Message;
        }
        finally
        {
            IsTestingMirror = false;
        }
    }

    private void ApplyEngineInfos(IReadOnlyList<EngineInfo> infos)
    {
        if (Cards.Count == 0)
        {
            foreach (var info in infos)
            {
                Cards.Add(new EngineCardViewModel(info));
            }
        }
        else
        {
            foreach (var info in infos)
            {
                var existing = Cards.FirstOrDefault(c => c.Kind == info.Kind);
                if (existing is not null)
                {
                    existing.UpdateFrom(info);
                }
                else
                {
                    Cards.Add(new EngineCardViewModel(info));
                }
            }
        }

        var mpv = infos.FirstOrDefault(i => i.Kind == EngineKind.LibMpv);
        var ff = infos.FirstOrDefault(i => i.Kind == EngineKind.FFmpeg);

        LibMpvReady = mpv?.State is EngineState.Ready or EngineState.ExternalReused;
        FfmpegReady = ff?.State is EngineState.Ready or EngineState.ExternalReused;

        LibMpvStatusShort = mpv?.State switch
        {
            EngineState.Ready => $"就绪 · {mpv.InstalledVersion}",
            EngineState.ExternalReused => "已复用本机",
            EngineState.Error => "加载异常",
            _ => "未安装"
        };

        FfmpegStatusShort = ff?.State switch
        {
            EngineState.Ready => $"就绪 · {ff.InstalledVersion}",
            EngineState.ExternalReused => "已复用本机",
            EngineState.Error => "异常",
            _ => "未安装"
        };

        AnyCoreEngineMissing = !LibMpvReady || !FfmpegReady;
    }
}
