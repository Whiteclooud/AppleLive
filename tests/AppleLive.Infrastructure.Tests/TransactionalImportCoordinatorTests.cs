using System.IO;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using AppleLive.Core.Domain;
using AppleLive.Core.Models;
using AppleLive.Device.Windows.Simulated;
using AppleLive.Infrastructure.Importing;
using AppleLive.Infrastructure.Media;
using AppleLive.Infrastructure.Persistence;
using AppleLive.Infrastructure.Scanning;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AppleLive.Infrastructure.Tests;

public sealed class TransactionalImportCoordinatorTests
{
    [Fact]
    public async Task Import_CopiesOriginalsWithShaVerification_PairsLivePhoto_AndDeduplicatesSecondRun()
    {
        using var ws = new TempTestWorkspace();
        TestMediaFactory.WriteValidJpeg(Path.Combine(ws.DeviceDir, "IMG_0100.JPG"));
        TestMediaFactory.WriteValidJpeg(Path.Combine(ws.DeviceDir, "IMG_0101.JPG"), r: 90, g: 20, b: 20);
        TestMediaFactory.WriteMinimalQuickTimeMov(Path.Combine(ws.DeviceDir, "IMG_0101.MOV"), "CID-101");

        var paths = new AppDataPaths(ws.AppDataDir);
        var monitor = new LibraryVolumeMonitor();
        var clock = new SystemClock();
        var store = new SqliteLibraryStore(paths, monitor, clock);
        var phone = new SimulatedPhoneMediaSource(ws.DeviceDir);
        var coordinator = new TransactionalImportCoordinator(
            store, phone, new MetadataExtractorReader(), monitor, clock, NullLogger<TransactionalImportCoordinator>.Instance);

        var lib = await store.RegisterOrOpenLibraryAsync(ws.LibraryDir, null);

        // Run 1: Import 1 Still + 1 LivePhoto (2 files)
        var plan1 = await coordinator.BuildPlanAsync(lib);
        var job1 = await coordinator.StartAsync(new ImportRequest(lib.Id, plan1, UserConfirmedTargetDirectory: true));

        Assert.Equal(3, job1.SucceededItems);
        Assert.Equal(0, job1.FailedItems);

        var page1 = await store.QueryAsync(new AssetQuery(lib.Id, PageSize: 20));
        Assert.Equal(2, page1.Items.Count);
        Assert.Contains(page1.Items, a => a.Kind == AssetKind.LivePhoto && a.PrimaryFileName == "IMG_0101.JPG");

        // Run 2: Incremental re-run must skip all 3 files with 0 duplicates written
        var plan2 = await coordinator.BuildPlanAsync(lib);
        var job2 = await coordinator.StartAsync(new ImportRequest(lib.Id, plan2, UserConfirmedTargetDirectory: true));

        Assert.Equal(0, job2.SucceededItems);
        Assert.Equal(3, job2.SkippedDuplicateItems);

        var filesAfterRun2 = Directory.GetFiles(
            Path.Combine(ws.LibraryDir, ImportTargetPathPlanner.ManagedOriginalsRootFolder),
            "*",
            SearchOption.AllDirectories);
        Assert.Equal(3, filesAfterRun2.Length);
    }

