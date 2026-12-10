using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using AppleLive.Core.Models;
using AppleLive.Infrastructure.Engines;
using AppleLive.Infrastructure.Persistence;
using Xunit;

namespace AppleLive.Infrastructure.Tests;

public sealed class CoreEngineManagerTests
{
    [Fact]
    public async Task ScanAllAsync_ReportsBuiltInHeicDecoderReady()
    {
        using var ws = new TempTestWorkspace();
        var paths = new AppDataPaths(ws.AppDataDir);
        var settingsStore = new AtomicJsonSettingsStore(paths);
        var manager = new CoreEngineManager(
            paths,
            settingsStore,
            phoneSource: null,
            httpClient: new HttpClient(new StubHandler([])),
            libMpvSpec: new EngineArchiveSpec("v1", "https://example.invalid/mpv.zip", "0000", "libmpv-2.dll"),
            ffmpegSpec: new EngineArchiveSpec("v1", "https://example.invalid/ff.zip", "0000", "ffmpeg.exe"),
            smokeTestOverride: (_, _) => (false, "not present"));

        var list = await manager.ScanAllAsync();
        var heic = list.Single(e => e.Kind == EngineKind.HeicDecoder);
        Assert.Equal(EngineState.Ready, heic.State);
        Assert.False(heic.CanOneClickInstall);
    }

    [Fact]
    public async Task InstallEngineAsync_Sha256Mismatch_AbortsAndPreservesExistingVersion()
    {
        using var ws = new TempTestWorkspace();
        var paths = new AppDataPaths(ws.AppDataDir);
        var settingsStore = new AtomicJsonSettingsStore(paths);
        await settingsStore.SaveAsync(new AppSettings(DownloadMirrorBaseUrl: string.Empty));

        var managedDir = Path.Combine(paths.ToolsDirectory, "ffmpeg");
        Directory.CreateDirectory(managedDir);
        var existingExe = Path.Combine(managedDir, "ffmpeg.exe");
        await File.WriteAllTextAsync(existingExe, "OLD-FFMPEG-BINARY");

        var zipBytes = BuildArchiveBytes("bin/ffmpeg.exe", "NEW-BAD-BINARY"u8.ToArray());
        var manager = new CoreEngineManager(
            paths,
            settingsStore,
            phoneSource: null,
            httpClient: new HttpClient(new StubHandler(zipBytes)),
            libMpvSpec: new EngineArchiveSpec("v1", "https://example.invalid/mpv.zip", "0000", "libmpv-2.dll"),
            ffmpegSpec: new EngineArchiveSpec("v2", "https://example.invalid/ff.zip", "deadbeef".PadRight(64, '0'), "ffmpeg.exe"),
            smokeTestOverride: (_, _) => (true, null));

        await Assert.ThrowsAsync<InvalidDataException>(() => manager.InstallEngineAsync(EngineKind.FFmpeg));
        Assert.Equal("OLD-FFMPEG-BINARY", await File.ReadAllTextAsync(existingExe));
        Assert.Empty(Directory.GetDirectories(Path.Combine(paths.ToolsDirectory, ".staging")));
    }

