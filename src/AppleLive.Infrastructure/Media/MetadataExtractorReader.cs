using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.Text;
using AppleLive.Core.Abstractions;
using AppleLive.Core.Domain;
using AppleLive.Core.Models;
using MetadataExtractor;
using MetadataExtractor.Formats.Exif;
using MetadataExtractor.Formats.Exif.Makernotes;
using MetadataExtractor.Formats.QuickTime;

namespace AppleLive.Infrastructure.Media;

public sealed class MetadataExtractorReader : IImageMetadataReader
{
    public async Task<MediaMetadata> ReadMetadataAsync(
        string fullPath,
        SniffedMediaInfo sniffed,
        CancellationToken cancellationToken = default)
    {
        return await Task.Run(() => ReadMetadataSync(fullPath, sniffed), cancellationToken).ConfigureAwait(false);
    }

    public async Task<MediaBasicInfo> ReadBasicInfoAsync(
        string fullPath,
        SniffedMediaInfo sniffed,
        long primarySizeBytes,
        long? pairedVideoSizeBytes,
        double? durationSeconds,
        string relativePath,
        CancellationToken cancellationToken = default)
    {
        return await Task.Run(
            () => ReadBasicInfoSync(fullPath, sniffed, primarySizeBytes, pairedVideoSizeBytes, durationSeconds, relativePath),
            cancellationToken).ConfigureAwait(false);
    }

    private static MediaBasicInfo ReadBasicInfoSync(
        string fullPath,
        SniffedMediaInfo sniffed,
        long primarySizeBytes,
        long? pairedVideoSizeBytes,
        double? durationSeconds,
        string relativePath)
    {
        if (!File.Exists(fullPath))
        {
            return new MediaBasicInfo(
                null, null, null, null, null, null, null, null,
                false, null, null, sniffed.FormatName, primarySizeBytes, pairedVideoSizeBytes, durationSeconds, relativePath);
        }

        var badge = MediaBadgeInspector.TryInspectFile(fullPath);

        string? make = null;
        string? model = null;
        string? lensModel = null;
        string? focalLength = null;
        string? aperture = null;
        string? shutterSpeed = null;
        string? isoDisplay = null;
        int? width = null;
        int? height = null;
        var orientation = 1;

        try
        {
            var directories = ImageMetadataReader.ReadMetadata(fullPath);

            var exifIfd0 = directories.OfType<ExifIfd0Directory>().FirstOrDefault();
            if (exifIfd0 is not null)
            {
                make = exifIfd0.GetString(ExifDirectoryBase.TagMake)?.Trim();
                model = exifIfd0.GetString(ExifDirectoryBase.TagModel)?.Trim();
                if (exifIfd0.TryGetInt32(ExifDirectoryBase.TagOrientation, out var ori) && ori is >= 1 and <= 8)
                {
                    orientation = ori;
                }
                if (exifIfd0.TryGetInt32(ExifDirectoryBase.TagImageWidth, out var iw) && iw > 0) width = iw;
                if (exifIfd0.TryGetInt32(ExifDirectoryBase.TagImageHeight, out var ih) && ih > 0) height = ih;
            }

            var exifSubIfd = directories.OfType<ExifSubIfdDirectory>().FirstOrDefault();
            if (exifSubIfd is not null)
            {
                if (exifSubIfd.TryGetInt32(ExifDirectoryBase.TagExifImageWidth, out var ew) && ew > 0) width = ew;
                if (exifSubIfd.TryGetInt32(ExifDirectoryBase.TagExifImageHeight, out var eh) && eh > 0) height = eh;

                lensModel = exifSubIfd.GetString(ExifDirectoryBase.TagLensModel)?.Trim();

                if (exifSubIfd.TryGetInt32(ExifDirectoryBase.Tag35MMFilmEquivFocalLength, out var fl35) && fl35 > 0)
                {
                    focalLength = $"{fl35}mm";
                }
                else if (exifSubIfd.TryGetDouble(ExifDirectoryBase.TagFocalLength, out var fl) && fl > 0)
                {
                    focalLength = $"{fl:0.#}mm";
                }

                if (exifSubIfd.TryGetDouble(ExifDirectoryBase.TagFNumber, out var fNum) && fNum > 0)
                {
                    aperture = $"f/{fNum:0.#}";
                }

                if (exifSubIfd.TryGetDouble(ExifDirectoryBase.TagExposureTime, out var exp) && exp > 0)
                {
                    shutterSpeed = exp < 0.5
                        ? $"1/{Math.Max(1, (int)Math.Round(1.0 / exp))}s"
                        : $"{exp:0.##}s";
                }

                if (exifSubIfd.TryGetInt32(ExifDirectoryBase.TagIsoEquivalent, out var iso) && iso > 0)
                {
                    isoDisplay = $"ISO {iso}";
                }
            }

            if (orientation is 5 or 6 or 7 or 8 && width.HasValue && height.HasValue)
            {
                (width, height) = (height, width);
            }

            if (sniffed.IsVideo)
            {
                var qtMeta = directories.OfType<QuickTimeMetadataHeaderDirectory>().FirstOrDefault();
                if (qtMeta is not null)
                {
                    foreach (var tag in qtMeta.Tags)
                    {
                        if (make is null && string.Equals(tag.Name, "Make", StringComparison.OrdinalIgnoreCase))
                        {
                            make = tag.Description?.Trim();
                        }
                        else if (model is null && string.Equals(tag.Name, "Model", StringComparison.OrdinalIgnoreCase))
                        {
                            model = tag.Description?.Trim();
                        }
                    }
                }

                if (width is null || height is null)
                {
                    foreach (var track in directories.OfType<QuickTimeTrackHeaderDirectory>())
                    {
                        if (track.TryGetInt32(QuickTimeTrackHeaderDirectory.TagWidth, out var tw) && tw > 0 &&
                            track.TryGetInt32(QuickTimeTrackHeaderDirectory.TagHeight, out var th) && th > 0)
                        {
                            width = tw;
                            height = th;
                            break;
                        }
                    }
                }

                var qtRot = QuickTimeTransformReader.TryReadFromFile(fullPath).RotationDegrees;
                if (qtRot is 90 or 270 && width.HasValue && height.HasValue)
                {
                    (width, height) = (height, width);
                }
            }
        }
        catch
        {
            // Keep metadata extraction fault-tolerant
        }

        var cameraDisplay = FormatCameraDisplay(make, model);
        return new MediaBasicInfo(
            cameraDisplay,
            string.IsNullOrWhiteSpace(lensModel) ? null : lensModel,
            focalLength,
            aperture,
            shutterSpeed,
            isoDisplay,
            width,
            height,
            badge.IsHdr,
            badge.HdrBadgeLabel,
            badge.HdrDetailDescription,
            sniffed.FormatName,
            primarySizeBytes,
            pairedVideoSizeBytes,
            durationSeconds,
            relativePath);
    }

