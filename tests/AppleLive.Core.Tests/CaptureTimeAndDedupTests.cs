using AppleLive.Core.Domain;
using AppleLive.Core.Models;
using Xunit;

namespace AppleLive.Core.Tests;

public sealed class CaptureTimeAndDedupTests
{
    [Fact]
    public void CaptureTimeResolver_RespectsSourcePrecedence()
    {
        var exif = new DateTimeOffset(2026, 10, 1, 12, 0, 0, TimeSpan.FromHours(8));
        var qt = new DateTimeOffset(2026, 10, 2, 12, 0, 0, TimeSpan.Zero);
        var fileMod = new DateTimeOffset(2026, 10, 3, 12, 0, 0, TimeSpan.Zero);

        var r1 = CaptureTimeResolver.Resolve(exif, qt, fileMod);
        Assert.Equal(CaptureTimeSource.ExifDateTimeOriginal, r1.Source);
        Assert.Equal(exif.ToUniversalTime(), r1.CaptureSortTimeUtc);
        Assert.Equal(480, r1.CaptureOffsetMinutes);

        var r2 = CaptureTimeResolver.Resolve(null, qt, fileMod);
        Assert.Equal(CaptureTimeSource.QuickTimeCreationDate, r2.Source);

        var r3 = CaptureTimeResolver.Resolve(null, null, fileMod);
        Assert.Equal(CaptureTimeSource.FileModifiedUtc, r3.Source);
        Assert.Null(r3.CaptureOffsetMinutes);
    }

    [Fact]
    public void DeduplicationEvaluator_NeverSkipsSameNameWithDifferentHash_AndSkipsRenamedSameHash()
    {
        var dev = new DeviceId("dev-1");
        var candidate = new DeviceMediaCandidate(
            dev,
            new DeviceResourceId("obj-1"),
            "src-1",
            "IMG_0001.HEIC",
            "DCIM/100APPLE",
            FileRole.Photo,
            1024,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow,
            null,
            false,
            null);

        var knownFiles = new List<KnownLibraryFileEntry>
        {
            new(AssetFileId.New(), AssetId.New(), "old/RENAMED.HEIC", "RENAMED.HEIC", 1024, "aaa111"),
            new(AssetFileId.New(), AssetId.New(), "old/IMG_0001.HEIC", "IMG_0001.HEIC", 1024, "bbb222")
        };

        // Pre-check with matching name & size but unknown source key must request SHA-256 verification
        var preCheck = DeduplicationEvaluator.Evaluate(candidate, null, Array.Empty<KnownSourceIndexEntry>(), knownFiles);
        Assert.False(preCheck.IsDuplicate);
        Assert.True(preCheck.RequiresContentHashCheck);

        // Different hash with same filename MUST NOT be skipped
        var diffHash = DeduplicationEvaluator.Evaluate(candidate, "ccc333", Array.Empty<KnownSourceIndexEntry>(), knownFiles);
        Assert.False(diffHash.IsDuplicate);

        // Matching hash + size MUST skip even if renamed and return MatchedAssetFileId for self-healing SourceItems
        var sameHashRenamed = DeduplicationEvaluator.Evaluate(candidate, "aaa111", Array.Empty<KnownSourceIndexEntry>(), knownFiles);
        Assert.True(sameHashRenamed.IsDuplicate);
        Assert.Equal(knownFiles[0].FileId, sameHashRenamed.MatchedAssetFileId);
    }

    [Fact]
    public void BuildStableWpdSourceKey_IgnoresVolatilePersistentIdAndNormalizesCaseAndSlashes()
    {
        var ts = new DateTimeOffset(2025, 9, 30, 15, 55, 57, TimeSpan.Zero);
        var key1 = DeduplicationEvaluator.BuildStableWpdSourceKey("Internal Storage\\202509__", "IMG_2849.HEIC", 1265732, ts, "{0000367D-VOLATILE-1}");
        var key2 = DeduplicationEvaluator.BuildStableWpdSourceKey("internal storage/202509__", "img_2849.heic", 1265732, ts.ToOffset(TimeSpan.FromHours(8)), "{00000BB2-VOLATILE-2}");

        Assert.Equal(key1, key2);
        Assert.StartsWith("wpd:internal storage/202509__/img_2849.heic|1265732|", key1);

        var fallback = DeduplicationEvaluator.BuildStableWpdSourceKey("202509__", "IMG_0000.HEIC", 0, null, "{FALLBACK-ID}");
        Assert.Equal("{FALLBACK-ID}", fallback);
    }
}
