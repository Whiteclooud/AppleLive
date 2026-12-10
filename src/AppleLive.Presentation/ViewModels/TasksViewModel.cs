using System.Collections.ObjectModel;
using AppleLive.Core.Abstractions;
using AppleLive.Core.Models;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AppleLive.Presentation.ViewModels;

public sealed partial class TasksViewModel : ObservableObject
{
    private readonly ILibraryStore _store;
    private readonly IPhoneMediaSource _phoneSource;
    private readonly IImportCoordinator _importCoordinator;
    private readonly IRestoreCoordinator _restoreCoordinator;
    private readonly IAppSettingsStore _settingsStore;

    private LibraryRecord? _library;
    private CancellationTokenSource? _importCts;

    public ObservableCollection<ImportJobRecord> ImportJobs { get; } = [];
    public ObservableCollection<ImportItemRecord> SelectedImportItems { get; } = [];
    public ObservableCollection<RestoreJobRecord> RestoreJobs { get; } = [];
    public ObservableCollection<RestoreItemRecord> SelectedRestoreItems { get; } = [];

    [ObservableProperty]
    private DeviceStatus? _deviceStatus;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNotBusy))]
    private bool _isBusy;

    public bool IsNotBusy => !IsBusy;

    [ObservableProperty]
    private bool _autoImportOnConnect;

    [ObservableProperty]
    private string _progressText = "暂无进行中的导入任务";

    [ObservableProperty]
    private double _progressRatio;

    [ObservableProperty]
    private ImportJobRecord? _selectedImportJob;

    [ObservableProperty]
    private RestoreJobRecord? _selectedRestoreJob;

    [ObservableProperty]
    private string? _statusMessage;

    public TasksViewModel(
        ILibraryStore store,
        IPhoneMediaSource phoneSource,
        IImportCoordinator importCoordinator,
        IRestoreCoordinator restoreCoordinator,
        IAppSettingsStore settingsStore)
    {
        _store = store;
        _phoneSource = phoneSource;
        _importCoordinator = importCoordinator;
        _restoreCoordinator = restoreCoordinator;
        _settingsStore = settingsStore;
    }

    public async Task InitializeForLibraryAsync(LibraryRecord library, CancellationToken cancellationToken = default)
    {
        _library = library;
        var settings = await _settingsStore.LoadAsync(cancellationToken);
        AutoImportOnConnect = settings.AutoImportOnConnect;
        await RefreshDeviceAsync(cancellationToken);
        await ReloadJobHistoryAsync(cancellationToken);
    }

    [RelayCommand]
    public async Task RefreshDeviceAsync(CancellationToken cancellationToken = default)
    {
        DeviceStatus = await _phoneSource.GetStatusAsync(cancellationToken);
    }

    public async Task SetAutoImportAsync(bool enabled, bool userConfirmedTargetFolder)
    {
        if (enabled && !userConfirmedTargetFolder)
        {
            AutoImportOnConnect = false;
            StatusMessage = "开启自动增量导入前必须先确认目标图库目录与导入范围。";
            return;
        }

        AutoImportOnConnect = enabled;
        var current = await _settingsStore.LoadAsync();
        await _settingsStore.SaveAsync(current with { AutoImportOnConnect = enabled });
        StatusMessage = enabled
            ? $"已开启连接后自动增量导入（目标图库：{_library?.RootPath ?? "未选择"}）。"
            : "已关闭连接后自动增量导入。";
    }

    [RelayCommand]
    public Task StartManualImportAsync(bool userConfirmedTarget = true) =>
        RunImportAsync(userConfirmedTarget, maxCandidates: null);

    public async Task RunImportAsync(bool userConfirmedTarget = true, int? maxCandidates = null)
    {
        if (_library is null)
        {
            StatusMessage = "请先打开一个本地图库文件夹。";
            return;
        }

        if (!userConfirmedTarget)
        {
            StatusMessage = "必须先确认目标图库路径后才能开始导入。";
            return;
        }

        if (IsBusy) return;

        IsBusy = true;
        _importCts = new CancellationTokenSource();
        StatusMessage = null;
        ProgressRatio = 0;
        ProgressText = "正在连接 iPhone 并读取媒体目录（可随时点击取消）...";
        try
        {
            var scanProgress = new Progress<string>(msg => ProgressText = msg);
            var plan = await _importCoordinator.BuildPlanAsync(_library, maxCandidates, scanProgress, _importCts.Token);
            var toCopyGroups = plan.Items.Count(i => !i.IsSkippedDuplicate && !i.IsBlocked);
            var skippedGroups = plan.Items.Count(i => i.IsSkippedDuplicate);
            ProgressText = $"计划就绪：共 {plan.Items.Count} 组（待复制 {toCopyGroups} 组，重复跳过 {skippedGroups} 组），开始备份（随时可点取消并保留已备份部分）...";

            var progress = new Progress<ImportProgress>(p =>
            {
                ProgressRatio = p.TotalItems > 0 ? (double)p.CompletedItems / p.TotalItems : 0;
                ProgressText = $"正在备份 {p.CurrentFileName ?? ""} ({p.CompletedItems}/{p.TotalItems}) · 成功 {p.SucceededItems} / 重复跳过 {p.SkippedDuplicateItems} / 失败 {p.FailedItems}";
            });

            var job = await _importCoordinator.StartAsync(
                new ImportRequest(_library.Id, plan, userConfirmedTarget),
                progress,
                _importCts.Token);

            await ReloadJobHistoryAsync();
            SelectedImportJob = job;
            if (job.IsCancelled)
            {
                ProgressText = $"已安全取消：本次已保存 {job.SucceededItems} 个文件到图库，未完成临时文件已清理（下次增量备份会自动跳过已完成项）";
            }
            else
            {
                ProgressRatio = 1.0;
                ProgressText = $"备份完成：成功 {job.SucceededItems}，重复跳过 {job.SkippedDuplicateItems}，等待配对 {job.AwaitingPartnerItems}，失败 {job.FailedItems}";
            }
        }
        catch (OperationCanceledException)
        {
            ProgressText = "导入已安全取消（未提交部分文件已清理）";
            await ReloadJobHistoryAsync();
        }
        catch (Exception ex)
        {
            StatusMessage = ex.Message;
            ProgressText = $"导入未完成：{ex.Message}";
        }
        finally
        {
            IsBusy = false;
            _importCts?.Dispose();
            _importCts = null;
        }
    }

    [RelayCommand]
    public void CancelImport()
    {
        if (_importCts is not null)
        {
            ProgressText = "正在安全停止并清理当前未完成临时文件...";
            _importCts.Cancel();
        }
    }

    [RelayCommand]
    public async Task RetryImportJobAsync(ImportJobRecord? job)
    {
        if (_library is null || job is null || IsBusy) return;

        IsBusy = true;
        _importCts = new CancellationTokenSource();
        try
        {
            var progress = new Progress<ImportProgress>(p =>
            {
                ProgressRatio = p.TotalItems > 0 ? (double)p.CompletedItems / p.TotalItems : 0;
                ProgressText = $"正在重试 {p.CurrentFileName ?? ""} ({p.CompletedItems}/{p.TotalItems})";
            });
            var retried = await _importCoordinator.RetryFailedItemsAsync(_library, job.Id, progress, _importCts.Token);
            await ReloadJobHistoryAsync();
            SelectedImportJob = retried;
        }
        catch (Exception ex)
        {
            StatusMessage = ex.Message;
        }
        finally
        {
            IsBusy = false;
            _importCts?.Dispose();
            _importCts = null;
        }
    }

    public async Task LoadImportItemsAsync(ImportJobRecord? job)
    {
        SelectedImportItems.Clear();
        if (job is null) return;
        var items = await _store.ListImportItemsAsync(job.Id);
        foreach (var item in items)
        {
            SelectedImportItems.Add(item);
        }
    }

    public async Task LoadRestoreItemsAsync(RestoreJobRecord? job)
    {
        SelectedRestoreItems.Clear();
        if (job is null) return;
        var items = await _store.ListRestoreItemsAsync(job.Id);
        foreach (var item in items)
        {
            SelectedRestoreItems.Add(item);
        }
    }

    public async Task<ReceiptImportSummary?> ImportRestoreReceiptAsync(string receiptFilePath)
    {
        if (_library is null) return null;
        var summary = await _restoreCoordinator.ImportReceiptAsync(_library.Id, receiptFilePath);
        await ReloadJobHistoryAsync();
        StatusMessage = $"回执核验完成：成功 {summary.SucceededCount}，待核对 {summary.NeedsReviewCount}，失败 {summary.FailedCount}";
        return summary;
    }

    public async Task ReloadJobHistoryAsync(CancellationToken cancellationToken = default)
    {
        if (_library is null) return;

        var imports = await _store.ListImportJobsAsync(_library.Id, cancellationToken);
        ImportJobs.Clear();
        foreach (var j in imports) ImportJobs.Add(j);
        if (ImportJobs.Count > 0 && SelectedImportJob is null)
        {
            SelectedImportJob = ImportJobs[0];
            await LoadImportItemsAsync(SelectedImportJob);
        }

        var restores = await _store.ListRestoreJobsAsync(_library.Id, cancellationToken);
        RestoreJobs.Clear();
        foreach (var r in restores) RestoreJobs.Add(r);
        if (RestoreJobs.Count > 0 && SelectedRestoreJob is null)
        {
            SelectedRestoreJob = RestoreJobs[0];
            await LoadRestoreItemsAsync(SelectedRestoreJob);
        }
    }
}
