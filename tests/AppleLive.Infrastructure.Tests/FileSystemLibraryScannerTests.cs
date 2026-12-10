using System.IO;
using AppleLive.Core.Domain;
using AppleLive.Core.Models;
using AppleLive.Infrastructure.Media;
using AppleLive.Infrastructure.Persistence;
using AppleLive.Infrastructure.Scanning;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AppleLive.Infrastructure.Tests;

public sealed class FileSystemLibraryScannerTests
{
    [Fact]
    public async Task ScanAsync_IndexesExistingFolderReadOnly_PairsLivePhotos_AndPreservesFileBytes()
    {
        using var ws = new TempTestWorkspace();
        var tripDir = Path.Combine(ws.LibraryDir, "旅行");
        var jpgPath = Path.Combine(tripDir, "IMG_1001.JPG");
        var liveJpgPath = Path.Combine(tripDir, "IMG_1002.JPG");
        var liveMovPath = Path.Combine(tripDir, "IMG_1002.MOV");
        var regularMovPath = Path.Combine(tripDir, "CLIP_2001.MOV");

        TestMediaFactory.WriteValidJpeg(jpgPath);
        TestMediaFactory.WriteValidJpeg(liveJpgPath);
        TestMediaFactory.WriteMinimalQuickTimeMov(liveMovPath, appleContentId: "LIVE-CID-99", durationSeconds: 2.0);
        TestMediaFactory.WriteMinimalQuickTimeMov(regularMovPath, appleContentId: null, durationSeconds: 12.0);

        var (_, hashBefore1) = await StreamingHasher.ComputeSha256Async(jpgPath);
        var (_, hashBefore2) = await StreamingHasher.ComputeSha256Async(liveMovPath);

        var paths = new AppDataPaths(ws.AppDataDir);
        var monitor = new LibraryVolumeMonitor();
        var clock = new SystemClock();
        var store = new SqliteLibraryStore(paths, monitor, clock);
        var scanner = new FileSystemLibraryScanner(
            store, new MetadataExtractorReader(), clock, NullLogger<FileSystemLibraryScanner>.Instance);

        var lib = await store.RegisterOrOpenLibraryAsync(ws.LibraryDir, null);
        await scanner.ScanAsync(lib);

        // Must NOT create .local-photo-library or modify any file during open/scan (FR-001, FR-002)
        Assert.False(Directory.Exists(Path.Combine(ws.LibraryDir, ImportTargetPathPlanner.ManagedMetadataFolder)));
        var (_, hashAfter1) = await StreamingHasher.ComputeSha256Async(jpgPath);
        var (_, hashAfter2) = await StreamingHasher.ComputeSha256Async(liveMovPath);
        Assert.Equal(hashBefore1, hashAfter1);
        Assert.Equal(hashBefore2, hashAfter2);

        var page = await store.QueryAsync(new AssetQuery(lib.Id, PageSize: 50));
        Assert.Equal(3, page.Items.Count);
        Assert.Contains(page.Items, a => a.Kind == AssetKind.LivePhoto && a.PrimaryFileName == "IMG_1002.JPG" && a.PairedVideoRelativePath == "旅行/IMG_1002.MOV");
        Assert.Contains(page.Items, a => a.Kind == AssetKind.Still && a.PrimaryFileName == "IMG_1001.JPG");
        Assert.Contains(page.Items, a => a.Kind == AssetKind.Video && a.PrimaryFileName == "CLIP_2001.MOV");

        var folders = await store.GetFolderTreeAsync(lib.Id);
        var tripNode = Assert.Single(folders);
        Assert.Equal("旅行", tripNode.Name);
        Assert.Equal(3, tripNode.DirectAssetCount);
    }

    [Fact]
    public async Task VolumeMonitor_DetectsOfflineAndReconnectsByVolumeUuid()
    {
        using var ws = new TempTestWorkspace();
        var paths = new AppDataPaths(ws.AppDataDir);
        var monitor = new LibraryVolumeMonitor();
        var store = new SqliteLibraryStore(paths, monitor, new SystemClock());

        var libA = Path.Combine(ws.Root, "DriveE_Photos");
        Directory.CreateDirectory(libA);
        var uuid = await monitor.EnsureVolumeMarkerAsync(libA);
        var registered = await store.RegisterOrOpenLibraryAsync(libA, uuid);

        // Simulate drive letter change (E: -> F:)
        var libB = Path.Combine(ws.Root, "DriveF_Photos");
        Directory.Move(libA, libB);

        var offlineStatus = await store.GetStatusAsync(registered.Id);
        Assert.Equal(LibraryOnlineState.Offline, offlineStatus.OnlineState);

        var detectedUuid = await monitor.TryReadVolumeMarkerUuidAsync(libB);
        Assert.Equal(uuid, detectedUuid);

        var reconnected = await store.RegisterOrOpenLibraryAsync(libB, detectedUuid);
        Assert.Equal(registered.Id, reconnected.Id);
        Assert.Equal(libB, reconnected.RootPath);
    }
}