    private static string? FormatCameraDisplay(string? make, string? model)
    {
        if (string.IsNullOrWhiteSpace(model))
        {
            return string.IsNullOrWhiteSpace(make) ? null : make;
        }

        if (string.IsNullOrWhiteSpace(make))
        {
            return model;
        }

        if (model.StartsWith(make, StringComparison.OrdinalIgnoreCase) ||
            (string.Equals(make, "Apple", StringComparison.OrdinalIgnoreCase) &&
             (model.StartsWith("iPhone", StringComparison.OrdinalIgnoreCase) ||
              model.StartsWith("iPad", StringComparison.OrdinalIgnoreCase))))
        {
            return model;
        }

        return $"{make} {model}";
    }

    private static MediaMetadata ReadMetadataSync(string fullPath, SniffedMediaInfo sniffed)
    {
        if (!File.Exists(fullPath))
        {
            return new MediaMetadata(
                null, null, CaptureTimeSource.Unknown, null, null, 1, null, null,
                sniffed.FormatName, DecodeFailureKind.FileMissing, "文件不存在");
        }

        DateTimeOffset? exifDate = null;
        int? offsetMinutes = null;
        DateTimeOffset? qtDate = null;
        int? width = null;
        int? height = null;
        int orientation = 1;
        double? durationSeconds = null;
        string? appleContentId = null;

        try
        {
            var directories = ImageMetadataReader.ReadMetadata(fullPath);

            var exifSubIfd = directories.OfType<ExifSubIfdDirectory>().FirstOrDefault();
            if (exifSubIfd is not null)
            {
                var offsetStr = exifSubIfd.GetString(ExifDirectoryBase.TagTimeZoneOriginal)
                    ?? exifSubIfd.GetString(ExifDirectoryBase.TagTimeZone);
                offsetMinutes = TryParseExifOffset(offsetStr);

                if (exifSubIfd.TryGetDateTime(ExifDirectoryBase.TagDateTimeOriginal, out var dt))
                {
                    var offset = offsetMinutes.HasValue ? TimeSpan.FromMinutes(offsetMinutes.Value) : TimeZoneInfo.Local.GetUtcOffset(dt);
                    exifDate = new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Unspecified), offset);
                }

                if (exifSubIfd.TryGetInt32(ExifDirectoryBase.TagExifImageWidth, out var ew) && ew > 0) width = ew;
                if (exifSubIfd.TryGetInt32(ExifDirectoryBase.TagExifImageHeight, out var eh) && eh > 0) height = eh;
            }

