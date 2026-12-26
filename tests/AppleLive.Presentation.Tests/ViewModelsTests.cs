using System.Buffers.Binary;
using System.IO;
using System.Text;
using AppleLive.App.Composition;
using AppleLive.Core.Abstractions;
using AppleLive.Core.Domain;
using AppleLive.Core.Models;
using AppleLive.Presentation.ViewModels;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AppleLive.Presentation.Tests;

public sealed class ViewModelsTests
{
    [Fact]
    public async Task TimelineAndLightbox_HandlePagingSelectionPlaybackStopAndFocusRestore()
    {
        var store = new FakeLibraryStore();
        var clock = new FakeClock();
        var thumbs = new FakeThumbnailService();

        var tempRoot = Path.Combine(Path.GetTempPath(), "AppleLivePresTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        store.RootPath = tempRoot;
        try
        {
            var movPath = Path.Combine(tempRoot, "IMG_001.MOV");
            await File.WriteAllBytesAsync(movPath, [0x00, 0x00, 0x00, 0x08]);

            var lib = new LibraryRecord(
                LibraryId.New(), "Photos", tempRoot, null, 1,
                clock.UtcNow, clock.UtcNow, clock.UtcNow);

            var baseTime = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
            for (var i = 0; i < 7; i++)
            {
                var aid = AssetId.New();
                var kind = i == 0 ? AssetKind.LivePhoto : AssetKind.Still;
                store.Assets.Add(new AssetSummary(
                    aid, kind, PairingConfidence.NotApplicable,
                    baseTime.AddMinutes(-i), 480, CaptureTimeSource.ExifDateTimeOriginal,
                    100, 100, kind == AssetKind.LivePhoto ? 2.0 : null,
                    string.Empty, $"IMG_{i:D3}.JPG", $"IMG_{i:D3}.JPG",
                    kind == AssetKind.LivePhoto ? "IMG_001.MOV" : null,
                    1024, baseTime, DecodeFailureKind.None));
            }

            var timeline = new TimelineViewModel(store, clock);
            await timeline.ReloadAsync(lib, MediaKindFilter.All);

            Assert.Equal(7, timeline.LoadedCount);
            // 1 date header + 2 chunk rows (5 + 2)
            Assert.Equal(3, timeline.Rows.Count);
            Assert.IsType<TimelineDateHeaderRow>(timeline.Rows[0]);
            Assert.Equal(5, ((TimelineAssetChunkRow)timeline.Rows[1]).Tiles.Count);
            Assert.Equal(2, ((TimelineAssetChunkRow)timeline.Rows[2]).Tiles.Count);

            var firstTile = ((TimelineAssetChunkRow)timeline.Rows[1]).Tiles[0];
            timeline.ToggleSelection(firstTile);
            Assert.Equal(1, timeline.SelectedCount);
            timeline.ClearSelection();
            Assert.Equal(0, timeline.SelectedCount);

            var lightbox = new LightboxViewModel(store, thumbs, clock);
            var stopCalls = 0;
            AssetId? restoredId = null;
            lightbox.PlaybackStopRequested += (_, _) => stopCalls++;
            lightbox.ClosedAndRestoreFocusRequested += (_, id) => restoredId = id;

            await lightbox.OpenAsync(lib, timeline.LoadedAssets, 0);
            Assert.True(lightbox.IsOpen);
            Assert.True(lightbox.IsVideoOrLive);

            lightbox.TogglePlay();
            Assert.True(lightbox.IsPlaying);

            await lightbox.NextAsync();
            Assert.False(lightbox.IsPlaying);
            Assert.True(stopCalls >= 2);
            Assert.Equal(1, lightbox.CurrentIndex);

            lightbox.ReportPlaybackFailure("缺少解码器");
            Assert.False(lightbox.IsPlaying);
            Assert.Contains("缺少解码器", lightbox.PlaybackError);

            lightbox.Close();
            Assert.False(lightbox.IsOpen);
            Assert.Equal(timeline.LoadedAssets[1].Id, restoredId);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public async Task TasksViewModel_AutoImportDefaultsFalse_AndRequiresTargetConfirmation()
    {
        var store = new FakeLibraryStore();
        var settings = new InMemorySettingsStore();
        var tasks = new TasksViewModel(
            store,
            new FakePhoneSource(),
            new FakeImportCoordinator(),
            new FakeRestoreCoordinator(),
            settings);

        var lib = new LibraryRecord(LibraryId.New(), "Photos", @"D:\Photos", null, 1,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null);
        await tasks.InitializeForLibraryAsync(lib);

        Assert.False(tasks.AutoImportOnConnect);
        await tasks.SetAutoImportAsync(true, userConfirmedTargetFolder: false);
        Assert.False(tasks.AutoImportOnConnect);

        await tasks.SetAutoImportAsync(true, userConfirmedTargetFolder: true);
        Assert.True(tasks.AutoImportOnConnect);
    }

    [Fact]
    public async Task LightboxViewModel_LoadsVideoCoverAndAppliesQuickTimeRotationAndResetsOnStill()
    {
        var store = new FakeLibraryStore();
        var clock = new FakeClock();
        var thumbs = new FakeThumbnailService();

        var tempRoot = Path.Combine(Path.GetTempPath(), "AppleLiveLightboxRotTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        store.RootPath = tempRoot;
        try
        {
            await File.WriteAllBytesAsync(Path.Combine(tempRoot, "IMG_4685.MOV"), BuildSyntheticMovBytes((-1, 0, 0, -1)));
            await File.WriteAllBytesAsync(Path.Combine(tempRoot, "IMG_4616.MOV"), BuildSyntheticMovBytes((0, 1, -1, 0)));

            var lib = new LibraryRecord(
                LibraryId.New(), "Photos", tempRoot, null, 1,
                clock.UtcNow, clock.UtcNow, clock.UtcNow);

            var baseTime = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
            store.Assets.Add(new AssetSummary(
                AssetId.New(), AssetKind.LivePhoto, PairingConfidence.AppleContentIdentifier,
                baseTime, 480, CaptureTimeSource.ExifDateTimeOriginal,
                4032, 3024, 2.0, string.Empty, "IMG_4685.HEIC", "IMG_4685.HEIC", "IMG_4685.MOV",
                1024, baseTime, DecodeFailureKind.None));
            store.Assets.Add(new AssetSummary(
                AssetId.New(), AssetKind.Video, PairingConfidence.NotApplicable,
                baseTime.AddMinutes(-1), 480, CaptureTimeSource.QuickTimeCreationDate,
                1440, 1920, 5.0, string.Empty, "IMG_4616.MOV", "IMG_4616.MOV", null,
                2048, baseTime, DecodeFailureKind.None));
            store.Assets.Add(new AssetSummary(
                AssetId.New(), AssetKind.Still, PairingConfidence.NotApplicable,
                baseTime.AddMinutes(-2), 480, CaptureTimeSource.ExifDateTimeOriginal,
                4032, 3024, null, string.Empty, "IMG_4705.JPG", "IMG_4705.JPG", null,
                512, baseTime, DecodeFailureKind.None));

            var lightbox = new LightboxViewModel(store, thumbs, clock);
            await lightbox.OpenAsync(lib, store.Assets, 0);

            Assert.True(lightbox.IsVideoOrLive);
            Assert.Equal(180, lightbox.VideoRotationDegrees);
            Assert.Equal(1.0, lightbox.VideoScaleX);
            Assert.NotNull(lightbox.DecodedImage);
            Assert.True(lightbox.DecodedImage!.IsSuccess);

            await lightbox.NextAsync();
            Assert.True(lightbox.IsVideoOrLive);
            Assert.Equal(90, lightbox.VideoRotationDegrees);
            Assert.Equal(1.0, lightbox.VideoScaleX);
            Assert.NotNull(lightbox.DecodedImage);
            Assert.True(lightbox.DecodedImage!.IsSuccess);
            Assert.Contains(thumbs.DecodedFiles, p => p.EndsWith("IMG_4616.MOV", StringComparison.OrdinalIgnoreCase));

            await lightbox.NextAsync();
            Assert.False(lightbox.IsVideoOrLive);
            Assert.Equal(0, lightbox.VideoRotationDegrees);
            Assert.Equal(1.0, lightbox.VideoScaleX);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { /* ignore */ }
        }
    }

    private static byte[] BuildSyntheticMovBytes((int A, int B, int C, int D) videoMatrix)
    {
        var tkhdPayload = new byte[84];
        BinaryPrimitives.WriteInt32BigEndian(tkhdPayload.AsSpan(40, 4), videoMatrix.A << 16);
        BinaryPrimitives.WriteInt32BigEndian(tkhdPayload.AsSpan(44, 4), videoMatrix.B << 16);
        BinaryPrimitives.WriteInt32BigEndian(tkhdPayload.AsSpan(52, 4), videoMatrix.C << 16);
        BinaryPrimitives.WriteInt32BigEndian(tkhdPayload.AsSpan(56, 4), videoMatrix.D << 16);
        BinaryPrimitives.WriteInt32BigEndian(tkhdPayload.AsSpan(72, 4), 1 << 30);

        var hdlrPayload = new byte[24];
        Encoding.ASCII.GetBytes("mhlr").CopyTo(hdlrPayload, 4);
        Encoding.ASCII.GetBytes("vide").CopyTo(hdlrPayload, 8);

        var tkhd = Box("tkhd", tkhdPayload);
        var hdlr = Box("hdlr", hdlrPayload);
        var mdia = Box("mdia", hdlr);
        var trak = Box("trak", [.. tkhd, .. mdia]);
        var moov = Box("moov", trak);
        var ftyp = Box("ftyp", Encoding.ASCII.GetBytes("qt  \0\0\0\0qt  "));
        return [.. ftyp, .. moov];

        static byte[] Box(string type, byte[] payload)
        {
            var buf = new byte[8 + payload.Length];
            BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(0, 4), (uint)buf.Length);
            Encoding.ASCII.GetBytes(type).CopyTo(buf, 4);
            payload.CopyTo(buf, 8);
            return buf;
        }
    }

    [Fact]
    public void ServiceRegistration_ResolvesMainWindowViewModelAndServices()
    {
        var tempAppData = Path.Combine(Path.GetTempPath(), "AppleLiveDiTest_" + Guid.NewGuid().ToString("N"));
        try
        {
            using var provider = ServiceRegistration.BuildServiceProvider(tempAppData);
            var vm = provider.GetRequiredService<MainWindowViewModel>();
            Assert.NotNull(vm);
            Assert.NotNull(vm.Timeline);
            Assert.NotNull(vm.Folders);
            Assert.NotNull(vm.Lightbox);
            Assert.NotNull(vm.Tasks);
            Assert.NotNull(vm.Engines);
            Assert.NotNull(vm.Settings);
            Assert.NotNull(provider.GetRequiredService<IEngineManager>());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(tempAppData)) Directory.Delete(tempAppData, recursive: true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public async Task MainWindowViewModel_PersistsThemeAndScansEngines()
    {
        var store = new FakeLibraryStore();
        var clock = new FakeClock();
        var settingsStore = new InMemorySettingsStore();
        var engineMgr = new FakeEngineManager();
        var enginesVm = new EnginesViewModel(engineMgr, settingsStore);
        var lightbox = new LightboxViewModel(store, new FakeThumbnailService(), clock);
        var tasks = new TasksViewModel(store, new FakePhoneSource(), new FakeImportCoordinator(), new FakeRestoreCoordinator(), settingsStore);
        var settingsVm = new SettingsViewModel(store, new FakeScanner(), new FakeThumbnailService(), settingsStore);

        var mainVm = new MainWindowViewModel(
            store,
            new FakeScanner(),
            new FakeVolumeMonitor(),
            new FakeImportCoordinator(),
            new FakeRestoreCoordinator(),
            settingsStore,
            new TimelineViewModel(store, clock),
            new FoldersViewModel(store),
            lightbox,
            tasks,
            enginesVm,
            settingsVm,
            Path.GetTempPath());

        string? notifiedTheme = null;
        mainVm.ThemePreferenceChanged += (_, pref) => notifiedTheme = pref;

        await mainVm.InitializeAsync();
        Assert.Equal("System", mainVm.ThemePreference);
        Assert.Equal("System", notifiedTheme);
        Assert.True(enginesVm.LibMpvReady);
        Assert.False(enginesVm.FfmpegReady);
        Assert.True(enginesVm.AnyCoreEngineMissing);

        await mainVm.SetThemePreferenceAsync("Dark");
        Assert.Equal("Dark", mainVm.ThemePreference);
        Assert.Equal("Dark", notifiedTheme);
        Assert.Equal("Dark", (await settingsStore.LoadAsync()).ThemePreference);

        lightbox.ReportMissingPlaybackEngine();
        Assert.True(lightbox.IsEngineMissingPromptVisible);
        var navigatedToEngines = false;
        lightbox.NavigateToEnginesRequested += (_, _) => navigatedToEngines = true;
        lightbox.GoToEngines();
        Assert.True(navigatedToEngines);
        Assert.False(lightbox.IsEngineMissingPromptVisible);
    }

    [Fact]
    public async Task LightboxViewModel_PopulatesBasicInfoAndResetsOnClose()
    {
        var store = new FakeLibraryStore();
        var clock = new FakeClock();
        var thumbs = new FakeThumbnailService();
        var metadataReader = new FakeMetadataReader();

        var tempRoot = Path.Combine(Path.GetTempPath(), "AppleLiveInfoTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        store.RootPath = tempRoot;
        try
        {
            await File.WriteAllBytesAsync(Path.Combine(tempRoot, "IMG_4685.HEIC"), [0x00, 0x00, 0x00, 0x18]);
            await File.WriteAllBytesAsync(Path.Combine(tempRoot, "IMG_4685.MOV"), BuildSyntheticMovBytes((-1, 0, 0, -1)));

            var lib = new LibraryRecord(
                LibraryId.New(), "Photos", tempRoot, null, 1,
                clock.UtcNow, clock.UtcNow, clock.UtcNow);

            var baseTime = new DateTimeOffset(2024, 2, 28, 3, 49, 53, TimeSpan.Zero);
            store.Assets.Add(new AssetSummary(
                AssetId.New(), AssetKind.LivePhoto, PairingConfidence.AppleContentIdentifier,
                baseTime, 480, CaptureTimeSource.ExifDateTimeOriginal,
                4032, 3024, 2.1, string.Empty, "IMG_4685.HEIC", "IMG_4685.HEIC", "IMG_4685.MOV",
                1289011, baseTime, DecodeFailureKind.None));

            var lightbox = new LightboxViewModel(store, thumbs, clock, metadataReader);
            await lightbox.OpenAsync(lib, store.Assets, 0);

            Assert.True(lightbox.IsHdr);
            Assert.Equal("HDR", lightbox.HdrBadgeText);
            Assert.Equal("iPhone 14 Pro", lightbox.CameraModelDisplay);
            Assert.Contains("4032 × 3024", lightbox.ResolutionDisplay);
            Assert.Contains("12.2 MP", lightbox.ResolutionDisplay);
            Assert.Contains("iPhone 14 Pro", lightbox.QuickInfoSummary);
            Assert.Contains("4032 × 3024", lightbox.QuickInfoSummary);
            Assert.Contains("9mm · f/2.8 · 1/25s · ISO 1600", lightbox.ExposureDisplay);
            Assert.Contains("HDR Gain Map", lightbox.QuickExposureSummary);

            lightbox.Close();
            Assert.False(lightbox.IsHdr);
            Assert.Equal(string.Empty, lightbox.QuickInfoSummary);
            Assert.Null(lightbox.QuickExposureSummary);
            Assert.Null(lightbox.PrimaryFullPath);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { /* ignore */ }
        }
    }

    private sealed class FakeClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = new(2026, 12, 4, 3, 0, 0, TimeSpan.Zero);
        public TimeZoneInfo LocalTimeZone { get; } = TimeZoneInfo.Utc;
    }

    private sealed class InMemorySettingsStore : IAppSettingsStore
    {
        private AppSettings _settings = new();
        public Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default) => Task.FromResult(_settings);
        public Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default)
        {
            _settings = settings;
            return Task.CompletedTask;
        }
    }

    private sealed class FakeThumbnailService : IThumbnailService
    {
        public List<string> DecodedFiles { get; } = [];

        public Task<ThumbnailResult> GetOrCreateThumbnailAsync(LibraryId libraryId, string fullFilePath, string relativePath, long sizeBytes, DateTimeOffset modifiedUtc, SniffedMediaInfo sniffed, int maxPixelSize = 360, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ThumbnailResult(false, null, DecodeFailureKind.None, null));

        public Task<ImageDecodeResult> DecodeFullImageAsync(string fullFilePath, SniffedMediaInfo sniffed, int maxPixelWidth = 3840, CancellationToken cancellationToken = default)
        {
            DecodedFiles.Add(fullFilePath);
            return Task.FromResult(new ImageDecodeResult(true, [0, 0, 0, 255], 1, 1, 4, DecodeFailureKind.None, null));
        }

        public Task<long> GetCacheSizeBytesAsync(LibraryId libraryId, CancellationToken cancellationToken = default) => Task.FromResult(0L);
        public Task ClearCacheAsync(LibraryId libraryId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class FakePhoneSource : IPhoneMediaSource
    {
        public string ProviderName => "Fake";
        public Task<DeviceStatus> GetStatusAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new DeviceStatus(null, null, DeviceConnectionState.Disconnected, "Disconnected", false));
        public async IAsyncEnumerable<DeviceMediaCandidate> EnumerateAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }
        public Task<Stream> OpenReadAsync(DeviceResourceId resourceId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class FakeImportCoordinator : IImportCoordinator
    {
        public Task<ImportPlan> BuildPlanAsync(LibraryRecord library, int? maxCandidates = null, IProgress<string>? scanStatusProgress = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ImportJobRecord> StartAsync(ImportRequest request, IProgress<ImportProgress>? progress = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ImportJobRecord> RunStreamingImportAsync(LibraryRecord library, bool userConfirmedTargetDirectory, int? maxCandidates = null, Func<CancellationToken, Task>? waitIfPausedAsync = null, IProgress<ImportProgress>? progress = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ImportJobRecord> RetryFailedItemsAsync(LibraryRecord library, ImportJobId jobId, IProgress<ImportProgress>? progress = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<TransactionRecoveryReport> RecoverInterruptedTransactionsAsync(LibraryRecord library, CancellationToken cancellationToken = default) =>
            Task.FromResult(new TransactionRecoveryReport(0, 0, 0, Array.Empty<string>()));
    }

    private sealed class FakeRestoreCoordinator : IRestoreCoordinator
    {
        public Task<RestoreJobRecord> CreateRestoreBundleAsync(RestoreRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ReceiptImportSummary> ImportReceiptAsync(LibraryId libraryId, string receiptFilePath, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ExportOriginalsResult> ExportOriginalsToFolderAsync(LibraryRecord library, IReadOnlyList<AssetId> assetIds, string destinationDirectory, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class FakeMetadataReader : IImageMetadataReader
    {
        public Task<MediaMetadata> ReadMetadataAsync(string fullPath, SniffedMediaInfo sniffed, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<MediaBasicInfo> ReadBasicInfoAsync(
            string fullPath,
            SniffedMediaInfo sniffed,
            long primarySizeBytes,
            long? pairedVideoSizeBytes,
            double? durationSeconds,
            string relativePath,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new MediaBasicInfo(
                CameraDisplay: "iPhone 14 Pro",
                LensModel: "iPhone 14 Pro back triple camera 9mm f/2.8",
                FocalLengthDisplay: "9mm",
                ApertureDisplay: "f/2.8",
                ShutterSpeedDisplay: "1/25s",
                IsoDisplay: "ISO 1600",
                PixelWidth: 4032,
                PixelHeight: 3024,
                IsHdr: true,
                HdrBadgeLabel: "HDR",
                HdrDetailDescription: "HDR Gain Map",
                FileFormat: "HEIC",
                PrimarySizeBytes: primarySizeBytes,
                PairedVideoSizeBytes: pairedVideoSizeBytes,
                DurationSeconds: durationSeconds,
                RelativePath: relativePath));
    }

    private sealed class FakeScanner : ILibraryScanner
    {
        public Task ScanAsync(LibraryRecord library, IProgress<ScanProgress>? progress = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class FakeVolumeMonitor : ILibraryVolumeMonitor
    {
        public Task<VolumeStatusInfo> InspectAsync(LibraryRecord library, CancellationToken cancellationToken = default) =>
            Task.FromResult(new VolumeStatusInfo(LibraryOnlineState.Online, true, "NTFS", 1024, null, null, null));
        public Task<Guid?> TryReadVolumeMarkerUuidAsync(string rootPath, CancellationToken cancellationToken = default) => Task.FromResult<Guid?>(null);
        public Task<Guid> EnsureVolumeMarkerAsync(string rootPath, Guid? preferredUuid = null, CancellationToken cancellationToken = default) => Task.FromResult(Guid.NewGuid());
    }

    private sealed class FakeEngineManager : IEngineManager
    {
        public string ToolsDirectory => Path.GetTempPath();
#pragma warning disable CS0067
        public event EventHandler? EnginesChanged;
#pragma warning restore CS0067
        public Task<IReadOnlyList<EngineInfo>> ScanAllAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<EngineInfo>>(
            [
                new EngineInfo(EngineKind.LibMpv, "libmpv", "player", EngineState.Ready, "API 2.2", "v1", @"C:\tools\libmpv-2.dll", false, false, true, true, ["HEVC"], null),
                new EngineInfo(EngineKind.FFmpeg, "FFmpeg", "poster", EngineState.NotInstalled, null, "v1", null, false, false, true, true, ["HDR"], null)
            ]);
        public Task<EngineInfo> InstallEngineAsync(EngineKind kind, IProgress<EngineInstallProgress>? progress = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<EngineInfo> SetCustomPathAsync(EngineKind kind, string? customPath, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<MirrorConnectivityResult> TestMirrorConnectivityAsync(string? mirrorPrefix, CancellationToken cancellationToken = default) =>
            Task.FromResult(new MirrorConnectivityResult(true, 12, 200, "OK"));
        public string? ResolveLibMpvDllPath() => @"C:\tools\libmpv-2.dll";
        public string? ResolveFFmpegExePath() => null;
    }

    private sealed class FakeLibraryStore : ILibraryStore
    {
        public string RootPath { get; set; } = Path.GetTempPath();
        public List<AssetSummary> Assets { get; } = [];
        public Task<IReadOnlyList<LibraryRecord>> ListLibrariesAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<LibraryRecord>>([]);
        public Task<LibraryRecord> RegisterOrOpenLibraryAsync(string rootPath, Guid? markerUuid, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task UpdateLibraryRootPathAsync(LibraryId libraryId, string newRootPath, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task MarkLibraryScannedAsync(LibraryId libraryId, DateTimeOffset scannedAtUtc, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<LibraryStatus> GetStatusAsync(LibraryId libraryId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task UpsertScannedAssetsAsync(LibraryId libraryId, IReadOnlyList<(AssetRecord Asset, IReadOnlyList<AssetFileRecord> Files)> entries, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RemoveMissingPathsNotInSetAsync(LibraryId libraryId, IReadOnlySet<string> seenRelativePaths, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ClearLibraryIndexAsync(LibraryId libraryId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<AssetPageResult> QueryAsync(AssetQuery query, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AssetPageResult(Assets, false, null, null));

        public Task<AssetDetail?> GetAssetDetailAsync(LibraryId libraryId, AssetId assetId, CancellationToken cancellationToken = default)
        {
            var s = Assets.First(a => a.Id == assetId);
            var rec = new AssetRecord(s.Id, libraryId, s.Kind, s.PairingConfidence, s.CaptureSortTimeUtc, s.CaptureOffsetMinutes, s.CaptureTimeSource, s.Width, s.Height, s.DurationSeconds, s.FolderRelativePath, s.PrimaryFileName, DateTimeOffset.UtcNow);
            var primaryRole = s.Kind == AssetKind.Video ? FileRole.Video : FileRole.Photo;
            var primaryFormat = s.Kind == AssetKind.Video ? "MOV" : "JPEG";
            var files = new List<AssetFileRecord>
            {
                new(AssetFileId.New(), s.Id, libraryId, primaryRole, s.PrimaryRelativePath, s.PrimaryFileName, s.PrimaryFileSizeBytes, s.PrimaryModifiedUtc, null, null, null, primaryFormat, false, DecodeFailureKind.None)
            };
            if (s.PairedVideoRelativePath is not null)
            {
                files.Add(new(AssetFileId.New(), s.Id, libraryId, FileRole.PairedVideo, s.PairedVideoRelativePath, Path.GetFileName(s.PairedVideoRelativePath), 100, s.PrimaryModifiedUtc, null, null, null, "MOV", false, DecodeFailureKind.None));
            }
            return Task.FromResult<AssetDetail?>(new AssetDetail(rec, files, true, RootPath));
        }

        public Task<IReadOnlyList<FolderNode>> GetFolderTreeAsync(LibraryId libraryId, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<FolderNode>>([]);
        public Task<IReadOnlyList<KnownSourceIndexEntry>> GetKnownSourcesAsync(LibraryId libraryId, DeviceId deviceId, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<KnownSourceIndexEntry>>([]);
        public Task<IReadOnlyList<KnownLibraryFileEntry>> GetKnownFilesAsync(LibraryId libraryId, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<KnownLibraryFileEntry>>([]);
        public Task UpdateAssetFileSha256Async(LibraryId libraryId, AssetFileId fileId, string sha256, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RecordImportJobStartAsync(ImportJobRecord job, IReadOnlyList<ImportItemRecord> items, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task UpsertImportItemsAsync(LibraryId libraryId, IReadOnlyList<ImportItemRecord> items, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RecordVerifiedSourceLinkAsync(LibraryId libraryId, DeviceId deviceId, string sourceKey, AssetFileId assetFileId, AssetId assetId, string fileName, long sizeBytes, DateTimeOffset? modifiedUtc, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task UpdateImportItemAsync(ImportItemRecord item, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task CompleteImportJobAsync(ImportJobRecord job, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RegisterImportedGroupAsync(LibraryId libraryId, DeviceId deviceId, AssetRecord asset, IReadOnlyList<AssetFileRecord> files, IReadOnlyList<(string SourceKey, AssetFileId AssetFileId, string FileName, long SizeBytes, DateTimeOffset? ModifiedUtc)> sourceLinks, IReadOnlyList<ImportItemRecord> updatedItems, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<ImportJobRecord>> ListImportJobsAsync(LibraryId libraryId, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<ImportJobRecord>>([]);
        public Task<IReadOnlyList<ImportItemRecord>> ListImportItemsAsync(ImportJobId jobId, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<ImportItemRecord>>([]);
        public Task CreateRestoreJobAsync(RestoreJobRecord job, IReadOnlyList<RestoreItemRecord> items, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task UpdateRestoreJobAndItemsAsync(RestoreJobRecord job, IReadOnlyList<RestoreItemRecord> items, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<RestoreJobRecord>> ListRestoreJobsAsync(LibraryId libraryId, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<RestoreJobRecord>>([]);
        public Task<IReadOnlyList<RestoreItemRecord>> ListRestoreItemsAsync(RestoreJobId jobId, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<RestoreItemRecord>>([]);
        public Task<RestoreJobRecord?> GetRestoreJobByBatchIdAsync(Guid batchId, CancellationToken cancellationToken = default) => Task.FromResult<RestoreJobRecord?>(null);
    }
}
