using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using AppleLive.Core.Abstractions;
using AppleLive.Core.Models;
using AppleLive.Infrastructure.Persistence;
using ImageMagick;
using SkiaSharp;

namespace AppleLive.Infrastructure.Imaging;

public sealed class WicShellThumbnailService : IThumbnailService
{
    private const string DecoderProfileVersion = "v3";

    private readonly AppDataPaths _paths;
    private readonly IAppSettingsStore _settingsStore;
    private readonly IEngineManager? _engineManager;
    private readonly SemaphoreSlim _decodeSemaphore = new(4, 4);
    private readonly SemaphoreSlim _evictGate = new(1, 1);

    public WicShellThumbnailService(
        AppDataPaths paths,
        IAppSettingsStore settingsStore,
        IEngineManager? engineManager = null)
    {
        _paths = paths;
        _settingsStore = settingsStore;
        _engineManager = engineManager;
    }

    public async Task<ThumbnailResult> GetOrCreateThumbnailAsync(
        LibraryId libraryId,
        string fullFilePath,
        string relativePath,
        long sizeBytes,
        DateTimeOffset modifiedUtc,
        SniffedMediaInfo sniffed,
        int maxPixelSize = 360,
        CancellationToken cancellationToken = default)
    {
        var settings = await _settingsStore.LoadAsync(cancellationToken).ConfigureAwait(false);
        var cacheDir = _paths.GetDefaultCacheDirectory(libraryId, settings.CustomCacheDirectory);
        Directory.CreateDirectory(cacheDir);

        var cacheKey = ComputeCacheKey(relativePath, sizeBytes, modifiedUtc, maxPixelSize);
        var cachedPath = Path.Combine(cacheDir, cacheKey + ".jpg");

        if (File.Exists(cachedPath))
        {
            TryTouchAccessTime(cachedPath);
            return new ThumbnailResult(true, cachedPath, DecodeFailureKind.None, null);
        }

        if (!File.Exists(fullFilePath))
        {
            return new ThumbnailResult(false, null, DecodeFailureKind.FileMissing, "原始文件不存在或硬盘已离线");
        }

        await _decodeSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (File.Exists(cachedPath))
            {
                return new ThumbnailResult(true, cachedPath, DecodeFailureKind.None, null);
            }

            cancellationToken.ThrowIfCancellationRequested();

            var encoded = await Task.Run(
                () => GenerateThumbnailJpegBytes(fullFilePath, sniffed, maxPixelSize, cancellationToken),
                cancellationToken).ConfigureAwait(false);

            if (!encoded.Success || encoded.JpegBytes is null)
            {
                return new ThumbnailResult(false, null, encoded.FailureKind, encoded.Error);
            }

            var tmpPath = Path.Combine(cacheDir, $".{cacheKey}.{Guid.NewGuid():N}.tmp");
            try
            {
                await File.WriteAllBytesAsync(tmpPath, encoded.JpegBytes, cancellationToken).ConfigureAwait(false);
                File.Move(tmpPath, cachedPath, overwrite: true);
            }
            catch
            {
                try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { /* ignore */ }
                throw;
            }

            _ = EnforceCacheBudgetAsync(cacheDir, settings.ThumbnailCacheMaxBytes, cancellationToken);
            return new ThumbnailResult(true, cachedPath, DecodeFailureKind.None, null);
        }
        finally
        {
            _decodeSemaphore.Release();
        }
    }

    public async Task<ImageDecodeResult> DecodeFullImageAsync(
        string fullFilePath,
        SniffedMediaInfo sniffed,
        int maxPixelWidth = 3840,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(fullFilePath))
        {
            return new ImageDecodeResult(false, null, 0, 0, 0, DecodeFailureKind.FileMissing, "文件不存在或外置硬盘离线");
        }

        await _decodeSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() => DecodeImageSync(fullFilePath, sniffed, maxPixelWidth, cancellationToken), cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _decodeSemaphore.Release();
        }
    }

    public async Task<long> GetCacheSizeBytesAsync(LibraryId libraryId, CancellationToken cancellationToken = default)
    {
        var settings = await _settingsStore.LoadAsync(cancellationToken).ConfigureAwait(false);
        var cacheDir = _paths.GetDefaultCacheDirectory(libraryId, settings.CustomCacheDirectory);
        if (!Directory.Exists(cacheDir)) return 0;

        return await Task.Run(() =>
            Directory.GetFiles(cacheDir, "*.jpg")
                .Sum(f => new FileInfo(f).Length), cancellationToken).ConfigureAwait(false);
    }

    public async Task ClearCacheAsync(LibraryId libraryId, CancellationToken cancellationToken = default)
    {
        var settings = await _settingsStore.LoadAsync(cancellationToken).ConfigureAwait(false);
        var cacheDir = _paths.GetDefaultCacheDirectory(libraryId, settings.CustomCacheDirectory);
        if (!Directory.Exists(cacheDir)) return;

        await _evictGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            foreach (var file in Directory.GetFiles(cacheDir))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try { File.Delete(file); } catch { /* ignore */ }
            }
        }
        finally
        {
            _evictGate.Release();
        }
    }

    public async Task EnforceCacheBudgetAsync(
        string cacheDir,
        long maxBytes,
        CancellationToken cancellationToken = default)
    {
        if (maxBytes <= 0 || !Directory.Exists(cacheDir)) return;

        await _evictGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var files = Directory.GetFiles(cacheDir, "*.jpg")
                .Select(p => new FileInfo(p))
                .OrderBy(f => f.LastAccessTimeUtc)
                .ThenBy(f => f.LastWriteTimeUtc)
                .ToList();

            long total = files.Sum(f => f.Length);
            foreach (var file in files)
            {
                if (total <= maxBytes) break;
                try
                {
                    var len = file.Length;
                    file.Delete();
                    total -= len;
                }
                catch
                {
                    // Skip locked file
                }
            }
        }
        finally
        {
            _evictGate.Release();
        }
    }

    private (bool Success, byte[]? JpegBytes, DecodeFailureKind FailureKind, string? Error) GenerateThumbnailJpegBytes(
        string fullFilePath,
        SniffedMediaInfo sniffed,
        int maxPixelSize,
        CancellationToken cancellationToken)
    {
        var shellFrame = TryExtractShellBgra32(fullFilePath, maxPixelSize);
        if (shellFrame is { } sf)
        {
            return (true, EncodeBgra32ToJpeg(sf.Pixels, sf.Width, sf.Height), DecodeFailureKind.None, null);
        }

        if (sniffed.IsVideo)
        {
            var ffFrame = TryExtractVideoFrameWithFFmpeg(fullFilePath, maxPixelSize, cancellationToken);
            if (ffFrame is { } ff)
            {
                return (true, EncodeBgra32ToJpeg(ff.Pixels, ff.Width, ff.Height), DecodeFailureKind.None, null);
            }

            return (false, null, DecodeFailureKind.MissingHevcCodec,
                "系统未能提取该视频的封面帧，请在「依赖引擎」安装 FFmpeg 或安装 Windows HEVC 视频扩展");
        }

        var decoded = DecodeStillToBgra32(fullFilePath, sniffed, maxPixelSize);
        if (decoded.IsSuccess && decoded.Bgra32Pixels is not null)
        {
            return (true, EncodeBgra32ToJpeg(decoded.Bgra32Pixels, decoded.Width, decoded.Height), DecodeFailureKind.None, null);
        }

        return (false, null, decoded.FailureKind, decoded.ErrorMessage);
    }

    private ImageDecodeResult DecodeImageSync(
        string fullFilePath,
        SniffedMediaInfo sniffed,
        int maxPixelWidth,
        CancellationToken cancellationToken)
    {
        if (sniffed.IsVideo)
        {
            var targetSize = maxPixelWidth > 0 ? Math.Min(maxPixelWidth, 1920) : 1920;
            var cover = TryExtractShellBgra32(fullFilePath, targetSize)
                ?? TryExtractVideoFrameWithFFmpeg(fullFilePath, targetSize, cancellationToken);

            if (cover is not { } frame)
            {
                return new ImageDecodeResult(
                    false,
                    null,
                    0,
                    0,
                    0,
                    DecodeFailureKind.MissingHevcCodec,
                    "未能提取该视频的封面帧，可点击播放直接尝试解码，或在「依赖引擎」安装 FFmpeg。");
            }

            return new ImageDecodeResult(true, frame.Pixels, frame.Width, frame.Height, frame.Width * 4, DecodeFailureKind.None, null);
        }

        return DecodeStillToBgra32(fullFilePath, sniffed, maxPixelWidth);
    }

    private static ImageDecodeResult DecodeStillToBgra32(
        string fullFilePath,
        SniffedMediaInfo sniffed,
        int maxPixelWidth)
    {
        // Fast path for JPEG / PNG / WebP / BMP / GIF via SkiaSharp
        if (!string.Equals(sniffed.FormatName, "HEIC", StringComparison.OrdinalIgnoreCase))
        {
            var skiaResult = TryDecodeWithSkia(fullFilePath, maxPixelWidth);
            if (skiaResult is not null)
            {
                return skiaResult;
            }
        }

        // Offline Magick.NET (libheif) path for HEIC/HEIF or formats Skia could not decode
        try
        {
            using var image = new MagickImage(fullFilePath);
            image.AutoOrient();

            if (maxPixelWidth > 0 && Math.Max(image.Width, image.Height) > (uint)maxPixelWidth)
            {
                image.Resize(new MagickGeometry((uint)maxPixelWidth, (uint)maxPixelWidth) { Greater = true });
            }

            var width = (int)image.Width;
            var height = (int)image.Height;
            if (width <= 0 || height <= 0)
            {
                return new ImageDecodeResult(false, null, 0, 0, 0, DecodeFailureKind.CorruptedFile, "图像不包含有效像素帧");
            }

            using var pixels = image.GetPixelsUnsafe();
            var bgra = pixels.ToByteArray(PixelMapping.BGRA)
                ?? throw new InvalidOperationException("图像像素导出失败");

            return new ImageDecodeResult(true, bgra, width, height, width * 4, DecodeFailureKind.None, null);
        }
        catch (MagickException ex)
        {
            return new ImageDecodeResult(false, null, 0, 0, 0, DecodeFailureKind.CorruptedFile, $"图像解码失败（原文件已保留）：{ex.Message}");
        }
        catch (Exception ex)
        {
            return new ImageDecodeResult(false, null, 0, 0, 0, DecodeFailureKind.CorruptedFile, $"读取文件失败：{ex.Message}");
        }
    }

    private static ImageDecodeResult? TryDecodeWithSkia(string fullFilePath, int maxPixelWidth)
    {
        try
        {
            using var fs = new FileStream(fullFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var codec = SKCodec.Create(fs);
            if (codec is null)
            {
                return null;
            }

            var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var decoded = SKBitmap.Decode(codec, info);
            if (decoded is null || decoded.Width <= 0 || decoded.Height <= 0)
            {
                return null;
            }

            var origin = codec.EncodedOrigin;
            var swapsAxes = origin is SKEncodedOrigin.LeftTop
                or SKEncodedOrigin.RightTop
                or SKEncodedOrigin.RightBottom
                or SKEncodedOrigin.LeftBottom;

            var orientedW = swapsAxes ? decoded.Height : decoded.Width;
            var orientedH = swapsAxes ? decoded.Width : decoded.Height;

            var maxDim = Math.Max(orientedW, orientedH);
            var scale = maxPixelWidth > 0 && maxDim > maxPixelWidth ? (float)maxPixelWidth / maxDim : 1f;
            var targetW = Math.Max(1, (int)Math.Round(orientedW * scale));
            var targetH = Math.Max(1, (int)Math.Round(orientedH * scale));

            if (origin == SKEncodedOrigin.TopLeft && scale == 1f)
            {
                var bytes = decoded.GetPixelSpan().ToArray();
                ForceOpaqueAlpha(bytes);
                return new ImageDecodeResult(true, bytes, decoded.Width, decoded.Height, decoded.Width * 4, DecodeFailureKind.None, null);
            }

            var outInfo = new SKImageInfo(targetW, targetH, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var target = new SKBitmap(outInfo);
            using (var canvas = new SKCanvas(target))
            {
                canvas.Clear(SKColors.Black);
                canvas.Scale(scale, scale);
                ApplySkiaOriginTransform(canvas, origin, decoded.Width, decoded.Height);
                using var paint = new SKPaint { IsAntialias = true };
                canvas.DrawBitmap(decoded, 0, 0, paint);
            }

            var resultBytes = target.GetPixelSpan().ToArray();
            ForceOpaqueAlpha(resultBytes);
            return new ImageDecodeResult(true, resultBytes, targetW, targetH, targetW * 4, DecodeFailureKind.None, null);
        }
        catch
        {
            return null;
        }
    }

    private static void ApplySkiaOriginTransform(SKCanvas canvas, SKEncodedOrigin origin, int srcWidth, int srcHeight)
    {
        switch (origin)
        {
            case SKEncodedOrigin.TopRight:
                canvas.Translate(srcWidth, 0);
                canvas.Scale(-1, 1);
                break;
            case SKEncodedOrigin.BottomRight:
                canvas.Translate(srcWidth, srcHeight);
                canvas.RotateDegrees(180);
                break;
            case SKEncodedOrigin.BottomLeft:
                canvas.Translate(0, srcHeight);
                canvas.Scale(1, -1);
                break;
            case SKEncodedOrigin.LeftTop:
                canvas.RotateDegrees(90);
                canvas.Scale(1, -1);
                break;
            case SKEncodedOrigin.RightTop:
                canvas.Translate(srcHeight, 0);
                canvas.RotateDegrees(90);
                break;
            case SKEncodedOrigin.RightBottom:
                canvas.Translate(srcHeight, srcWidth);
                canvas.RotateDegrees(270);
                canvas.Scale(1, -1);
                break;
            case SKEncodedOrigin.LeftBottom:
                canvas.Translate(0, srcWidth);
                canvas.RotateDegrees(270);
                break;
        }
    }

    private (byte[] Pixels, int Width, int Height)? TryExtractVideoFrameWithFFmpeg(
        string filePath,
        int maxPixelSize,
        CancellationToken cancellationToken)
    {
        var ffmpegPath = _engineManager?.ResolveFFmpegExePath();
        if (string.IsNullOrWhiteSpace(ffmpegPath) || !File.Exists(ffmpegPath))
        {
            return null;
        }

        return RunFFmpegPoster(ffmpegPath, filePath, maxPixelSize, seekSeconds: "0.2", cancellationToken)
            ?? RunFFmpegPoster(ffmpegPath, filePath, maxPixelSize, seekSeconds: null, cancellationToken);
    }

    private static (byte[] Pixels, int Width, int Height)? RunFFmpegPoster(
        string ffmpegPath,
        string filePath,
        int maxPixelSize,
        string? seekSeconds,
        CancellationToken cancellationToken)
    {
        try
        {
            var psi = new ProcessStartInfo(ffmpegPath)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = false,
                CreateNoWindow = true
            };

            psi.ArgumentList.Add("-hide_banner");
            psi.ArgumentList.Add("-loglevel");
            psi.ArgumentList.Add("error");
            if (!string.IsNullOrWhiteSpace(seekSeconds))
            {
                psi.ArgumentList.Add("-ss");
                psi.ArgumentList.Add(seekSeconds);
            }
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add(filePath);
            psi.ArgumentList.Add("-frames:v");
            psi.ArgumentList.Add("1");
            if (maxPixelSize > 0)
            {
                psi.ArgumentList.Add("-vf");
                psi.ArgumentList.Add($"scale='min({maxPixelSize},iw)':'min({maxPixelSize},ih)':force_original_aspect_ratio=decrease");
            }
            psi.ArgumentList.Add("-f");
            psi.ArgumentList.Add("image2pipe");
            psi.ArgumentList.Add("-vcodec");
            psi.ArgumentList.Add("png");
            psi.ArgumentList.Add("-");

            using var proc = Process.Start(psi);
            if (proc is null) return null;

            using var ms = new MemoryStream();
            var copyTask = proc.StandardOutput.BaseStream.CopyToAsync(ms, cancellationToken);
            var errTask = proc.StandardError.ReadToEndAsync(cancellationToken);

            if (!proc.WaitForExit(8000))
            {
                try { proc.Kill(entireProcessTree: true); } catch { /* ignore */ }
                return null;
            }

            copyTask.GetAwaiter().GetResult();
            _ = errTask.GetAwaiter().GetResult();

            if (proc.ExitCode != 0 || ms.Length == 0)
            {
                return null;
            }

            var pngBytes = ms.ToArray();
            using var bitmap = SKBitmap.Decode(pngBytes);
            if (bitmap is null || bitmap.Width <= 0 || bitmap.Height <= 0)
            {
                return null;
            }

            if (bitmap.ColorType != SKColorType.Bgra8888)
            {
                var targetInfo = new SKImageInfo(bitmap.Width, bitmap.Height, SKColorType.Bgra8888, SKAlphaType.Opaque);
                using var converted = new SKBitmap(targetInfo);
                if (!bitmap.CopyTo(converted, SKColorType.Bgra8888))
                {
                    return null;
                }
                var px = converted.GetPixelSpan().ToArray();
                ForceOpaqueAlpha(px);
                return (px, converted.Width, converted.Height);
            }

            var bgra = bitmap.GetPixelSpan().ToArray();
            ForceOpaqueAlpha(bgra);
            return (bgra, bitmap.Width, bitmap.Height);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    private static byte[] EncodeBgra32ToJpeg(byte[] bgraPixels, int width, int height, int quality = 84)
    {
        var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque);
        using var image = SKImage.FromPixelCopy(info, bgraPixels, width * 4);
        using var data = image.Encode(SKEncodedImageFormat.Jpeg, quality);
        return data.ToArray();
    }

    private static (byte[] Pixels, int Width, int Height)? TryExtractShellBgra32(string filePath, int size)
    {
        var iid = typeof(IShellItemImageFactory).GUID;
        if (SHCreateItemFromParsingName(filePath, IntPtr.Zero, ref iid, out var factory) != 0 || factory is null)
        {
            return null;
        }

        var hBitmap = IntPtr.Zero;
        var hdc = IntPtr.Zero;
        try
        {
            var hr = factory.GetImage(new SIZE(size, size), SIIGBF.SIIGBF_THUMBNAILONLY | SIIGBF.SIIGBF_RESIZETOFIT, out hBitmap);
            if (hr != 0 || hBitmap == IntPtr.Zero)
            {
                return null;
            }

            if (GetObject(hBitmap, Marshal.SizeOf<BITMAP>(), out var bm) == 0 || bm.bmWidth <= 0 || bm.bmHeight <= 0)
            {
                return null;
            }

            var width = bm.bmWidth;
            var height = bm.bmHeight;
            var pixels = new byte[width * height * 4];

            var bmi = new BITMAPINFO
            {
                bmiHeader = new BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = width,
                    biHeight = -height, // top-down DIB
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0 // BI_RGB
                }
            };

            hdc = GetDC(IntPtr.Zero);
            var scanLines = GetDIBits(hdc, hBitmap, 0, (uint)height, pixels, ref bmi, 0);
            if (scanLines == 0)
            {
                return null;
            }

            ForceOpaqueAlpha(pixels);
            return (pixels, width, height);
        }
        catch
        {
            return null;
        }
        finally
        {
            if (hdc != IntPtr.Zero)
            {
                ReleaseDC(IntPtr.Zero, hdc);
            }
            if (hBitmap != IntPtr.Zero)
            {
                DeleteObject(hBitmap);
            }
            Marshal.ReleaseComObject(factory);
        }
    }

    private static void ForceOpaqueAlpha(byte[] bgraPixels)
    {
        for (var i = 3; i < bgraPixels.Length; i += 4)
        {
            bgraPixels[i] = 255;
        }
    }

    public static string ComputeCacheKey(string relativePath, long sizeBytes, DateTimeOffset modifiedUtc, int maxPixelSize)
    {
        var input = $"{relativePath.Replace('\\', '/')}|{sizeBytes}|{modifiedUtc.UtcTicks}|{maxPixelSize}|{DecoderProfileVersion}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexStringLower(hash)[..20];
    }

    private static void TryTouchAccessTime(string path)
    {
        try { File.SetLastAccessTimeUtc(path, DateTime.UtcNow); } catch { /* ignore */ }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SHCreateItemFromParsingName(
        [MarshalAs(UnmanagedType.LPWStr)] string pszPath,
        IntPtr pbc,
        ref Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory? ppv);

    [DllImport("gdi32.dll")]
    private static extern int GetObject(IntPtr hgdiobj, int cbBuffer, out BITMAP lpvObject);

    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(
        IntPtr hdc,
        IntPtr hbm,
        uint start,
        uint cLines,
        [Out] byte[] lpvBits,
        ref BITMAPINFO lpbmi,
        uint usage);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b")]
    private interface IShellItemImageFactory
    {
        [PreserveSig]
        int GetImage(
            [In] SIZE size,
            [In] SIIGBF flags,
            out IntPtr phbm);
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct SIZE(int cx, int cy)
    {
        public readonly int cx = cx;
        public readonly int cy = cy;
    }

    [Flags]
    private enum SIIGBF
    {
        SIIGBF_RESIZETOFIT = 0x00,
        SIIGBF_THUMBNAILONLY = 0x08
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAP
    {
        public int bmType;
        public int bmWidth;
        public int bmHeight;
        public int bmWidthBytes;
        public ushort bmPlanes;
        public ushort bmBitsPixel;
        public IntPtr bmBits;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public uint bmiColors;
    }
}