            var exifIfd0 = directories.OfType<ExifIfd0Directory>().FirstOrDefault();
            if (exifIfd0 is not null)
            {
                if (exifIfd0.TryGetInt32(ExifDirectoryBase.TagOrientation, out var ori) && ori is >= 1 and <= 8)
                {
                    orientation = ori;
                }

                if (width is null && exifIfd0.TryGetInt32(ExifDirectoryBase.TagImageWidth, out var iw) && iw > 0) width = iw;
                if (height is null && exifIfd0.TryGetInt32(ExifDirectoryBase.TagImageHeight, out var ih) && ih > 0) height = ih;
            }

            var appleMaker = directories.OfType<AppleMakernoteDirectory>().FirstOrDefault();
            if (appleMaker is not null)
            {
                // Apple Makernote Tag 17 (0x0011) is ContentIdentifier
                appleContentId = appleMaker.GetString(17)?.Trim();
            }

            var qtMovieHeader = directories.OfType<QuickTimeMovieHeaderDirectory>().FirstOrDefault();
            if (qtMovieHeader is not null)
            {
                if (qtMovieHeader.TryGetDateTime(QuickTimeMovieHeaderDirectory.TagCreated, out var created) &&
                    created.Year >= 1970)
                {
                    qtDate = new DateTimeOffset(DateTime.SpecifyKind(created, DateTimeKind.Utc));
                }

                if (qtMovieHeader.TryGetInt64(QuickTimeMovieHeaderDirectory.TagDuration, out var rawDur) &&
                    qtMovieHeader.TryGetInt64(QuickTimeMovieHeaderDirectory.TagTimeScale, out var ts) &&
                    ts > 0)
                {
                    durationSeconds = (double)rawDur / ts;
                }
            }