    [Fact]
    public async Task Import_MidStreamDisconnect_NeverCommitsPartialOrIncompleteLivePhoto_AndCleansZeroByteFiles()
    {
        using var ws = new TempTestWorkspace();
        var photoPath = Path.Combine(ws.DeviceDir, "IMG_0200.JPG");
        var movPath = Path.Combine(ws.DeviceDir, "IMG_0200.MOV");
        var cloudPlaceholder = Path.Combine(ws.DeviceDir, "IMG_0201.JPG");
        TestMediaFactory.WriteValidJpeg(photoPath);
        TestMediaFactory.WriteMinimalQuickTimeMov(movPath, "CID-200");
        File.WriteAllBytes(cloudPlaceholder, Array.Empty<byte>());

        var paths = new AppDataPaths(ws.AppDataDir);
        var monitor = new LibraryVolumeMonitor();
        var clock = new SystemClock();
        var store = new SqliteLibraryStore(paths, monitor, clock);
        var phone = new SimulatedPhoneMediaSource(ws.DeviceDir)
        {
            FailMidStreamForFileName = "IMG_0200.MOV",
            FailAfterBytes = 12
        };
        phone.CloudOnlyFileNames.Add("IMG_0201.JPG");

        var coordinator = new TransactionalImportCoordinator(
            store, phone, new MetadataExtractorReader(), monitor, clock, NullLogger<TransactionalImportCoordinator>.Instance);
        var lib = await store.RegisterOrOpenLibraryAsync(ws.LibraryDir, null);

        var plan = await coordinator.BuildPlanAsync(lib);
        var job = await coordinator.StartAsync(new ImportRequest(lib.Id, plan, UserConfirmedTargetDirectory: true));

        Assert.Equal(0, job.SucceededItems);
        Assert.True(job.AwaitingPartnerItems >= 1);
        Assert.True(job.FailedItems >= 1);

        // No incomplete LivePhoto or zero-byte file should exist in iPhone 原片
        var originalsDir = Path.Combine(ws.LibraryDir, ImportTargetPathPlanner.ManagedOriginalsRootFolder);
        Assert.Empty(Directory.GetFiles(originalsDir, "*", SearchOption.AllDirectories));
        var assets = await store.QueryAsync(new AssetQuery(lib.Id, PageSize: 20));
        Assert.Empty(assets.Items);

        // Heal disconnect and retry failed/awaiting items (excluding cloud-only item which stays blocked)
        phone.FailMidStreamForFileName = null;
        var retried = await coordinator.RetryFailedItemsAsync(lib, job.Id);
        Assert.Equal(2, retried.SucceededItems);
    }

    [Fact]
    public async Task RecoverInterruptedTransactions_CommitsVerifiedStagedGroupAndRemovesOrphanParts()
    {
        using var ws = new TempTestWorkspace();
        var paths = new AppDataPaths(ws.AppDataDir);
        var monitor = new LibraryVolumeMonitor();
        var clock = new SystemClock();
        var store = new SqliteLibraryStore(paths, monitor, clock);
        var coordinator = new TransactionalImportCoordinator(
            store, new SimulatedPhoneMediaSource(ws.DeviceDir), new MetadataExtractorReader(), monitor, clock,
            NullLogger<TransactionalImportCoordinator>.Instance);

        var lib = await store.RegisterOrOpenLibraryAsync(ws.LibraryDir, null);
        var metaRoot = Path.Combine(ws.LibraryDir, ImportTargetPathPlanner.ManagedMetadataFolder);
        var stagingDir = Path.Combine(metaRoot, "staging", "orphan");
        var txDir = Path.Combine(metaRoot, "transactions");
        Directory.CreateDirectory(stagingDir);
        Directory.CreateDirectory(txDir);

        var stagedFile = Path.Combine(stagingDir, "good.jpg.part");
        TestMediaFactory.WriteValidJpeg(stagedFile);
        var (bytes, sha) = await StreamingHasher.ComputeSha256Async(stagedFile);

        var orphanPart = Path.Combine(stagingDir, "crashed_partial.part");
        await File.WriteAllBytesAsync(orphanPart, [1, 2, 3]);

        var groupId = Guid.NewGuid();
        var journal = new GroupCommitJournal(
            groupId,
            ImportJobId.New(),
            lib.Id,
            AssetKind.Still,
            clock.UtcNow,
            [
                new GroupCommitFileEntry(
                    Guid.NewGuid(),
                    "src-rec-1",
                    FileRole.Photo,
                    "IMG_REC.JPG",
                    Path.GetRelativePath(ws.LibraryDir, stagedFile).Replace('\\', '/'),
                    $"{ImportTargetPathPlanner.ManagedOriginalsRootFolder}/2026/12/04-000000_rec/IMG_REC.JPG",
                    bytes,
                    sha,
                    clock.UtcNow,
                    480,
                    CaptureTimeSource.ExifDateTimeOriginal,
                    null,
                    64,
                    48,
                    null)
            ],
            FilesMovedToTarget: false,
            DatabaseCommitted: false);

        var journalPath = Path.Combine(txDir, $"{groupId:N}.json");
        await File.WriteAllTextAsync(journalPath, JsonSerializer.Serialize(journal, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        }));

