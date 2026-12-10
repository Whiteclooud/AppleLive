using AppleLive.Core.Domain;
using AppleLive.Core.Models;
using Xunit;

namespace AppleLive.Core.Tests;

public sealed class LivePhotoPairingEngineTests
{
    private static PairingCandidateFile MakeStill(string fileName, string? contentId, DateTimeOffset time) =>
        new(
            Guid.NewGuid(),
            "Trip",
            fileName,
            new SniffedMediaInfo(true, FileRole.Photo, "HEIC", true, false, false, true),
            new MediaMetadata(time, 480, CaptureTimeSource.ExifDateTimeOriginal, 4032, 3024, 1, null, contentId, "HEIC", DecodeFailureKind.None, null),
            2_000_000,
            time);

    private static PairingCandidateFile MakeMov(string fileName, string? contentId, DateTimeOffset time, double? duration = 2.1) =>
        new(
            Guid.NewGuid(),
            "Trip",
            fileName,
            new SniffedMediaInfo(true, FileRole.Video, "MOV", false, true, true, true),
            new MediaMetadata(time, 480, CaptureTimeSource.QuickTimeCreationDate, 1440, 1080, 1, duration, contentId, "MOV", DecodeFailureKind.None, null),
            3_500_000,
            time);

    [Fact]
    public void PairFolder_PairsByAppleContentIdentifier_EvenWhenNamesDiffer()
    {
        var t = new DateTimeOffset(2026, 11, 30, 8, 30, 0, TimeSpan.Zero);
        var still = MakeStill("IMG_1001.HEIC", "CID-ABC-123", t);
        var mov = MakeMov("IMG_1001_renamed.MOV", "cid-abc-123", t);

        var groups = LivePhotoPairingEngine.PairFolder([still, mov]);

        var group = Assert.Single(groups);
        Assert.Equal(AssetKind.LivePhoto, group.Kind);
        Assert.Equal(PairingConfidence.AppleContentIdentifier, group.Confidence);
        Assert.Equal(still.FileName, group.PrimaryFile.FileName);
        Assert.Equal(mov.FileName, group.PairedVideoFile?.FileName);
    }

    [Fact]
    public void PairFolder_KeepsAmbiguousMultipleMovCandidatesSeparate()
    {
        var t = new DateTimeOffset(2026, 11, 30, 8, 30, 0, TimeSpan.Zero);
        var still = MakeStill("IMG_1002.HEIC", "CID-DUP", t);
        var mov1 = MakeMov("IMG_1002.MOV", "CID-DUP", t);
        var mov2 = MakeMov("IMG_1002_copy.MOV", "CID-DUP", t);

        var groups = LivePhotoPairingEngine.PairFolder([still, mov1, mov2]);

        Assert.Equal(3, groups.Count);
        Assert.All(groups, g => Assert.Equal(AssetKind.Unpaired, g.Kind));
        Assert.All(groups, g => Assert.Equal(PairingConfidence.AmbiguousMultipleCandidates, g.Confidence));
    }

    [Fact]
    public void PairFolder_RejectsConflictingContentIds_EvenWithSameFilenameStem()
    {
        var t = new DateTimeOffset(2026, 11, 30, 8, 30, 0, TimeSpan.Zero);
        var still = MakeStill("IMG_1003.HEIC", "CID-1", t);
        var mov = MakeMov("IMG_1003.MOV", "CID-2", t);

        var groups = LivePhotoPairingEngine.PairFolder([still, mov]);

        Assert.Equal(2, groups.Count);
        Assert.Contains(groups, g => g.Kind == AssetKind.Still);
        Assert.Contains(groups, g => g.Kind == AssetKind.Unpaired && g.Confidence == PairingConfidence.UnpairedMissingPartner);
    }

    [Fact]
    public void PairFolder_PairsByStemAndTimestamp_WhenContentIdsAbsent()
    {
        var t = new DateTimeOffset(2026, 11, 30, 8, 30, 0, TimeSpan.Zero);
        var still = MakeStill("IMG_1004.HEIC", null, t);
        var mov = MakeMov("IMG_1004.MOV", null, t.AddSeconds(2), duration: 2.0);

        var groups = LivePhotoPairingEngine.PairFolder([still, mov]);

        var group = Assert.Single(groups);
        Assert.Equal(AssetKind.LivePhoto, group.Kind);
        Assert.Equal(PairingConfidence.FilenameAndTimestamp, group.Confidence);
    }
}