    [Fact]
    public async Task InstallEngineAsync_ValidZipAndSmokeTest_SwapsAtomicallyAndPersistsCustomPath()
    {
        using var ws = new TempTestWorkspace();
        var paths = new AppDataPaths(ws.AppDataDir);
        var settingsStore = new AtomicJsonSettingsStore(paths);
        await settingsStore.SaveAsync(new AppSettings(DownloadMirrorBaseUrl: string.Empty));

        var managedDir = Path.Combine(paths.ToolsDirectory, "ffmpeg");
        Directory.CreateDirectory(managedDir);
        var existingExe = Path.Combine(managedDir, "ffmpeg.exe");
        await File.WriteAllTextAsync(existingExe, "OLD-FFMPEG-BINARY");

        var zipBytes = BuildArchiveBytes("ffmpeg-n8/bin/ffmpeg.exe", "NEW-GOOD-BINARY"u8.ToArray());
        var sha = Convert.ToHexStringLower(SHA256.HashData(zipBytes));

        var manager = new CoreEngineManager(
            paths,
            settingsStore,
            phoneSource: null,
            httpClient: new HttpClient(new StubHandler(zipBytes)),
            libMpvSpec: new EngineArchiveSpec("v1", "https://example.invalid/mpv.zip", "0000", "libmpv-2.dll"),
            ffmpegSpec: new EngineArchiveSpec("v2", "https://example.invalid/ff.zip", sha, "ffmpeg.exe"),
            smokeTestOverride: (_, p) => (File.Exists(p), null));

        var info = await manager.InstallEngineAsync(EngineKind.FFmpeg);
        Assert.Equal(EngineState.Ready, info.State);
        Assert.Equal("NEW-GOOD-BINARY", await File.ReadAllTextAsync(existingExe));
        Assert.Equal(existingExe, manager.ResolveFFmpegExePath());

        var customExe = Path.Combine(ws.Root, "custom", "ffmpeg.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(customExe)!);
        await File.WriteAllTextAsync(customExe, "CUSTOM");

        var customInfo = await manager.SetCustomPathAsync(EngineKind.FFmpeg, customExe);
        Assert.True(customInfo.IsCustomPath);
        Assert.Equal(EngineState.ExternalReused, customInfo.State);
        Assert.Equal(customExe, manager.ResolveFFmpegExePath());
    }

    [Fact]
    public async Task InstallEngineAsync_PrematureDisconnect_ResumesViaHttpRangeAndSucceeds()
    {
        using var ws = new TempTestWorkspace();
        var paths = new AppDataPaths(ws.AppDataDir);
        var settingsStore = new AtomicJsonSettingsStore(paths);
        await settingsStore.SaveAsync(new AppSettings(DownloadMirrorBaseUrl: string.Empty));

        var payloadContent = Enumerable.Range(0, 4096).Select(i => (byte)(i & 0xFF)).ToArray();
        var zipBytes = BuildArchiveBytes("bin/ffmpeg.exe", payloadContent);
        var sha = Convert.ToHexStringLower(SHA256.HashData(zipBytes));

        var splitPoint = zipBytes.Length / 2;
        var handler = new TruncatingRangeHandler(zipBytes, splitPoint);

        var manager = new CoreEngineManager(
            paths,
            settingsStore,
            phoneSource: null,
            httpClient: new HttpClient(handler),
            libMpvSpec: new EngineArchiveSpec("v1", "https://example.invalid/mpv.zip", "0000", "libmpv-2.dll"),
            ffmpegSpec: new EngineArchiveSpec("v2", "https://example.invalid/ff.zip", sha, "ffmpeg.exe"),
            smokeTestOverride: (_, p) => (File.Exists(p), null));

        var info = await manager.InstallEngineAsync(EngineKind.FFmpeg);
        Assert.Equal(EngineState.Ready, info.State);
        Assert.True(handler.ReceivedRangeOffset.HasValue);
        Assert.Equal(splitPoint, handler.ReceivedRangeOffset!.Value);

        var installedBytes = await File.ReadAllBytesAsync(Path.Combine(paths.ToolsDirectory, "ffmpeg", "ffmpeg.exe"));
        Assert.Equal(payloadContent, installedBytes);
    }

    [Fact]
    public async Task InstallEngineAsync_PrimaryMirrorFailsBeforeData_FallsBackToNextMirrorAndSucceeds()
    {
        using var ws = new TempTestWorkspace();
        var paths = new AppDataPaths(ws.AppDataDir);
        var settingsStore = new AtomicJsonSettingsStore(paths);
        await settingsStore.SaveAsync(new AppSettings(DownloadMirrorBaseUrl: "https://ghproxy.net/"));

        var payloadContent = "FALLBACK-GOOD-BINARY"u8.ToArray();
        var zipBytes = BuildArchiveBytes("bin/ffmpeg.exe", payloadContent);
        var sha = Convert.ToHexStringLower(SHA256.HashData(zipBytes));

        var handler = new PrimaryFailsFallbackSucceedsHandler(zipBytes);
        var manager = new CoreEngineManager(
            paths,
            settingsStore,
            phoneSource: null,
            httpClient: new HttpClient(handler),
            libMpvSpec: new EngineArchiveSpec("v1", "https://example.invalid/mpv.zip", "0000", "libmpv-2.dll"),
            ffmpegSpec: new EngineArchiveSpec("v2", "https://example.invalid/ff.zip", sha, "ffmpeg.exe"),
            smokeTestOverride: (_, p) => (File.Exists(p), null));

        var info = await manager.InstallEngineAsync(EngineKind.FFmpeg);
        Assert.Equal(EngineState.Ready, info.State);
        Assert.Equal(1, handler.PrimaryAttempts);
        Assert.Equal(1, handler.FallbackAttempts);

        var installedBytes = await File.ReadAllBytesAsync(Path.Combine(paths.ToolsDirectory, "ffmpeg", "ffmpeg.exe"));
        Assert.Equal(payloadContent, installedBytes);
    }

    private static byte[] BuildArchiveBytes(string entryPath, byte[] content)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = zip.CreateEntry(entryPath);
            using var s = entry.Open();
            s.Write(content, 0, content.Length);
        }
        return ms.ToArray();
    }

    private sealed class StubHandler(byte[] payload) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(payload)
            };
            resp.Content.Headers.ContentLength = payload.Length;
            return Task.FromResult(resp);
        }
    }

    private sealed class TruncatingRangeHandler(byte[] fullPayload, int firstAttemptBytes) : HttpMessageHandler
    {
        private int _attempt;
        public long? ReceivedRangeOffset { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            _attempt++;
            if (_attempt == 1)
            {
                var slice = fullPayload[..firstAttemptBytes];
                var resp = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(slice)
                };
                // Claim full Content-Length while ending early so CoreEngineManager triggers Range resume
                resp.Content.Headers.ContentLength = fullPayload.Length;
                return Task.FromResult(resp);
            }

            var rangeHeader = request.Headers.Range?.Ranges.FirstOrDefault();
            var start = (int)(rangeHeader?.From ?? 0);
            ReceivedRangeOffset = start;
            var remSlice = fullPayload[start..];
            var partial = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(remSlice)
            };
            partial.Content.Headers.ContentRange = new ContentRangeHeaderValue(start, fullPayload.Length - 1, fullPayload.Length);
            partial.Content.Headers.ContentLength = remSlice.Length;
            return Task.FromResult(partial);
        }
    }

    private sealed class PrimaryFailsFallbackSucceedsHandler(byte[] fullPayload) : HttpMessageHandler
    {
        public int PrimaryAttempts { get; private set; }
        public int FallbackAttempts { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (string.Equals(request.RequestUri?.Host, "ghproxy.net", StringComparison.OrdinalIgnoreCase))
            {
                PrimaryAttempts++;
                throw new HttpRequestException("simulated timeout");
            }

            FallbackAttempts++;
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(fullPayload)
            };
            resp.Content.Headers.ContentLength = fullPayload.Length;
            return Task.FromResult(resp);
        }
    }
}