            var qtMeta = directories.OfType<QuickTimeMetadataHeaderDirectory>().FirstOrDefault();
            if (qtMeta is not null)
            {
                foreach (var tag in qtMeta.Tags)
                {
                    if (tag.Name.Contains("Content Identifier", StringComparison.OrdinalIgnoreCase) ||
                        tag.Name.Contains("content.identifier", StringComparison.OrdinalIgnoreCase))
                    {
                        appleContentId ??= tag.Description?.Trim();
                    }
                    else if (qtDate is null && tag.Name.Contains("Creation Date", StringComparison.OrdinalIgnoreCase) &&
                             DateTimeOffset.TryParse(tag.Description, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsedQt))
                    {
                        qtDate = parsedQt;
                        offsetMinutes ??= (int)parsedQt.Offset.TotalMinutes;
                    }
                }
            }
        }
        catch
        {
            // Keep metadata reading fault-tolerant for corrupted files (NFR-010)
        }

        // Pure-C# ISO-BMFF fallback for QuickTime MOV/MP4 content identifier & duration
        if (sniffed.IsVideo && (appleContentId is null || durationSeconds is null))
        {
            try
            {
                var iso = TryReadQuickTimeAtoms(fullPath);
                appleContentId ??= iso.ContentIdentifier;
                durationSeconds ??= iso.DurationSeconds;
                qtDate ??= iso.CreationDate;
            }
            catch
            {
                // Ignore malformed box structures
            }
        }

        var source = exifDate.HasValue
            ? CaptureTimeSource.ExifDateTimeOriginal
            : qtDate.HasValue
                ? CaptureTimeSource.QuickTimeCreationDate
                : CaptureTimeSource.Unknown;

        return new MediaMetadata(
            exifDate ?? qtDate,
            offsetMinutes,
            source,
            width,
            height,
            orientation,
            durationSeconds,
            string.IsNullOrWhiteSpace(appleContentId) ? null : appleContentId,
            sniffed.FormatName,
            sniffed.IsHeaderValid ? DecodeFailureKind.None : DecodeFailureKind.CorruptedFile,
            sniffed.IsHeaderValid ? null : "文件头不完整或格式无法识别");
    }

    private static int? TryParseExifOffset(string? offsetStr)
    {
        if (string.IsNullOrWhiteSpace(offsetStr)) return null;
        var clean = offsetStr.Trim();
        if (clean.Length < 6) return null;
        var sign = clean[0] == '-' ? -1 : 1;
        if (clean[0] is not '+' and not '-') return null;
        var parts = clean[1..].Split(':');
        if (parts.Length == 2 &&
            int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var hours) &&
            int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var mins))
        {
            return sign * (hours * 60 + mins);
        }
        return null;
    }

    private sealed record QuickTimeFallbackInfo(string? ContentIdentifier, double? DurationSeconds, DateTimeOffset? CreationDate);

    private static QuickTimeFallbackInfo TryReadQuickTimeAtoms(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        string? contentId = null;
        double? duration = null;
        DateTimeOffset? creationDate = null;
        var keys = new List<string>();

        WalkAtoms(fs, 0, fs.Length, 0, keys, ref contentId, ref duration, ref creationDate);
        return new QuickTimeFallbackInfo(contentId, duration, creationDate);
    }

    private static void WalkAtoms(
        FileStream fs,
        long start,
        long end,
        int depth,
        List<string> keys,
        ref string? contentId,
        ref double? duration,
        ref DateTimeOffset? creationDate)
    {
        if (depth > 6) return;
        Span<byte> header = stackalloc byte[8];
        Span<byte> extHeader = stackalloc byte[8];
        Span<byte> peek = stackalloc byte[8];
        var pos = start;

        while (pos + 8 <= end)
        {
            fs.Position = pos;
            if (fs.Read(header) < 8) break;

            long size = BinaryPrimitives.ReadUInt32BigEndian(header[..4]);
            var type = Encoding.ASCII.GetString(header[4..8]);
            long headerLen = 8;

            if (size == 1)
            {
                if (pos + 16 > end || fs.Read(extHeader) < 8) break;
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(extHeader);
                headerLen = 16;
            }
            else if (size == 0)
            {
                size = end - pos;
            }

            if (size < headerLen || pos + size > end) break;

            var payloadStart = pos + headerLen;
            var payloadLen = size - headerLen;

            if (type is "moov" or "udta" or "ilst")
            {
                WalkAtoms(fs, payloadStart, pos + size, depth + 1, keys, ref contentId, ref duration, ref creationDate);
            }
            else if (type == "meta")
            {
                // QuickTime meta atom may start right away with children (Apple MOV) or have 4-byte version/flags (ISO MP4)
                fs.Position = payloadStart;
                var read = fs.Read(peek);
                var childStart = payloadStart;
                if (read >= 8)
                {
                    var probeType = Encoding.ASCII.GetString(peek[4..8]);
                    if (probeType is not "hdlr" and not "keys" and not "ilst")
                    {
                        childStart += 4;
                    }
                }
                WalkAtoms(fs, childStart, pos + size, depth + 1, keys, ref contentId, ref duration, ref creationDate);
            }
            else if (type == "mvhd" && payloadLen >= 20 && duration is null)
            {
                var buf = new byte[Math.Min(payloadLen, 36)];
                fs.Position = payloadStart;
                if (fs.Read(buf) >= 20)
                {
                    var version = buf[0];
                    if (version == 0 && buf.Length >= 20)
                    {
                        var ts = BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(12, 4));
                        var dur = BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(16, 4));
                        if (ts > 0) duration = (double)dur / ts;
                    }
                    else if (version == 1 && buf.Length >= 32)
                    {
                        var ts = BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(20, 4));
                        var dur = BinaryPrimitives.ReadUInt64BigEndian(buf.AsSpan(24, 8));
                        if (ts > 0) duration = (double)dur / ts;
                    }
                }
            }
            else if (type == "keys" && payloadLen >= 8 && payloadLen <= 65536)
            {
                var buf = new byte[payloadLen];
                fs.Position = payloadStart;
                if (fs.Read(buf) == buf.Length)
                {
                    var count = BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(4, 4));
                    var offset = 8;
                    keys.Clear();
                    for (uint i = 0; i < count && offset + 8 <= buf.Length; i++)
                    {
                        var kSize = (int)BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(offset, 4));
                        if (kSize < 8 || offset + kSize > buf.Length) break;
                        var keyName = Encoding.UTF8.GetString(buf, offset + 8, kSize - 8);
                        keys.Add(keyName);
                        offset += kSize;
                    }
                }
            }
            else if (depth > 0 && keys.Count > 0 && payloadLen >= 16 && payloadLen <= 4096)
            {
                // ilst child: 4-byte 1-based index into keys
                var idx = BinaryPrimitives.ReadInt32BigEndian(header[4..8]);
                if (idx >= 1 && idx <= keys.Count)
                {
                    var keyName = keys[idx - 1];
                    var buf = new byte[payloadLen];
                    fs.Position = payloadStart;
                    if (fs.Read(buf) == buf.Length && buf.Length >= 16 &&
                        buf[4] == (byte)'d' && buf[5] == (byte)'a' && buf[6] == (byte)'t' && buf[7] == (byte)'a')
                    {
                        var value = Encoding.UTF8.GetString(buf, 16, buf.Length - 16).Trim('\0', ' ');
                        if (string.Equals(keyName, "com.apple.quicktime.content.identifier", StringComparison.OrdinalIgnoreCase))
                        {
                            contentId ??= value;
                        }
                        else if (string.Equals(keyName, "com.apple.quicktime.creationdate", StringComparison.OrdinalIgnoreCase) &&
                                 DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt))
                        {
                            creationDate ??= dt;
                        }
                    }
                }
            }

            pos += size;
        }
    }
}
