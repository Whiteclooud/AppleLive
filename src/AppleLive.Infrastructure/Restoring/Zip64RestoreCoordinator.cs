using System.Buffers;
using System.IO;
using System.IO.Compression;
using System.Text.Json;
using AppleLive.Core.Abstractions;
using AppleLive.Core.Domain;
using AppleLive.Core.Models;
using AppleLive.Infrastructure.Media;

namespace AppleLive.Infrastructure.Restoring;

public sealed class Zip64RestoreCoordinator : IRestoreCoordinator
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly ILibraryStore _store;
    private readonly ILibraryVolumeMonitor _volumeMonitor;
    private readonly IClock _clock;

    public Zip64RestoreCoordinator(
        ILibraryStore store,
        ILibraryVolumeMonitor volumeMonitor,
        IClock clock)
    {
        _store = store;
        _volumeMonitor = volumeMonitor;
        _clock = clock;
    }

    public async Task<RestoreJobRecord> CreateRestoreBundleAsync(
        RestoreRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request.AssetIds.Count == 0)
        {
            throw new ArgumentException("请至少选择一个需要恢复的素材。", nameof(request));
        }

        var status = await _store.GetStatusAsync(request.LibraryId, cancellationToken).ConfigureAwait(false);
        if (status.OnlineState == LibraryOnlineState.Offline)
        {
            throw new IOException($"图库当前离线，无法读取原片生成恢复包：{status.Library.RootPath}");
        }

        var distinctAssets = request.AssetIds.Distinct().ToList();
        var batchId = Guid.NewGuid();
        var restoreJobId = new RestoreJobId(batchId);
        var manifestItems = new List<RestoreManifestItem>();
        var restoreItems = new List<RestoreItemRecord>();
        long totalPayloadBytes = 0;

        Directory.CreateDirectory(Path.GetDirectoryName(request.OutputZipPath)!);
        var tempZipPath = request.OutputZipPath + $".{Guid.NewGuid():N}.tmp";

        try
        {
            await using (var zipFs = new FileStream(tempZipPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            using (var archive = new ZipArchive(zipFs, ZipArchiveMode.Create, leaveOpen: false))
            {
                foreach (var assetId in distinctAssets)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    var detail = await _store.GetAssetDetailAsync(request.LibraryId, assetId, cancellationToken)
                        .ConfigureAwait(false);
                    if (detail is null)
                    {
                        throw new FileNotFoundException($"索引中未找到素材 {assetId}");
                    }

                    var itemId = Guid.NewGuid();
                    var manifestFiles = new List<RestoreManifestFile>();

                    foreach (var file in detail.Files)
                    {
                        if (file.Role is not (FileRole.Photo or FileRole.Video or FileRole.PairedVideo))
                        {
                            continue;
                        }

                        var sourceAbs = Path.Combine(detail.LibraryRootPath, file.RelativePath);
                        if (!File.Exists(sourceAbs))
                        {
                            throw new FileNotFoundException($"原片文件不存在，无法打包：{sourceAbs}", sourceAbs);
                        }

                        var roleString = file.Role switch
                        {
                            FileRole.Photo => "photo",
                            FileRole.PairedVideo => "pairedVideo",
                            _ => "video"
                        };

                        var safeName = ImportTargetPathPlanner.SanitizeFileName(file.FileName);
                        var archiveRel = $"media/{itemId:N}/{roleString}_{safeName}";

                        var (bytesWritten, sha256) = await AddOriginalFileToZipAsync(
                            archive,
                            sourceAbs,
                            archiveRel,
                            cancellationToken).ConfigureAwait(false);

                        totalPayloadBytes += bytesWritten;
                        manifestFiles.Add(new RestoreManifestFile(
                            roleString,
                            archiveRel,
                            safeName,
                            bytesWritten,
                            sha256));
                    }

                    if (detail.Asset.Kind == AssetKind.LivePhoto &&
                        (!manifestFiles.Any(f => f.Role == "photo") || !manifestFiles.Any(f => f.Role == "pairedVideo")))
                    {
                        throw new InvalidOperationException(
                            $"实况素材 {detail.Asset.PrimaryFileName} 缺少配对图片或视频原片，不能打包为完整 Live Photo。");
                    }

                    manifestItems.Add(new RestoreManifestItem(
                        itemId,
                        assetId.Value,
                        detail.Asset.Kind.ToString(),
                        detail.Asset.CaptureSortTimeUtc,
                        manifestFiles));

                    restoreItems.Add(new RestoreItemRecord(
                        itemId,
                        restoreJobId,
                        assetId,
                        detail.Asset.Kind,
                        detail.Asset.PrimaryFileName,
                        JobItemStatus.AwaitingPhoneConfirmation,
                        null,
                        "等待通过 Apple Devices 传入 iPhone 接收器并核验回执",
                        _clock.UtcNow));
                }

                var manifest = new RestoreManifest(
                    SchemaVersion: 1,
                    BatchId: batchId,
                    CreatedAtUtc: _clock.UtcNow,
                    TotalPayloadBytes: totalPayloadBytes,
                    Items: manifestItems);

                var validation = RestoreManifestValidator.Validate(manifest);
                if (!validation.IsValid)
                {
                    throw new InvalidOperationException("恢复清单校验失败：" + string.Join("; ", validation.Errors));
                }

                var manifestEntry = archive.CreateEntry("manifest.json", CompressionLevel.Optimal);
                await using var entryStream = manifestEntry.Open();
                await JsonSerializer.SerializeAsync(entryStream, manifest, JsonOptions, cancellationToken)
                    .ConfigureAwait(false);
            }

            File.Move(tempZipPath, request.OutputZipPath, overwrite: false);
        }
        catch
        {
            try { if (File.Exists(tempZipPath)) File.Delete(tempZipPath); } catch { /* ignore */ }
            throw;
        }

        var job = new RestoreJobRecord(
            restoreJobId,
            request.LibraryId,
            request.OutputZipPath,
            _clock.UtcNow,
            restoreItems.Count,
            SucceededItems: 0,
            AwaitingConfirmationItems: restoreItems.Count,
            NeedsReviewItems: 0,
            FailedItems: 0);

        await _store.CreateRestoreJobAsync(job, restoreItems, cancellationToken).ConfigureAwait(false);
        return job;
    }

    public async Task<ReceiptImportSummary> ImportReceiptAsync(
        LibraryId libraryId,
        string receiptFilePath,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(receiptFilePath))
        {
            throw new FileNotFoundException($"回执文件不存在：{receiptFilePath}", receiptFilePath);
        }

        RestoreReceipt? receipt;
        await using (var fs = new FileStream(receiptFilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            receipt = await JsonSerializer.DeserializeAsync<RestoreReceipt>(fs, JsonOptions, cancellationToken)
                .ConfigureAwait(false);
        }

        if (receipt is null || receipt.BatchId == Guid.Empty)
        {
            throw new InvalidDataException("无效的 iOS 恢复回执 JSON。");
        }

        var job = await _store.GetRestoreJobByBatchIdAsync(receipt.BatchId, cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"未找到批次 ID 为 {receipt.BatchId} 的恢复任务。");

        if (job.LibraryId != libraryId)
        {
            throw new InvalidOperationException("回执所属批次不属于当前图库。");
        }

        var existingItems = await _store.ListRestoreItemsAsync(job.Id, cancellationToken).ConfigureAwait(false);
        var receiptByItemId = receipt.Results.ToDictionary(r => r.ItemId);

        var updatedItems = new List<RestoreItemRecord>(existingItems.Count);
        var messages = new List<string>();

        foreach (var item in existingItems)
        {
            if (receiptByItemId.TryGetValue(item.Id, out var r))
            {
                var mappedStatus = RestoreStateMachine.MapReceiptStatus(r.Status);
                // Only mark Succeeded if PhotoKit explicitly succeeded
                var finalStatus = mappedStatus == JobItemStatus.Succeeded && !RestoreStateMachine.CanMarkSucceeded(item.Status, r)
                    ? item.Status
                    : mappedStatus;

                updatedItems.Add(item with
                {
                    Status = finalStatus,
                    PhoneAssetLocalIdentifier = r.PhotoKitLocalIdentifier ?? item.PhoneAssetLocalIdentifier,
                    ErrorMessage = finalStatus == JobItemStatus.Succeeded
                        ? null
                        : r.ErrorMessage ?? r.ErrorCode ?? "手机端写入失败或待核对",
                    UpdatedAtUtc = _clock.UtcNow
                });
            }
            else if (item.Status == JobItemStatus.AwaitingPhoneConfirmation)
            {
                // No receipt for this item -> mark NeedsReview, never falsely mark Succeeded (FR-022)
                updatedItems.Add(item with
                {
                    Status = JobItemStatus.NeedsReview,
                    ErrorMessage = "回执中缺少该素材的确认条目，已标为待核对，请勿盲目重复写入",
                    UpdatedAtUtc = _clock.UtcNow
                });
                messages.Add($"待核对：{item.DisplayName}（回执未包含该条目）");
            }
            else
            {
                updatedItems.Add(item);
            }
        }

        var updatedJob = job with
        {
            SucceededItems = updatedItems.Count(i => i.Status == JobItemStatus.Succeeded),
            AwaitingConfirmationItems = updatedItems.Count(i => i.Status == JobItemStatus.AwaitingPhoneConfirmation),
            NeedsReviewItems = updatedItems.Count(i => i.Status == JobItemStatus.NeedsReview),
            FailedItems = updatedItems.Count(i => i.Status == JobItemStatus.Failed)
        };

        await _store.UpdateRestoreJobAndItemsAsync(updatedJob, updatedItems, cancellationToken).ConfigureAwait(false);

        return new ReceiptImportSummary(
            updatedJob.Id,
            updatedJob.SucceededItems,
            updatedJob.NeedsReviewItems,
            updatedJob.FailedItems,
            messages);
    }

    public async Task<ExportOriginalsResult> ExportOriginalsToFolderAsync(
        LibraryRecord library,
        IReadOnlyList<AssetId> assetIds,
        string destinationDirectory,
        CancellationToken cancellationToken = default)
    {
        if (assetIds.Count == 0)
        {
            throw new ArgumentException("请至少选择一个素材进行导出。", nameof(assetIds));
        }

        var vol = await _volumeMonitor.InspectAsync(library, cancellationToken).ConfigureAwait(false);
        if (vol.OnlineState == LibraryOnlineState.Offline)
        {
            throw new IOException($"图库目录当前离线，无法读取原片：{library.RootPath}");
        }

        Directory.CreateDirectory(destinationDirectory);

        var exportedAssets = 0;
        var exportedFiles = 0;
        var exportedPaths = new List<string>();
        var failures = new List<string>();

        foreach (var assetId in assetIds.Distinct())
        {
            cancellationToken.ThrowIfCancellationRequested();

            var detail = await _store.GetAssetDetailAsync(library.Id, assetId, cancellationToken).ConfigureAwait(false);
            if (detail is null)
            {
                failures.Add($"未找到素材 {assetId}");
                continue;
            }

            var assetSuccess = true;
            foreach (var file in detail.Files)
            {
                var srcAbs = Path.Combine(library.RootPath, file.RelativePath);
                if (!File.Exists(srcAbs))
                {
                    failures.Add($"原片缺失：{file.RelativePath}");
                    assetSuccess = false;
                    continue;
                }

                var targetPath = ResolveNonOverwritingDestinationPath(destinationDirectory, file.FileName);
                var tmpPath = targetPath + $".{Guid.NewGuid():N}.tmp";

                try
                {
                    await using (var src = new FileStream(srcAbs, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
                        StreamingHasher.DefaultBufferSize, useAsync: true))
                    await using (var dst = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                        StreamingHasher.DefaultBufferSize, useAsync: true))
                    {
                        await StreamingHasher.CopyAndHashAsync(src, dst, cancellationToken: cancellationToken)
                            .ConfigureAwait(false);
                    }

                    File.Move(tmpPath, targetPath, overwrite: false);
                    exportedPaths.Add(targetPath);
                    exportedFiles++;
                }
                catch (Exception ex)
                {
                    try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { /* ignore */ }
                    failures.Add($"导出 {file.FileName} 失败：{ex.Message}");
                    assetSuccess = false;
                }
            }

            if (assetSuccess)
            {
                exportedAssets++;
            }
        }

        return new ExportOriginalsResult(
            assetIds.Distinct().Count(),
            exportedAssets,
            exportedFiles,
            destinationDirectory,
            exportedPaths,
            failures,
            "已将原片导出到本地普通文件夹（此操作仅导出文件，不表示已写入 iPhone 系统「照片」）。");
    }

    private static async Task<(long Bytes, string Sha256)> AddOriginalFileToZipAsync(
        ZipArchive archive,
        string sourceAbsPath,
        string archiveRelativePath,
        CancellationToken cancellationToken)
    {
        var entry = archive.CreateEntry(archiveRelativePath, CompressionLevel.NoCompression);
        await using var source = new FileStream(
            sourceAbsPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite,
            StreamingHasher.DefaultBufferSize,
            useAsync: true);
        await using var entryStream = entry.Open();

        return await StreamingHasher.CopyAndHashAsync(source, entryStream, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    private static string ResolveNonOverwritingDestinationPath(string destinationDir, string fileName)
    {
        var safeName = ImportTargetPathPlanner.SanitizeFileName(fileName);
        var candidate = Path.Combine(destinationDir, safeName);
        if (!File.Exists(candidate))
        {
            return candidate;
        }

        var stem = Path.GetFileNameWithoutExtension(safeName);
        var ext = Path.GetExtension(safeName);
        var idx = 1;
        while (true)
        {
            var next = Path.Combine(destinationDir, $"{stem} ({idx}){ext}");
            if (!File.Exists(next))
            {
                return next;
            }
            idx++;
        }
    }
}