        var report = await coordinator.RecoverInterruptedTransactionsAsync(lib);
        Assert.Equal(1, report.ResumedCommits);
        Assert.True(report.CleanedIncompleteFiles >= 1);
        Assert.False(File.Exists(orphanPart));
        Assert.False(File.Exists(journalPath));

        var assets = await store.QueryAsync(new AssetQuery(lib.Id, PageSize: 10));
        var committed = Assert.Single(assets.Items);
        Assert.Equal("IMG_REC.JPG", committed.PrimaryFileName);
    }

    [Fact]
    public async Task Import_DeduplicatesAgainstRenamedFolderOnFreshAppData_ViaLazySha256Backfill()
    {
        using var ws = new TempTestWorkspace();
        TestMediaFactory.WriteValidJpeg(Path.Combine(ws.DeviceDir, "IMG_0300.JPG"));
        TestMediaFactory.WriteValidJpeg(Path.Combine(ws.DeviceDir, "IMG_0301.JPG"), r: 70, g: 30, b: 90);
        TestMediaFactory.WriteMinimalQuickTimeMov(Path.Combine(ws.DeviceDir, "IMG_0301.MOV"), "CID-301");

        var paths1 = new AppDataPaths(ws.AppDataDir);
        var monitor = new LibraryVolumeMonitor();
        var clock = new SystemClock();
        var store1 = new SqliteLibraryStore(paths1, monitor, clock);
        var phone = new SimulatedPhoneMediaSource(ws.DeviceDir);
        var coordinator1 = new TransactionalImportCoordinator(
            store1, phone, new MetadataExtractorReader(), monitor, clock, NullLogger<TransactionalImportCoordinator>.Instance);

        var lib1 = await store1.RegisterOrOpenLibraryAsync(ws.LibraryDir, null);
        var plan1 = await coordinator1.BuildPlanAsync(lib1);
        var job1 = await coordinator1.StartAsync(new ImportRequest(lib1.Id, plan1, UserConfirmedTargetDirectory: true));
        Assert.Equal(3, job1.SucceededItems);

        // Simulate renaming/moving the library folder AND moving to a fresh PC (brand new AppData DB)
        SqliteConnection.ClearAllPools();
        var renamedLibDir = Path.Combine(ws.Root, "RenamedPhotosBackup");
        Directory.Move(ws.LibraryDir, renamedLibDir);

        var freshAppDataDir = Path.Combine(ws.Root, "FreshPcAppData");
        Directory.CreateDirectory(freshAppDataDir);
        var paths2 = new AppDataPaths(freshAppDataDir);
        var store2 = new SqliteLibraryStore(paths2, monitor, clock);
        var scanner2 = new AppleLive.Infrastructure.Scanning.FileSystemLibraryScanner(
            store2, new MetadataExtractorReader(), clock, NullLogger<AppleLive.Infrastructure.Scanning.FileSystemLibraryScanner>.Instance);
        var coordinator2 = new TransactionalImportCoordinator(
            store2, phone, new MetadataExtractorReader(), monitor, clock, NullLogger<TransactionalImportCoordinator>.Instance);

        var uuid = await monitor.TryReadVolumeMarkerUuidAsync(renamedLibDir);
        var lib2 = await store2.RegisterOrOpenLibraryAsync(renamedLibDir, uuid);
        await scanner2.ScanAsync(lib2);

        var plan2 = await coordinator2.BuildPlanAsync(lib2);
        var job2 = await coordinator2.StartAsync(new ImportRequest(lib2.Id, plan2, UserConfirmedTargetDirectory: true));

        Assert.Equal(0, job2.SucceededItems);
        Assert.Equal(3, job2.SkippedDuplicateItems);

        var filesOnDisk = Directory.GetFiles(
            Path.Combine(renamedLibDir, ImportTargetPathPlanner.ManagedOriginalsRootFolder),
            "*",
            SearchOption.AllDirectories);
        Assert.Equal(3, filesOnDisk.Length);
    }
}
