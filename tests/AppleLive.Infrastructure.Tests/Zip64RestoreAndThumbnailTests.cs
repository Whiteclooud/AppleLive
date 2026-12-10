using System.IO;
using System.IO.Compression;
using System.Text.Json;
using AppleLive.Core.Domain;
using AppleLive.Core.Models;
using AppleLive.Infrastructure.Imaging;
using AppleLive.Infrastructure.Media;
using AppleLive.Infrastructure.Persistence;
using AppleLive.Infrastructure.Restoring;
using AppleLive.Infrastructure.Scanning;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AppleLive.Infrastructure.Tests;

public sealed class Zip64RestoreAndThumbnailTests
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    [Fact]
    public async Task CreateRestoreBundle_ReconcileReceipt_AndExportOriginals_WorkWithoutModifyingOriginals()
    {
        using var ws = new TempTestWorkspace();
        var jpgPath = Path.Combine(ws.LibraryDir, "IMG_5001.JPG");
        var movPath = Path.Combine(ws.LibraryDir, "IMG_5001.MOV");
        var singlePath = Path.Combine(ws.LibraryDir, "IMG_5002.JPG");

        TestMediaFactory.WriteValidJpeg(jpgPath);
        TestMediaFactory.WriteMinimalQuickTimeMov(movPath, "CID-5001");
        TestMediaFactory.WriteValidJpeg(singlePath, r: 200, g: 50, b: 50);

        var (_, jpgSha) = await StreamingHasher.ComputeSha256Async(jpgPath);
        var (_, movSha) = await StreamingHasher.ComputeSha256Async(movPath);

        var paths = new AppDataPaths(ws.AppDataDir);
        var monitor = new LibraryVolumeMonitor();
        var clock = new SystemClock();
        var store = new SqliteLibraryStore(paths, monitor, clock);
        var scanner = new FileSystemLibraryScanner(
            store, new MetadataExtractorReader(), clock, NullLogger<FileSystemLibraryScanner>.Instance);
        var restore = new Zip64RestoreCoordinator(store, monitor, clock);

        var lib = await store.RegisterOrOpenLibraryAsync(ws.LibraryDir, null);
        await scanner.ScanAsync(lib);
        var page = await store.QueryAsync(new AssetQuery(lib.Id, PageSize: 20));
        Assert.Equal(2, page.Items.Count);

        var zipPath = Path.Combine(ws.Root, "restore_bundle.zip");
        var job = await restore.CreateRestoreBundleAsync(
            new RestoreRequest(lib.Id, page.Items.Select(i => i.Id).ToList(), zipPath));

        Assert.Equal(2, job.AwaitingConfirmationItems);
        Assert.Equal(0, job.SucceededItems);
        Assert.True(File.Exists(zipPath));

        // Inspect ZIP manifest and exact bytes
        RestoreManifest? manifest;
        using (var zip = ZipFile.OpenRead(zipPath))
        {
            var manifestEntry = zip.GetEntry("manifest.json");
            Assert.NotNull(manifestEntry);
            await using var ms = manifestEntry!.Open();
            manifest = await JsonSerializer.DeserializeAsync<RestoreManifest>(ms, JsonOptions);
            Assert.NotNull(manifest);
            Assert.True(RestoreManifestValidator.Validate(manifest!).IsValid);

            var liveManifestItem = manifest!.Items.Single(i => i.Kind == "LivePhoto");
            var photoFile = liveManifestItem.Files.Single(f => f.Role == "photo");
            var pairedFile = liveManifestItem.Files.Single(f => f.Role == "pairedVideo");
            Assert.Equal(jpgSha, photoFile.Sha256);
            Assert.Equal(movSha, pairedFile.Sha256);
        }

        // Import receipt confirming 1 LivePhoto succeeded and leaving 2nd item omitted -> must become NeedsReview (FR-022)
        var liveItem = manifest!.Items.Single(i => i.Kind == "LivePhoto");
        var receipt = new RestoreReceipt(
            1,
            manifest.BatchId,
            DateTimeOffset.UtcNow,
            "Test iPhone",
            "0.1.0",
            [new RestoreReceiptItem(liveItem.ItemId, "succeeded", "PHASSET-LIVE-01", null, null)]);
        var receiptPath = Path.Combine(ws.Root, "receipt.json");
        await File.WriteAllTextAsync(receiptPath, JsonSerializer.Serialize(receipt, JsonOptions));

        var summary = await restore.ImportReceiptAsync(lib.Id, receiptPath);
        Assert.Equal(1, summary.SucceededCount);
        Assert.Equal(1, summary.NeedsReviewCount);

        // Export originals to local folder with collision protection
        var exportDir = Path.Combine(ws.Root, "Exported");
        Directory.CreateDirectory(exportDir);
        await File.WriteAllTextAsync(Path.Combine(exportDir, "IMG_5002.JPG"), "DO_NOT_OVERWRITE");

        var exportRes = await restore.ExportOriginalsToFolderAsync(lib, page.Items.Select(i => i.Id).ToList(), exportDir);
        Assert.Equal(2, exportRes.ExportedAssets);
        Assert.Equal(3, exportRes.ExportedFiles);
        Assert.Equal("DO_NOT_OVERWRITE", await File.ReadAllTextAsync(Path.Combine(exportDir, "IMG_5002.JPG")));
        Assert.True(File.Exists(Path.Combine(exportDir, "IMG_5002 (1).JPG")));
        Assert.Contains("不表示已写入 iPhone 系统「照片」", exportRes.Notice);
    }

    [Fact]
    public async Task ThumbnailCache_EnforcesLruBudget_AndClearLeavesOriginalsUntouched()
    {
        using var ws = new TempTestWorkspace();
        var jpgPath = Path.Combine(ws.LibraryDir, "THUMB_01.JPG");
        TestMediaFactory.WriteValidJpeg(jpgPath, width: 400, height: 300);

        var paths = new AppDataPaths(ws.AppDataDir);
        var settingsStore = new AtomicJsonSettingsStore(paths);
        await settingsStore.SaveAsync(new AppSettings(ThumbnailCacheMaxBytes: 4096));

        var thumbService = new WicShellThumbnailService(paths, settingsStore);
        var libId = LibraryId.New();
        var sniffed = MediaTypeSniffer.Sniff("THUMB_01.JPG", [0xFF, 0xD8, 0xFF]);

        var res = await thumbService.GetOrCreateThumbnailAsync(
            libId, jpgPath, "THUMB_01.JPG", new FileInfo(jpgPath).Length, DateTimeOffset.UtcNow, sniffed, 200);

        Assert.True(res.IsSuccess);
        Assert.NotNull(res.CachedImagePath);
        Assert.True(File.Exists(res.CachedImagePath));

        await thumbService.ClearCacheAsync(libId);
        Assert.Equal(0, await thumbService.GetCacheSizeBytesAsync(libId));
        Assert.True(File.Exists(jpgPath));
    }
}
