using AppleLive.Core.Models;

namespace AppleLive.Core.Domain;

public static class CaptureTimeResolver
{
    public sealed record ResolvedCaptureTime(
        DateTimeOffset CaptureSortTimeUtc,
        int? CaptureOffsetMinutes,
        CaptureTimeSource Source);

    public static ResolvedCaptureTime Resolve(
        DateTimeOffset? exifDateTimeOriginal,
        DateTimeOffset? quickTimeCreationDate,
        DateTimeOffset? fileModifiedUtc,
        int? explicitOffsetMinutes = null)
    {
        if (exifDateTimeOriginal is { } exif)
        {
            var offset = explicitOffsetMinutes ?? (int)exif.Offset.TotalMinutes;
            return new ResolvedCaptureTime(exif.ToUniversalTime(), offset, CaptureTimeSource.ExifDateTimeOriginal);
        }

        if (quickTimeCreationDate is { } qt)
        {
            var offset = explicitOffsetMinutes ?? (int)qt.Offset.TotalMinutes;
            return new ResolvedCaptureTime(qt.ToUniversalTime(), offset, CaptureTimeSource.QuickTimeCreationDate);
        }

        if (fileModifiedUtc is { } mod)
        {
            return new ResolvedCaptureTime(mod.ToUniversalTime(), null, CaptureTimeSource.FileModifiedUtc);
        }

        return new ResolvedCaptureTime(DateTimeOffset.UnixEpoch, null, CaptureTimeSource.Unknown);
    }

    public static string FormatLocalDisplayTime(DateTimeOffset captureSortTimeUtc, int? captureOffsetMinutes, TimeZoneInfo localZone)
    {
        if (captureOffsetMinutes is { } offsetMins)
        {
            var offset = TimeSpan.FromMinutes(offsetMins);
            return captureSortTimeUtc.ToOffset(offset).ToString("yyyy-MM-dd HH:mm:ss");
        }

        return TimeZoneInfo.ConvertTime(captureSortTimeUtc, localZone).ToString("yyyy-MM-dd HH:mm:ss");
    }
}
