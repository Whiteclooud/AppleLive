using System.Diagnostics;
using System.IO;
using System.Text.Json;
using AppleLive.Core.Abstractions;
using AppleLive.Core.Domain;
using AppleLive.Core.Models;
using AppleLive.Infrastructure.Media;
using AppleLive.Infrastructure.Persistence;
using Microsoft.Extensions.Logging;

namespace AppleLive.Infrastructure.Importing;

public sealed class TransactionalImportCoordinator : IImportCoordinator
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly ILibraryStore _store;
    private readonly IPhoneMediaSource _phoneSource;
    private readonly IImageMetadataReader _metadataReader;
    private readonly ILibraryVolumeMonitor _volumeMonitor;
    private readonly IClock _clock;
    private readonly ILogger<TransactionalImportCoordinator> _logger;

    public TransactionalImportCoordinator(
        ILibraryStore store,
        IPhoneMediaSource phoneSource,
        IImageMetadataReader metadataReader,
        ILibraryVolumeMonitor volumeMonitor,
        IClock clock,
        ILogger<TransactionalImportCoordinator> logger)
    {
        _store = store;
        _phoneSource = phoneSource;
        _metadataReader = metadataReader;
        _volumeMonitor = volumeMonitor;
        _clock = clock;
        _logger = logger;
    }

    public async Task<ImportPlan> BuildPlanAsync(
        LibraryRecord library,
        int? maxCandidates = null,
        IProgress<string>? scanStatusProgress = null,
        CancellationToken cancellationToken = default)
    {
        var status = await _phoneSource.GetStatusAsync(cancellationToken).ConfigureAwait(false);
        if (!status.CanEnumerateMedia || status.DeviceId is null)
        {
            throw new InvalidOperationException(status.Message);
        }

        var candidates = new List<DeviceMediaCandidate>();
        await foreach (var item in _phoneSource.EnumerateAsync(cancellationToken).ConfigureAwait(false))
        {
            if (maxCandidates is { } limit && candidates.Count >= limit)
            {
                var prevStem = Path.GetFileNameWithoutExtension(candidates[^1].FileName);
                var curStem = Path.GetFileNameWithoutExtension(item.FileName);
                if (!string.Equals(prevStem, curStem, StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }
            }

            candidates.Add(item);
            if (candidates.Count == 1 || candidates.Count % 10 == 0)
            {
                scanStatusProgress?.Report(
                    $"正在读取 iPhone 媒体列表：已发现 {candidates.Count} 项（当前目录：{item.FolderHint}，可随时点击取消）...");
            }
        }

        var deviceId = status.DeviceId.Value;
        var knownSources = await _store.GetKnownSourcesAsync(library.Id, deviceId, cancellationToken)
            .ConfigureAwait(false);
        var knownFiles = await _store.GetKnownFilesAsync(library.Id, cancellationToken).ConfigureAwait(false);

        var planItems = GroupAndEvaluateCandidates(candidates, knownSources, knownFiles);
        var totalBytes = planItems
            .Where(i => !i.IsSkippedDuplicate && !i.IsBlocked)
            .SelectMany(i => i.Resources)
            .Sum(r => Math.Max(0, r.SizeBytes));

        return new ImportPlan(
            ImportJobId.New(),
            library.Id,
            deviceId,
            status.FriendlyName ?? "iPhone",
            _clock.UtcNow,
            planItems,
            totalBytes);
    }

    public async Task<ImportJobRecord> StartAsync(
        ImportRequest request,
        IProgress<ImportProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!request.UserConfirmedTargetDirectory)
        {
            throw new InvalidOperationException("导入前必须由用户明确确认目标图库目录。");
        }

        var libraries = await _store.ListLibrariesAsync(cancellationToken).ConfigureAwait(false);
        var library = libraries.FirstOrDefault(l => l.Id == request.LibraryId)
            ?? throw new KeyNotFoundException($"未找到目标图库 {request.LibraryId}");

        var vol = await _volumeMonitor.InspectAsync(library, cancellationToken).ConfigureAwait(false);
        if (vol.OnlineState == LibraryOnlineState.Offline)
        {
            throw new IOException($"目标图库目录离线或不可访问：{library.RootPath}");
        }

        if (!vol.IsWritable)
        {
            throw new UnauthorizedAccessException($"目标图库目录为只读状态，无法写入：{library.RootPath}");
        }

        if (vol.AvailableFreeBytes is { } freeBytes &&
            freeBytes < request.Plan.TotalBytesToCopy + (16L * 1024 * 1024))
        {
            throw new IOException(
                $"目标磁盘可用空间不足。需要至少 {(request.Plan.TotalBytesToCopy / (1024.0 * 1024.0)):F1} MB，当前剩余 {(freeBytes / (1024.0 * 1024.0)):F1} MB。");
        }

        // Only now (with user confirmation) initialize .local-photo-library & iPhone 原片
        var markerUuid = await _volumeMonitor.EnsureVolumeMarkerAsync(
            library.RootPath, library.VolumeMarkerUuid, cancellationToken).ConfigureAwait(false);
        if (library.VolumeMarkerUuid != markerUuid)
        {
            library = await _store.RegisterOrOpenLibraryAsync(library.RootPath, markerUuid, cancellationToken)
                .ConfigureAwait(false);
        }

        var metaRoot = Path.Combine(library.RootPath, ImportTargetPathPlanner.ManagedMetadataFolder);
        var stagingJobDir = Path.Combine(metaRoot, "staging", request.Plan.JobId.ToString());
        var txDir = Path.Combine(metaRoot, "transactions");
        var originalsRoot = Path.Combine(library.RootPath, ImportTargetPathPlanner.ManagedOriginalsRootFolder);
        Directory.CreateDirectory(stagingJobDir);
        Directory.CreateDirectory(txDir);
        Directory.CreateDirectory(originalsRoot);

        var knownFiles = (await _store.GetKnownFilesAsync(library.Id, cancellationToken).ConfigureAwait(false)).ToList();
        var knownSources = (await _store.GetKnownSourcesAsync(library.Id, request.Plan.DeviceId, cancellationToken).ConfigureAwait(false)).ToList();

        var initialItems = new List<ImportItemRecord>();
        foreach (var group in request.Plan.Items)
        {
            foreach (var res in group.Resources)
            {
                var st = group.IsSkippedDuplicate
                    ? JobItemStatus.SkippedDuplicate
                    : group.IsBlocked
                        ? JobItemStatus.Failed
                        : JobItemStatus.Pending;

                var cat = group.IsBlocked
                    ? (res.IsCloudOnlyOrUnreadable ? FailureCategory.CloudOnlyNotDownloaded : FailureCategory.Unknown)
                    : FailureCategory.None;

                initialItems.Add(new ImportItemRecord(
                    Guid.NewGuid(),
                    request.Plan.JobId,
                    group.GroupId,
                    res.SourceKey,
                    res.FileName,
                    res.Role,
                    st,
                    cat,
                    null,
                    null,
                    res.SizeBytes,
                    0,
                    null,
                    null,
                    group.IsSkippedDuplicate ? group.SkipReason : group.BlockReason,
                    _clock.UtcNow));
            }
        }

        var job = new ImportJobRecord(
            request.Plan.JobId,
            library.Id,
            request.Plan.DeviceId,
            request.Plan.DeviceName,
            _clock.UtcNow,
            null,
            false,
            initialItems.Count,
            0,
            initialItems.Count(i => i.Status == JobItemStatus.SkippedDuplicate),
            0,
            initialItems.Count(i => i.Status == JobItemStatus.Failed));

        await _store.RecordImportJobStartAsync(job, initialItems, cancellationToken).ConfigureAwait(false);

        var itemMap = initialItems.ToDictionary(i => (i.GroupId, i.SourceKey));
        var completedCount = initialItems.Count(i => i.Status is JobItemStatus.SkippedDuplicate or JobItemStatus.Failed);
        var wasCancelled = false;
        long totalBytesCopiedSoFar = 0;
        var transferSw = Stopwatch.StartNew();

        try
        {
            foreach (var group in request.Plan.Items)
            {
                if (group.IsSkippedDuplicate || group.IsBlocked)
                {
                    continue;
                }

                cancellationToken.ThrowIfCancellationRequested();

                var outcome = await ProcessSingleGroupAsync(
                    library,
                    job.Id,
                    request.Plan.DeviceId,
                    vol,
                    stagingJobDir,
                    txDir,
                    group,
                    itemMap,
                    knownSources,
                    knownFiles,
                    () => initialItems.Count,
                    completedCount,
                    totalBytesCopiedSoFar,
                    transferSw,
                    phaseDescription: null,
                    currentFolderIndex: 0,
                    totalFolders: 0,
                    currentFolderName: null,
                    scannedObjects: 0,
                    totalDeviceObjects: 0,
                    waitIfPausedAsync: null,
                    progress,
                    cancellationToken).ConfigureAwait(false);

                completedCount = outcome.CompletedCount;
                totalBytesCopiedSoFar = outcome.TotalBytesCopiedSoFar;
            }
        }
        catch (OperationCanceledException)
        {
            wasCancelled = true;
            foreach (var kvp in itemMap.ToList())
            {
                if (kvp.Value.Status is JobItemStatus.Pending or JobItemStatus.InProgress)
                {
                    var cancelledItem = kvp.Value with
                    {
                        Status = JobItemStatus.Cancelled,
                        FailureCategory = FailureCategory.Cancelled,
                        ErrorMessage = "任务已取消",
                        UpdatedAtUtc = _clock.UtcNow
                    };
                    itemMap[kvp.Key] = cancelledItem;
                    await _store.UpdateImportItemAsync(cancelledItem, CancellationToken.None).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            TryDeleteEmptyDirectory(stagingJobDir);
        }

        var finalJob = job with
        {
            CompletedAtUtc = _clock.UtcNow,
            IsCancelled = wasCancelled,
            SucceededItems = itemMap.Values.Count(v => v.Status == JobItemStatus.Succeeded),
            SkippedDuplicateItems = itemMap.Values.Count(v => v.Status == JobItemStatus.SkippedDuplicate),
            AwaitingPartnerItems = itemMap.Values.Count(v => v.Status == JobItemStatus.AwaitingPartner),
            FailedItems = itemMap.Values.Count(v => v.Status == JobItemStatus.Failed)
        };

        await _store.CompleteImportJobAsync(finalJob, CancellationToken.None).ConfigureAwait(false);
        return finalJob;
    }

    public async Task<ImportJobRecord> RunStreamingImportAsync(
        LibraryRecord library,
        bool userConfirmedTargetDirectory,
        int? maxCandidates = null,
        Func<CancellationToken, Task>? waitIfPausedAsync = null,
        IProgress<ImportProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!userConfirmedTargetDirectory)
        {
            throw new InvalidOperationException("导入前必须由用户明确确认目标图库目录。");
        }

        var status = await _phoneSource.GetStatusAsync(cancellationToken).ConfigureAwait(false);
        if (!status.CanEnumerateMedia || status.DeviceId is null)
        {
            throw new InvalidOperationException(status.Message);
        }

        var vol = await _volumeMonitor.InspectAsync(library, cancellationToken).ConfigureAwait(false);
        if (vol.OnlineState == LibraryOnlineState.Offline)
        {
            throw new IOException($"目标图库目录离线或不可访问：{library.RootPath}");
        }

        if (!vol.IsWritable)
        {
            throw new UnauthorizedAccessException($"目标图库目录为只读状态，无法写入：{library.RootPath}");
        }

        // Only now (with user confirmation) initialize .local-photo-library & iPhone 原片
        var markerUuid = await _volumeMonitor.EnsureVolumeMarkerAsync(
            library.RootPath, library.VolumeMarkerUuid, cancellationToken).ConfigureAwait(false);
        if (library.VolumeMarkerUuid != markerUuid)
        {
            library = await _store.RegisterOrOpenLibraryAsync(library.RootPath, markerUuid, cancellationToken)
                .ConfigureAwait(false);
        }

        var jobId = ImportJobId.New();
        var deviceId = status.DeviceId.Value;
        var deviceName = status.FriendlyName ?? "iPhone";
        var metaRoot = Path.Combine(library.RootPath, ImportTargetPathPlanner.ManagedMetadataFolder);
        var stagingJobDir = Path.Combine(metaRoot, "staging", jobId.ToString());
        var txDir = Path.Combine(metaRoot, "transactions");
        var originalsRoot = Path.Combine(library.RootPath, ImportTargetPathPlanner.ManagedOriginalsRootFolder);
        Directory.CreateDirectory(stagingJobDir);
        Directory.CreateDirectory(txDir);
        Directory.CreateDirectory(originalsRoot);

        var knownFiles = (await _store.GetKnownFilesAsync(library.Id, cancellationToken).ConfigureAwait(false)).ToList();
        var knownSources = (await _store.GetKnownSourcesAsync(library.Id, deviceId, cancellationToken).ConfigureAwait(false)).ToList();

        var job = new ImportJobRecord(
            jobId,
            library.Id,
            deviceId,
            deviceName,
            _clock.UtcNow,
            null,
            false,
            0,
            0,
            0,
            0,
            0);
        await _store.RecordImportJobStartAsync(job, Array.Empty<ImportItemRecord>(), cancellationToken).ConfigureAwait(false);

        var itemMap = new Dictionary<(Guid, string), ImportItemRecord>();
        var totalDiscoveredItems = 0;
        var completedCount = 0;
        var scannedObjects = 0;
        var totalFolders = 0;
        var totalDeviceObjects = 0;
        var currentFolderIdx = 0;
        string? currentFolderName = null;
        long totalBytesCopiedSoFar = 0;
        var wasCancelled = false;
        var transferSw = Stopwatch.StartNew();

        var scanProgress = new Progress<string>(msg =>
        {
            progress?.Report(new ImportProgress(
                jobId,
                totalDiscoveredItems,
                completedCount,
                itemMap.Values.Count(v => v.Status == JobItemStatus.Succeeded),
                itemMap.Values.Count(v => v.Status == JobItemStatus.SkippedDuplicate),
                itemMap.Values.Count(v => v.Status == JobItemStatus.AwaitingPartner),
                itemMap.Values.Count(v => v.Status == JobItemStatus.Failed),
                CurrentFileName: null,
                CurrentFileBytesCopied: 0,
                CurrentFileTotalBytes: 0,
                PhaseDescription: msg,
                CurrentFolderIndex: currentFolderIdx,
                TotalFolders: totalFolders,
                CurrentFolderName: currentFolderName,
                ScannedObjects: scannedObjects,
                TotalDeviceObjects: totalDeviceObjects,
                TotalBytesCopiedSoFar: totalBytesCopiedSoFar,
                BytesPerSecond: ComputeBytesPerSecond(totalBytesCopiedSoFar, transferSw)));
        });

        async Task ProcessFolderBatchAsync(DeviceFolderBatch batch)
        {
            currentFolderIdx = batch.FolderIndex;
            totalFolders = batch.TotalFolders;
            totalDeviceObjects = batch.TotalDeviceObjects;
            currentFolderName = batch.FolderPath;
            scannedObjects += batch.RawObjectCount;

            if (batch.Candidates.Count == 0)
            {
                progress?.Report(new ImportProgress(
                    jobId,
                    totalDiscoveredItems,
                    completedCount,
                    itemMap.Values.Count(v => v.Status == JobItemStatus.Succeeded),
                    itemMap.Values.Count(v => v.Status == JobItemStatus.SkippedDuplicate),
                    itemMap.Values.Count(v => v.Status == JobItemStatus.AwaitingPartner),
                    itemMap.Values.Count(v => v.Status == JobItemStatus.Failed),
                    CurrentFileName: null,
                    CurrentFileBytesCopied: 0,
                    CurrentFileTotalBytes: 0,
                    PhaseDescription: $"目录 {currentFolderIdx}/{totalFolders} ({currentFolderName}) 无新增媒体",
                    CurrentFolderIndex: currentFolderIdx,
                    TotalFolders: totalFolders,
                    CurrentFolderName: currentFolderName,
                    ScannedObjects: scannedObjects,
                    TotalDeviceObjects: totalDeviceObjects,
                    TotalBytesCopiedSoFar: totalBytesCopiedSoFar,
                    BytesPerSecond: ComputeBytesPerSecond(totalBytesCopiedSoFar, transferSw)));
                return;
            }

            var planGroups = GroupAndEvaluateCandidates(batch.Candidates, knownSources, knownFiles);
            var batchItems = new List<ImportItemRecord>();
            foreach (var group in planGroups)
            {
                foreach (var res in group.Resources)
                {
                    var st = group.IsSkippedDuplicate
                        ? JobItemStatus.SkippedDuplicate
                        : group.IsBlocked
                            ? JobItemStatus.Failed
                            : JobItemStatus.Pending;

                    var cat = group.IsBlocked
                        ? (res.IsCloudOnlyOrUnreadable ? FailureCategory.CloudOnlyNotDownloaded : FailureCategory.Unknown)
                        : FailureCategory.None;

                    var itemRec = new ImportItemRecord(
                        Guid.NewGuid(),
                        jobId,
                        group.GroupId,
                        res.SourceKey,
                        res.FileName,
                        res.Role,
                        st,
                        cat,
                        null,
                        null,
                        res.SizeBytes,
                        0,
                        null,
                        null,
                        group.IsSkippedDuplicate ? group.SkipReason : group.BlockReason,
                        _clock.UtcNow);
                    itemMap[(group.GroupId, res.SourceKey)] = itemRec;
                    batchItems.Add(itemRec);
                    totalDiscoveredItems++;
                    if (st is JobItemStatus.SkippedDuplicate or JobItemStatus.Failed)
                    {
                        completedCount++;
                    }
                }
            }

            await _store.UpsertImportItemsAsync(library.Id, batchItems, cancellationToken).ConfigureAwait(false);

            foreach (var group in planGroups)
            {
                if (group.IsSkippedDuplicate || group.IsBlocked)
                {
                    continue;
                }

                if (waitIfPausedAsync is not null)
                {
                    await waitIfPausedAsync(cancellationToken).ConfigureAwait(false);
                }

                cancellationToken.ThrowIfCancellationRequested();

                var outcome = await ProcessSingleGroupAsync(
                    library,
                    jobId,
                    deviceId,
                    vol,
                    stagingJobDir,
                    txDir,
                    group,
                    itemMap,
                    knownSources,
                    knownFiles,
                    () => totalDiscoveredItems,
                    completedCount,
                    totalBytesCopiedSoFar,
                    transferSw,
                    phaseDescription: null,
                    currentFolderIndex: currentFolderIdx,
                    totalFolders: totalFolders,
                    currentFolderName: currentFolderName,
                    scannedObjects: scannedObjects,
                    totalDeviceObjects: totalDeviceObjects,
                    waitIfPausedAsync: waitIfPausedAsync,
                    progress,
                    cancellationToken).ConfigureAwait(false);

                completedCount = outcome.CompletedCount;
                totalBytesCopiedSoFar = outcome.TotalBytesCopiedSoFar;
            }

            // Checkpoint job summary after every folder so partial progress persists across disconnects/cancellations
            var checkpointJob = job with
            {
                TotalItems = totalDiscoveredItems,
                SucceededItems = itemMap.Values.Count(v => v.Status == JobItemStatus.Succeeded),
                SkippedDuplicateItems = itemMap.Values.Count(v => v.Status == JobItemStatus.SkippedDuplicate),
                AwaitingPartnerItems = itemMap.Values.Count(v => v.Status == JobItemStatus.AwaitingPartner),
                FailedItems = itemMap.Values.Count(v => v.Status == JobItemStatus.Failed)
            };
            await _store.CompleteImportJobAsync(checkpointJob, cancellationToken).ConfigureAwait(false);

            progress?.Report(new ImportProgress(
                jobId,
                totalDiscoveredItems,
                completedCount,
                checkpointJob.SucceededItems,
                checkpointJob.SkippedDuplicateItems,
                checkpointJob.AwaitingPartnerItems,
                checkpointJob.FailedItems,
                CurrentFileName: null,
                CurrentFileBytesCopied: 0,
                CurrentFileTotalBytes: 0,
                PhaseDescription: $"已完成目录 {currentFolderIdx}/{totalFolders} ({currentFolderName})",
                CurrentFolderIndex: currentFolderIdx,
                TotalFolders: totalFolders,
                CurrentFolderName: currentFolderName,
                ScannedObjects: scannedObjects,
                TotalDeviceObjects: totalDeviceObjects,
                TotalBytesCopiedSoFar: totalBytesCopiedSoFar,
                BytesPerSecond: ComputeBytesPerSecond(totalBytesCopiedSoFar, transferSw)));
        }

        try
        {
            if (_phoneSource is IFolderStreamingPhoneMediaSource streamingSource)
            {
                await foreach (var batch in streamingSource
                    .EnumerateByFolderAsync(maxCandidates, scanProgress, cancellationToken)
                    .ConfigureAwait(false))
                {
                    if (waitIfPausedAsync is not null)
                    {
                        await waitIfPausedAsync(cancellationToken).ConfigureAwait(false);
                    }

                    await ProcessFolderBatchAsync(batch).ConfigureAwait(false);
                }
            }
            else
            {
                // Fallback for non-streaming providers (e.g., SimulatedPhoneMediaSource or test doubles)
                var currentFolder = new List<DeviceMediaCandidate>();
                string? activeFolderHint = null;
                var emitted = 0;
                var folderCounter = 0;

                await foreach (var item in _phoneSource.EnumerateAsync(cancellationToken).ConfigureAwait(false))
                {
                    if (maxCandidates is { } limit && emitted >= limit)
                    {
                        var prevStem = currentFolder.Count > 0 ? Path.GetFileNameWithoutExtension(currentFolder[^1].FileName) : null;
                        var curStem = Path.GetFileNameWithoutExtension(item.FileName);
                        if (prevStem is null || !string.Equals(prevStem, curStem, StringComparison.OrdinalIgnoreCase))
                        {
                            break;
                        }
                    }

                    if (activeFolderHint is not null &&
                        !string.Equals(activeFolderHint, item.FolderHint, StringComparison.OrdinalIgnoreCase) &&
                        currentFolder.Count > 0)
                    {
                        folderCounter++;
                        await ProcessFolderBatchAsync(new DeviceFolderBatch(
                            folderCounter,
                            0,
                            0,
                            activeFolderHint,
                            currentFolder.Count,
                            currentFolder.ToList())).ConfigureAwait(false);
                        currentFolder.Clear();
                    }

                    activeFolderHint = item.FolderHint;
                    currentFolder.Add(item);
                    emitted++;
                }

                if (currentFolder.Count > 0)
                {
                    folderCounter++;
                    await ProcessFolderBatchAsync(new DeviceFolderBatch(
                        folderCounter,
                        folderCounter,
                        emitted,
                        activeFolderHint ?? string.Empty,
                        currentFolder.Count,
                        currentFolder)).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            wasCancelled = true;
            foreach (var kvp in itemMap.ToList())
            {
                if (kvp.Value.Status is JobItemStatus.Pending or JobItemStatus.InProgress)
                {
                    var cancelledItem = kvp.Value with
                    {
                        Status = JobItemStatus.Cancelled,
                        FailureCategory = FailureCategory.Cancelled,
                        ErrorMessage = "任务已取消",
                        UpdatedAtUtc = _clock.UtcNow
                    };
                    itemMap[kvp.Key] = cancelledItem;
                    await _store.UpdateImportItemAsync(cancelledItem, CancellationToken.None).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            TryDeleteEmptyDirectory(stagingJobDir);
        }

        var finalJob = job with
        {
            CompletedAtUtc = _clock.UtcNow,
            IsCancelled = wasCancelled,
            TotalItems = totalDiscoveredItems,
            SucceededItems = itemMap.Values.Count(v => v.Status == JobItemStatus.Succeeded),
            SkippedDuplicateItems = itemMap.Values.Count(v => v.Status == JobItemStatus.SkippedDuplicate),
            AwaitingPartnerItems = itemMap.Values.Count(v => v.Status == JobItemStatus.AwaitingPartner),
            FailedItems = itemMap.Values.Count(v => v.Status == JobItemStatus.Failed)
        };

        await _store.CompleteImportJobAsync(finalJob, CancellationToken.None).ConfigureAwait(false);
        return finalJob;
    }

    private async Task<(int CompletedCount, long TotalBytesCopiedSoFar)> ProcessSingleGroupAsync(
        LibraryRecord library,
        ImportJobId jobId,
        DeviceId deviceId,
        VolumeStatusInfo vol,
        string stagingJobDir,
        string txDir,
        ImportPlanItem group,
        Dictionary<(Guid, string), ImportItemRecord> itemMap,
        List<KnownSourceIndexEntry> knownSources,
        List<KnownLibraryFileEntry> knownFiles,
        Func<int> getTotalItems,
        int completedCount,
        long totalBytesCopiedSoFar,
        Stopwatch transferSw,
        string? phaseDescription,
        int currentFolderIndex,
        int totalFolders,
        string? currentFolderName,
        int scannedObjects,
        int totalDeviceObjects,
        Func<CancellationToken, Task>? waitIfPausedAsync,
        IProgress<ImportProgress>? progress,
        CancellationToken cancellationToken)
    {
        // Pre-check FAT32 single file limit
        if (vol.SingleFileLimitBytes is { } limit && group.Resources.Any(r => r.SizeBytes > limit))
        {
            foreach (var res in group.Resources)
            {
                var failedItem = itemMap[(group.GroupId, res.SourceKey)] with
                {
                    Status = JobItemStatus.Failed,
                    FailureCategory = FailureCategory.FileSystemLimitExceeded,
                    ErrorMessage = $"文件 {res.FileName} 超过 {vol.FileSystemFormat} 单文件 4 GiB 上限",
                    UpdatedAtUtc = _clock.UtcNow
                };
                itemMap[(group.GroupId, res.SourceKey)] = failedItem;
                await _store.UpdateImportItemAsync(failedItem, cancellationToken).ConfigureAwait(false);
                completedCount++;
            }
            return (completedCount, totalBytesCopiedSoFar);
        }

        // Pre-check available disk space before staging this group
        var groupBytes = group.Resources.Sum(r => Math.Max(0, r.SizeBytes));
        if (vol.AvailableFreeBytes is { } freeBytes &&
            freeBytes < totalBytesCopiedSoFar + groupBytes + (16L * 1024 * 1024))
        {
            var latestVol = await _volumeMonitor.InspectAsync(library, cancellationToken).ConfigureAwait(false);
            if (latestVol.AvailableFreeBytes is { } latestFree &&
                latestFree < groupBytes + (16L * 1024 * 1024))
            {
                foreach (var res in group.Resources)
                {
                    var failedItem = itemMap[(group.GroupId, res.SourceKey)] with
                    {
                        Status = JobItemStatus.Failed,
                        FailureCategory = FailureCategory.InsufficientDiskSpace,
                        ErrorMessage = $"目标磁盘可用空间不足（需要至少 {groupBytes / (1024.0 * 1024.0):F1} MB，剩余 {latestFree / (1024.0 * 1024.0):F1} MB）",
                        UpdatedAtUtc = _clock.UtcNow
                    };
                    itemMap[(group.GroupId, res.SourceKey)] = failedItem;
                    await _store.UpdateImportItemAsync(failedItem, cancellationToken).ConfigureAwait(false);
                    completedCount++;
                }
                return (completedCount, totalBytesCopiedSoFar);
            }
        }

        // Stage all resources for this group
        var stagedResources = new List<(DeviceMediaCandidate Candidate, ImportItemRecord Item, string StagingAbsPath, string StagingRelPath, string Sha256, long Bytes)>();
        var duplicateResources = new List<(DeviceMediaCandidate Candidate, ImportItemRecord Item, string Reason, AssetId? MatchedAssetId, AssetFileId? MatchedAssetFileId)>();
        var failedResources = new List<(DeviceMediaCandidate Candidate, ImportItemRecord Item, FailureCategory Category, string Error)>();

        foreach (var res in group.Resources)
        {
            if (waitIfPausedAsync is not null)
            {
                await waitIfPausedAsync(cancellationToken).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();

            var currentItem = itemMap[(group.GroupId, res.SourceKey)] with
            {
                Status = JobItemStatus.InProgress,
                UpdatedAtUtc = _clock.UtcNow
            };
            itemMap[(group.GroupId, res.SourceKey)] = currentItem;

            var partFileName = $"{currentItem.Id:N}_{ImportTargetPathPlanner.SanitizeFileName(res.FileName)}.part";
            var partFullPath = Path.Combine(stagingJobDir, partFileName);
            var partRelPath = NormalizeRel(Path.GetRelativePath(library.RootPath, partFullPath));

            try
            {
                await using var sourceStream = await _phoneSource.OpenReadAsync(res.ResourceId, cancellationToken)
                    .ConfigureAwait(false);

                long bytesCopied;
                string sha256;
                long lastReportedBytes = 0;
                await using (var destStream = new FileStream(
                    partFullPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    StreamingHasher.DefaultBufferSize,
                    useAsync: true))
                {
                    (bytesCopied, sha256) = await StreamingHasher.CopyAndHashAsync(
                        sourceStream,
                        destStream,
                        copied =>
                        {
                            var delta = copied - lastReportedBytes;
                            if (delta > 0)
                            {
                                totalBytesCopiedSoFar += delta;
                                lastReportedBytes = copied;
                            }

                            if (waitIfPausedAsync is not null)
                            {
                                waitIfPausedAsync(cancellationToken).GetAwaiter().GetResult();
                            }

                            progress?.Report(new ImportProgress(
                                jobId,
                                getTotalItems(),
                                completedCount,
                                itemMap.Values.Count(v => v.Status == JobItemStatus.Succeeded),
                                itemMap.Values.Count(v => v.Status == JobItemStatus.SkippedDuplicate),
                                itemMap.Values.Count(v => v.Status == JobItemStatus.AwaitingPartner),
                                itemMap.Values.Count(v => v.Status == JobItemStatus.Failed),
                                res.FileName,
                                copied,
                                res.SizeBytes,
                                PhaseDescription: phaseDescription,
                                CurrentFolderIndex: currentFolderIndex,
                                TotalFolders: totalFolders,
                                CurrentFolderName: currentFolderName,
                                ScannedObjects: scannedObjects,
                                TotalDeviceObjects: totalDeviceObjects,
                                TotalBytesCopiedSoFar: totalBytesCopiedSoFar,
                                BytesPerSecond: ComputeBytesPerSecond(totalBytesCopiedSoFar, transferSw)));
                        },
                        cancellationToken).ConfigureAwait(false);
                }

                if (bytesCopied <= 0 || (res.SizeBytes > 0 && bytesCopied != res.SizeBytes))
                {
                    TryDeleteFile(partFullPath);
                    var msg = bytesCopied <= 0
                        ? "读取到 0 字节（手机可能已锁屏或断开连接）"
                        : $"读取字节数与设备报告大小不一致（期望 {res.SizeBytes}，实际 {bytesCopied}）。若 iPhone「设置 → 照片 → 传输到 Mac 或 PC」设为「自动」，iOS 会在传输时实时转码导致大小变化且丢失原片，请改为「保留原片」后重新插拔手机重试。";
                    failedResources.Add((res, currentItem, FailureCategory.ChecksumMismatch, msg));
                    continue;
                }

                // Lazily backfill SHA-256 for any same-size local files lacking hash (e.g., scanned after folder move/fresh PC)
                for (var k = 0; k < knownFiles.Count; k++)
                {
                    var kf = knownFiles[k];
                    if (kf.SizeBytes != bytesCopied || !string.IsNullOrWhiteSpace(kf.ContentSha256))
                    {
                        continue;
                    }

                    var localAbs = Path.Combine(library.RootPath, kf.RelativePath);
                    if (!File.Exists(localAbs))
                    {
                        continue;
                    }

                    var localInfo = new FileInfo(localAbs);
                    if (localInfo.Length != bytesCopied)
                    {
                        continue;
                    }

                    var (_, localSha) = await StreamingHasher.ComputeSha256Async(localAbs, cancellationToken)
                        .ConfigureAwait(false);
                    knownFiles[k] = kf with { ContentSha256 = localSha };
                    await _store.UpdateAssetFileSha256Async(library.Id, kf.FileId, localSha, cancellationToken)
                        .ConfigureAwait(false);
                }

                // Authoritative SHA-256 deduplication check before committing
                var dedup = DeduplicationEvaluator.Evaluate(res with { SizeBytes = bytesCopied }, sha256, knownSources, knownFiles);
                if (dedup.IsDuplicate)
                {
                    TryDeleteFile(partFullPath);
                    // Self-heal stable source link so future reconnects skip at 0 bytes without re-reading over USB
                    if (dedup.MatchedAssetFileId is { } matchedFileId && dedup.MatchedAssetId is { } matchedAssetId)
                    {
                        var deviceMod = res.ModifiedUtc ?? res.CaptureTimeUtc;
                        await _store.RecordVerifiedSourceLinkAsync(
                            library.Id,
                            deviceId,
                            res.SourceKey,
                            matchedFileId,
                            matchedAssetId,
                            res.FileName,
                            bytesCopied,
                            deviceMod,
                            cancellationToken).ConfigureAwait(false);
                        knownSources.Add(new KnownSourceIndexEntry(res.SourceKey, bytesCopied, sha256, matchedAssetId));
                    }

                    duplicateResources.Add((res, currentItem, dedup.Reason, dedup.MatchedAssetId, dedup.MatchedAssetFileId));
                    continue;
                }

                stagedResources.Add((res, currentItem, partFullPath, partRelPath, sha256, bytesCopied));
            }
            catch (OperationCanceledException)
            {
                TryDeleteFile(partFullPath);
                throw;
            }
            catch (IOException ex)
            {
                TryDeleteFile(partFullPath);
                var category = IsDiskFull(ex) ? FailureCategory.InsufficientDiskSpace : FailureCategory.DeviceDisconnected;
                failedResources.Add((res, currentItem, category, ex.Message));
            }
            catch (Exception ex)
            {
                TryDeleteFile(partFullPath);
                failedResources.Add((res, currentItem, FailureCategory.Unknown, ex.Message));
            }
        }

        // Commit group atomically ONLY if all required resources in group succeeded (or all were duplicates)
        if (failedResources.Count == 0 && duplicateResources.Count == group.Resources.Count)
        {
            foreach (var (res, item, reason, _, _) in duplicateResources)
            {
                var skipped = item with
                {
                    Status = JobItemStatus.SkippedDuplicate,
                    ErrorMessage = reason,
                    UpdatedAtUtc = _clock.UtcNow
                };
                itemMap[(group.GroupId, res.SourceKey)] = skipped;
                await _store.UpdateImportItemAsync(skipped, cancellationToken).ConfigureAwait(false);
                completedCount++;
            }
            return (completedCount, totalBytesCopiedSoFar);
        }

        var isCompleteGroup = failedResources.Count == 0 &&
                              duplicateResources.Count == 0 &&
                              stagedResources.Count == group.Resources.Count;

        if (!isCompleteGroup)
        {
            // Clean up partial staged files for incomplete Live Photo group so we never commit an incomplete pair!
            foreach (var staged in stagedResources)
            {
                TryDeleteFile(staged.StagingAbsPath);
                var partnerStatus = group.PlannedKind == AssetKind.LivePhoto
                    ? JobItemStatus.AwaitingPartner
                    : JobItemStatus.Failed;
                var updated = staged.Item with
                {
                    Status = partnerStatus,
                    FailureCategory = FailureCategory.DeviceDisconnected,
                    ErrorMessage = "同组配对资源未完整复制，已取消提交以避免产生残缺实况，请重试",
                    UpdatedAtUtc = _clock.UtcNow
                };
                itemMap[(group.GroupId, staged.Candidate.SourceKey)] = updated;
                await _store.UpdateImportItemAsync(updated, cancellationToken).ConfigureAwait(false);
                completedCount++;
            }

            foreach (var (res, item, reason, _, _) in duplicateResources)
            {
                var skipped = item with
                {
                    Status = JobItemStatus.SkippedDuplicate,
                    ErrorMessage = reason,
                    UpdatedAtUtc = _clock.UtcNow
                };
                itemMap[(group.GroupId, res.SourceKey)] = skipped;
                await _store.UpdateImportItemAsync(skipped, cancellationToken).ConfigureAwait(false);
                completedCount++;
            }

            foreach (var (res, item, cat, err) in failedResources)
            {
                var failed = item with
                {
                    Status = JobItemStatus.Failed,
                    FailureCategory = cat,
                    ErrorMessage = err,
                    UpdatedAtUtc = _clock.UtcNow
                };
                itemMap[(group.GroupId, res.SourceKey)] = failed;
                await _store.UpdateImportItemAsync(failed, cancellationToken).ConfigureAwait(false);
                completedCount++;
            }

            return (completedCount, totalBytesCopiedSoFar);
        }

        // Complete group: inspect staged metadata, write GroupCommitJournal, move to target, commit SQLite
        var committedAssetId = AssetId.New();
        var groupMetaList = new List<(
            DeviceMediaCandidate Candidate,
            ImportItemRecord Item,
            string StagingAbsPath,
            string StagingRelPath,
            string Sha256,
            long Bytes,
            SniffedMediaInfo Sniffed,
            MediaMetadata Metadata)>();

        foreach (var staged in stagedResources)
        {
            var header = ReadHeader(staged.StagingAbsPath);
            var sniffed = MediaTypeSniffer.Sniff(staged.Candidate.FileName, header);
            var meta = await _metadataReader.ReadMetadataAsync(staged.StagingAbsPath, sniffed, cancellationToken)
                .ConfigureAwait(false);
            groupMetaList.Add((staged.Candidate, staged.Item, staged.StagingAbsPath, staged.StagingRelPath,
                staged.Sha256, staged.Bytes, sniffed, meta));
        }

        var primaryEntry = groupMetaList.FirstOrDefault(e => e.Candidate.Role == FileRole.Photo);
        if (primaryEntry.Candidate is null)
        {
            primaryEntry = groupMetaList[0];
        }

        var resolvedTime = CaptureTimeResolver.Resolve(
            primaryEntry.Metadata.CaptureTimeSource == CaptureTimeSource.ExifDateTimeOriginal ? primaryEntry.Metadata.CaptureTimeUtc : null,
            primaryEntry.Metadata.CaptureTimeSource == CaptureTimeSource.QuickTimeCreationDate ? primaryEntry.Metadata.CaptureTimeUtc : null,
            primaryEntry.Candidate.CaptureTimeUtc ?? primaryEntry.Candidate.ModifiedUtc ?? _clock.UtcNow,
            primaryEntry.Metadata.CaptureOffsetMinutes);

        var targetRelDir = ImportTargetPathPlanner.PlanRelativeDirectory(resolvedTime.CaptureSortTimeUtc, committedAssetId);
        var plannedInGroup = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var journalEntries = new List<GroupCommitFileEntry>();

        foreach (var entry in groupMetaList)
        {
            var targetRel = ImportTargetPathPlanner.PlanNonOverwritingRelativePath(
                targetRelDir,
                entry.Candidate.FileName,
                rel =>
                {
                    var normalized = NormalizeRel(rel);
                    if (plannedInGroup.Contains(normalized)) return true;
                    var abs = Path.Combine(library.RootPath, normalized);
                    return File.Exists(abs);
                });

            var normalizedTargetRel = NormalizeRel(targetRel);
            plannedInGroup.Add(normalizedTargetRel);

            journalEntries.Add(new GroupCommitFileEntry(
                entry.Item.Id,
                entry.Candidate.SourceKey,
                entry.Candidate.Role,
                entry.Candidate.FileName,
                entry.StagingRelPath,
                normalizedTargetRel,
                entry.Bytes,
                entry.Sha256,
                resolvedTime.CaptureSortTimeUtc,
                resolvedTime.CaptureOffsetMinutes,
                resolvedTime.Source,
                entry.Metadata.AppleContentIdentifier ?? entry.Candidate.AppleContentIdentifier,
                entry.Metadata.Width,
                entry.Metadata.Height,
                entry.Metadata.DurationSeconds,
                entry.Candidate.ModifiedUtc ?? entry.Candidate.CaptureTimeUtc));
        }

        var journal = new GroupCommitJournal(
            group.GroupId,
            jobId,
            library.Id,
            group.PlannedKind,
            _clock.UtcNow,
            journalEntries,
            FilesMovedToTarget: false,
            DatabaseCommitted: false);

        var journalPath = Path.Combine(txDir, $"{group.GroupId:N}.json");
        await AtomicJsonSettingsStore.WriteJsonAtomicallyAsync(journalPath, journal, cancellationToken)
            .ConfigureAwait(false);

        // Move staged files to final paths on same volume (never overwrite)
        foreach (var je in journalEntries)
        {
            var srcAbs = Path.Combine(library.RootPath, je.StagingRelativePath);
            var dstAbs = Path.Combine(library.RootPath, je.TargetRelativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(dstAbs)!);
            File.Move(srcAbs, dstAbs, overwrite: false);
        }

        journal = journal with { FilesMovedToTarget = true };
        await AtomicJsonSettingsStore.WriteJsonAtomicallyAsync(journalPath, journal, cancellationToken)
            .ConfigureAwait(false);

        await CommitJournalToStoreAsync(library, deviceId, journal, committedAssetId, itemMap, cancellationToken)
            .ConfigureAwait(false);

        // Update local dedup caches for remainder of this batch
        foreach (var je in journalEntries)
        {
            knownFiles.Add(new KnownLibraryFileEntry(
                AssetFileId.New(), committedAssetId, je.TargetRelativePath, je.FileName, je.SizeBytes, je.Sha256));
            knownSources.Add(new KnownSourceIndexEntry(je.SourceKey, je.SizeBytes, je.Sha256, committedAssetId));
            completedCount++;
        }

        TryDeleteFile(journalPath);

        progress?.Report(new ImportProgress(
            jobId,
            getTotalItems(),
            completedCount,
            itemMap.Values.Count(v => v.Status == JobItemStatus.Succeeded),
            itemMap.Values.Count(v => v.Status == JobItemStatus.SkippedDuplicate),
            itemMap.Values.Count(v => v.Status == JobItemStatus.AwaitingPartner),
            itemMap.Values.Count(v => v.Status == JobItemStatus.Failed),
            primaryEntry.Candidate.FileName,
            primaryEntry.Bytes,
            primaryEntry.Bytes,
            PhaseDescription: phaseDescription,
            CurrentFolderIndex: currentFolderIndex,
            TotalFolders: totalFolders,
            CurrentFolderName: currentFolderName,
            ScannedObjects: scannedObjects,
            TotalDeviceObjects: totalDeviceObjects,
            TotalBytesCopiedSoFar: totalBytesCopiedSoFar,
            BytesPerSecond: ComputeBytesPerSecond(totalBytesCopiedSoFar, transferSw)));

        return (completedCount, totalBytesCopiedSoFar);
    }

    private static double ComputeBytesPerSecond(long totalBytes, Stopwatch sw)
    {
        var secs = sw.Elapsed.TotalSeconds;
        return secs > 0.05 ? totalBytes / secs : 0;
    }

    public async Task<ImportJobRecord> RetryFailedItemsAsync(
        LibraryRecord library,
        ImportJobId jobId,
        IProgress<ImportProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var previousItems = await _store.ListImportItemsAsync(jobId, cancellationToken).ConfigureAwait(false);
        var retryKeys = previousItems
            .Where(i => i.Status is JobItemStatus.Failed or JobItemStatus.AwaitingPartner or JobItemStatus.Cancelled)
            .Select(i => i.SourceKey)
            .ToHashSet(StringComparer.Ordinal);

        var fullPlan = await BuildPlanAsync(library, cancellationToken: cancellationToken).ConfigureAwait(false);
        var filteredItems = fullPlan.PlanItemsFiltered(retryKeys);
        var retryPlan = fullPlan with
        {
            JobId = ImportJobId.New(),
            Items = filteredItems,
            TotalBytesToCopy = filteredItems
                .Where(i => !i.IsSkippedDuplicate && !i.IsBlocked)
                .SelectMany(i => i.Resources)
                .Sum(r => Math.Max(0, r.SizeBytes))
        };

        return await StartAsync(
            new ImportRequest(library.Id, retryPlan, UserConfirmedTargetDirectory: true),
            progress,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<TransactionRecoveryReport> RecoverInterruptedTransactionsAsync(
        LibraryRecord library,
        CancellationToken cancellationToken = default)
    {
        var metaRoot = Path.Combine(library.RootPath, ImportTargetPathPlanner.ManagedMetadataFolder);
        if (!Directory.Exists(metaRoot))
        {
            return new TransactionRecoveryReport(0, 0, 0, Array.Empty<string>());
        }

        var txDir = Path.Combine(metaRoot, "transactions");
        var stagingDir = Path.Combine(metaRoot, "staging");
        var resumed = 0;
        var cleaned = 0;
        var failed = 0;
        var messages = new List<string>();

        if (Directory.Exists(txDir))
        {
            foreach (var journalFile in Directory.GetFiles(txDir, "*.json"))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var json = await File.ReadAllTextAsync(journalFile, cancellationToken).ConfigureAwait(false);
                    var journal = JsonSerializer.Deserialize<GroupCommitJournal>(json, JsonOptions);
                    if (journal is null || journal.Files.Count == 0)
                    {
                        TryDeleteFile(journalFile);
                        cleaned++;
                        continue;
                    }

                    // Verify actual files on disk rather than blindly trusting flags
                    var allAtTargetValid = true;
                    foreach (var f in journal.Files)
                    {
                        var targetAbs = Path.Combine(library.RootPath, f.TargetRelativePath);
                        if (!await VerifyFileOnDiskAsync(targetAbs, f.SizeBytes, f.Sha256, cancellationToken).ConfigureAwait(false))
                        {
                            allAtTargetValid = false;
                            break;
                        }
                    }

                    if (!allAtTargetValid)
                    {
                        var allAtStagingValid = true;
                        foreach (var f in journal.Files)
                        {
                            var stageAbs = Path.Combine(library.RootPath, f.StagingRelativePath);
                            if (!await VerifyFileOnDiskAsync(stageAbs, f.SizeBytes, f.Sha256, cancellationToken).ConfigureAwait(false))
                            {
                                allAtStagingValid = false;
                                break;
                            }
                        }

                        if (!allAtStagingValid)
                        {
                            foreach (var f in journal.Files)
                            {
                                TryDeleteFile(Path.Combine(library.RootPath, f.StagingRelativePath));
                            }
                            TryDeleteFile(journalFile);
                            cleaned++;
                            messages.Add($"清理未完整组事务 {journal.GroupId:N}");
                            continue;
                        }

                        // Move verified staged files to non-overwriting target paths
                        var updatedFiles = new List<GroupCommitFileEntry>();
                        foreach (var f in journal.Files)
                        {
                            var stageAbs = Path.Combine(library.RootPath, f.StagingRelativePath);
                            var targetAbs = Path.Combine(library.RootPath, f.TargetRelativePath);
                            var finalRel = f.TargetRelativePath;
                            if (File.Exists(targetAbs))
                            {
                                var dirRel = NormalizeRel(Path.GetDirectoryName(f.TargetRelativePath) ?? string.Empty);
                                finalRel = NormalizeRel(ImportTargetPathPlanner.PlanNonOverwritingRelativePath(
                                    dirRel,
                                    f.FileName,
                                    rel => File.Exists(Path.Combine(library.RootPath, rel))));
                                targetAbs = Path.Combine(library.RootPath, finalRel);
                            }

                            Directory.CreateDirectory(Path.GetDirectoryName(targetAbs)!);
                            File.Move(stageAbs, targetAbs, overwrite: false);
                            updatedFiles.Add(f with { TargetRelativePath = finalRel });
                        }

                        journal = journal with { Files = updatedFiles, FilesMovedToTarget = true };
                    }

                    var itemMap = new Dictionary<(Guid, string), ImportItemRecord>();
                    var jobs = await _store.ListImportJobsAsync(library.Id, cancellationToken).ConfigureAwait(false);
                    var matchingJob = jobs.FirstOrDefault(j => j.Id == journal.JobId);
                    var deviceId = matchingJob?.DeviceId ?? new DeviceId("recovered");
                    if (matchingJob is not null)
                    {
                        var items = await _store.ListImportItemsAsync(matchingJob.Id, cancellationToken).ConfigureAwait(false);
                        foreach (var it in items)
                        {
                            itemMap[(it.GroupId, it.SourceKey)] = it;
                        }
                    }

                    await CommitJournalToStoreAsync(library, deviceId, journal, AssetId.New(), itemMap, cancellationToken)
                        .ConfigureAwait(false);

                    TryDeleteFile(journalFile);
                    resumed++;
                    messages.Add($"已恢复并提交组 {journal.GroupId:N}");
                }
                catch (Exception ex)
                {
                    failed++;
                    _logger.LogWarning(ex, "恢复事务清单失败: {Path}", journalFile);
                    messages.Add($"恢复事务 {Path.GetFileName(journalFile)} 失败: {ex.Message}");
                }
            }
        }

        // Remove any orphaned .part files left from crashes without a valid journal
        if (Directory.Exists(stagingDir))
        {
            foreach (var partFile in Directory.GetFiles(stagingDir, "*.part", SearchOption.AllDirectories))
            {
                TryDeleteFile(partFile);
                cleaned++;
            }
        }

        return new TransactionRecoveryReport(resumed, cleaned, failed, messages);
    }

    private async Task CommitJournalToStoreAsync(
        LibraryRecord library,
        DeviceId deviceId,
        GroupCommitJournal journal,
        AssetId assetId,
        Dictionary<(Guid, string), ImportItemRecord> itemMap,
        CancellationToken cancellationToken)
    {
        var primary = journal.Files.FirstOrDefault(f => f.Role == FileRole.Photo) ?? journal.Files[0];
        var pairedVideo = journal.Files.FirstOrDefault(f => f.Role == FileRole.PairedVideo);
        var targetFolderRel = NormalizeRel(Path.GetDirectoryName(primary.TargetRelativePath) ?? string.Empty);

        var asset = new AssetRecord(
            assetId,
            library.Id,
            journal.PlannedKind,
            journal.PlannedKind == AssetKind.LivePhoto
                ? PairingConfidence.AppleContentIdentifier
                : PairingConfidence.NotApplicable,
            primary.CaptureTimeUtc,
            primary.CaptureOffsetMinutes,
            primary.CaptureTimeSource,
            primary.Width,
            primary.Height,
            pairedVideo?.DurationSeconds ?? primary.DurationSeconds,
            targetFolderRel,
            primary.FileName,
            _clock.UtcNow);

        var assetFiles = new List<AssetFileRecord>();
        var sourceLinks = new List<(string, AssetFileId, string, long, DateTimeOffset?)>();
        var updatedItems = new List<ImportItemRecord>();

        foreach (var je in journal.Files)
        {
            var abs = Path.Combine(library.RootPath, je.TargetRelativePath);
            var modUtc = File.Exists(abs)
                ? new DateTimeOffset(File.GetLastWriteTimeUtc(abs), TimeSpan.Zero)
                : _clock.UtcNow;

            var afId = AssetFileId.New();
            var sniffed = MediaTypeSniffer.Sniff(je.FileName, ReadHeader(abs));
            assetFiles.Add(new AssetFileRecord(
                afId,
                assetId,
                library.Id,
                je.Role,
                je.TargetRelativePath,
                je.FileName,
                je.SizeBytes,
                modUtc,
                $"{je.SizeBytes}:{modUtc.UtcTicks}",
                je.Sha256,
                je.AppleContentIdentifier,
                sniffed.FormatName,
                IsImportedByApp: true,
                DecodeFailureKind.None));

            sourceLinks.Add((je.SourceKey, afId, je.FileName, je.SizeBytes, je.DeviceModifiedUtc ?? modUtc));

            if (itemMap.TryGetValue((journal.GroupId, je.SourceKey), out var existingItem))
            {
                var doneItem = existingItem with
                {
                    Status = JobItemStatus.Succeeded,
                    FailureCategory = FailureCategory.None,
                    TargetRelativePath = je.TargetRelativePath,
                    StagingRelativePath = je.StagingRelativePath,
                    CopiedSizeBytes = je.SizeBytes,
                    ComputedSha256 = je.Sha256,
                    CommittedAssetId = assetId,
                    ErrorMessage = null,
                    UpdatedAtUtc = _clock.UtcNow
                };
                itemMap[(journal.GroupId, je.SourceKey)] = doneItem;
                updatedItems.Add(doneItem);
            }
        }

        await _store.RegisterImportedGroupAsync(
            library.Id,
            deviceId,
            asset,
            assetFiles,
            sourceLinks,
            updatedItems,
            cancellationToken).ConfigureAwait(false);
    }

    private static IReadOnlyList<ImportPlanItem> GroupAndEvaluateCandidates(
        IReadOnlyList<DeviceMediaCandidate> candidates,
        IReadOnlyList<KnownSourceIndexEntry> knownSources,
        IReadOnlyList<KnownLibraryFileEntry> knownFiles)
    {
        var results = new List<ImportPlanItem>();
        var groupedByFolder = candidates.GroupBy(c => c.FolderHint, StringComparer.OrdinalIgnoreCase);

        foreach (var folderGroup in groupedByFolder)
        {
            var stills = folderGroup.Where(c => c.Role == FileRole.Photo).ToList();
            var movs = folderGroup.Where(c => c.Role is FileRole.Video or FileRole.PairedVideo &&
                                              string.Equals(Path.GetExtension(c.FileName), ".mov", StringComparison.OrdinalIgnoreCase)).ToList();
            var otherVideos = folderGroup.Where(c => c.Role is FileRole.Video or FileRole.PairedVideo &&
                                                     !string.Equals(Path.GetExtension(c.FileName), ".mov", StringComparison.OrdinalIgnoreCase)).ToList();

            var usedStills = new HashSet<string>(StringComparer.Ordinal);
            var usedMovs = new HashSet<string>(StringComparer.Ordinal);

            // 1. Pair by AppleContentIdentifier
            var stillsByCid = stills
                .Where(s => !string.IsNullOrWhiteSpace(s.AppleContentIdentifier))
                .GroupBy(s => s.AppleContentIdentifier!.Trim(), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

            var movsByCid = movs
                .Where(m => !string.IsNullOrWhiteSpace(m.AppleContentIdentifier))
                .GroupBy(m => m.AppleContentIdentifier!.Trim(), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

            foreach (var (cid, sList) in stillsByCid)
            {
                if (!movsByCid.TryGetValue(cid, out var mList)) continue;
                if (sList.Count == 1 && mList.Count == 1)
                {
                    var s = sList[0];
                    var m = mList[0] with { Role = FileRole.PairedVideo };
                    usedStills.Add(s.SourceKey);
                    usedMovs.Add(m.SourceKey);
                    results.Add(CreatePlanItem(AssetKind.LivePhoto, [s, m], knownSources, knownFiles));
                }
            }

            // 2. Pair remaining by stem
            var remStillsByStem = stills
                .Where(s => !usedStills.Contains(s.SourceKey))
                .GroupBy(s => Path.GetFileNameWithoutExtension(s.FileName), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

            var remMovsByStem = movs
                .Where(m => !usedMovs.Contains(m.SourceKey))
                .GroupBy(m => Path.GetFileNameWithoutExtension(m.FileName), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

            foreach (var (stem, sList) in remStillsByStem)
            {
                if (!remMovsByStem.TryGetValue(stem, out var mList)) continue;
                if (sList.Count != 1 || mList.Count != 1) continue;

                var s = sList[0];
                var m = mList[0] with { Role = FileRole.PairedVideo };
                var scid = s.AppleContentIdentifier?.Trim();
                var mcid = m.AppleContentIdentifier?.Trim();
                if (!string.IsNullOrEmpty(scid) && !string.IsNullOrEmpty(mcid) &&
                    !string.Equals(scid, mcid, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                usedStills.Add(s.SourceKey);
                usedMovs.Add(m.SourceKey);
                results.Add(CreatePlanItem(AssetKind.LivePhoto, [s, m], knownSources, knownFiles));
            }

            foreach (var s in stills.Where(x => !usedStills.Contains(x.SourceKey)))
            {
                results.Add(CreatePlanItem(AssetKind.Still, [s], knownSources, knownFiles));
            }

            foreach (var m in movs.Where(x => !usedMovs.Contains(x.SourceKey)))
            {
                results.Add(CreatePlanItem(AssetKind.Video, [m], knownSources, knownFiles));
            }

            foreach (var v in otherVideos)
            {
                results.Add(CreatePlanItem(AssetKind.Video, [v], knownSources, knownFiles));
            }
        }

        return results;
    }

    private static ImportPlanItem CreatePlanItem(
        AssetKind kind,
        IReadOnlyList<DeviceMediaCandidate> resources,
        IReadOnlyList<KnownSourceIndexEntry> knownSources,
        IReadOnlyList<KnownLibraryFileEntry> knownFiles)
    {
        var unreadable = resources.FirstOrDefault(r => r.IsCloudOnlyOrUnreadable || r.SizeBytes <= 0);
        if (unreadable is not null)
        {
            return new ImportPlanItem(
                Guid.NewGuid(),
                kind,
                resources,
                IsSkippedDuplicate: false,
                SkipReason: null,
                IsBlocked: true,
                BlockReason: unreadable.UnreadableReason ?? $"资源 {unreadable.FileName} 不可读取或仅存在于 iCloud");
        }

        var decisions = resources
            .Select(r => DeduplicationEvaluator.Evaluate(r, null, knownSources, knownFiles))
            .ToList();

        var allDuplicate = decisions.All(d => d.IsDuplicate && !d.RequiresContentHashCheck);
        return new ImportPlanItem(
            Guid.NewGuid(),
            kind,
            resources,
            IsSkippedDuplicate: allDuplicate,
            SkipReason: allDuplicate ? decisions[0].Reason : null,
            IsBlocked: false,
            BlockReason: null);
    }

    private static async Task<bool> VerifyFileOnDiskAsync(
        string absPath,
        long expectedBytes,
        string expectedSha256,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(absPath)) return false;
        var info = new FileInfo(absPath);
        if (info.Length != expectedBytes || info.Length <= 0) return false;
        var (_, sha) = await StreamingHasher.ComputeSha256Async(absPath, cancellationToken).ConfigureAwait(false);
        return string.Equals(sha, expectedSha256, StringComparison.OrdinalIgnoreCase);
    }

    private static byte[] ReadHeader(string path)
    {
        if (!File.Exists(path)) return Array.Empty<byte>();
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var buf = new byte[Math.Min(64, (int)fs.Length)];
        var read = fs.Read(buf, 0, buf.Length);
        return read == buf.Length ? buf : buf[..read];
    }

    private static bool IsDiskFull(IOException ex)
    {
        const int hrDiskFull1 = unchecked((int)0x80070070);
        const int hrDiskFull2 = unchecked((int)0x80070027);
        return ex.HResult == hrDiskFull1 || ex.HResult == hrDiskFull2;
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* best effort */ }
    }

    private static void TryDeleteEmptyDirectory(string dir)
    {
        try
        {
            if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
            {
                Directory.Delete(dir);
            }
        }
        catch { /* best effort */ }
    }

    private static string NormalizeRel(string path) => path.Replace('\\', '/').Trim('/');
}

file static class ImportPlanExtensions
{
    public static IReadOnlyList<ImportPlanItem> PlanItemsFiltered(
        this ImportPlan plan,
        HashSet<string> sourceKeys)
    {
        if (sourceKeys.Count == 0) return plan.Items;
        return plan.Items
            .Where(g => g.Resources.Any(r => sourceKeys.Contains(r.SourceKey)))
            .ToList();
    }
}
