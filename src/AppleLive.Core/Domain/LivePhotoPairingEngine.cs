using AppleLive.Core.Models;

namespace AppleLive.Core.Domain;

public sealed record PairingCandidateFile(
    Guid TrackingId,
    string FolderRelativePath,
    string FileName,
    SniffedMediaInfo Sniffed,
    MediaMetadata Metadata,
    long SizeBytes,
    DateTimeOffset ModifiedUtc);

public sealed record PairedAssetGroup(
    AssetKind Kind,
    PairingConfidence Confidence,
    PairingCandidateFile PrimaryFile,
    PairingCandidateFile? PairedVideoFile);

public static class LivePhotoPairingEngine
{
    private static readonly TimeSpan MaxFilenamePairingDelta = TimeSpan.FromSeconds(5);
    private const double MaxLiveVideoDurationSeconds = 6.5;

    /// <summary>
    /// Pairs still images and MOV videos within the same directory by evidence strength:
    /// 1) Exact Apple Content Identifier (if unambiguous).
    /// 2) Identical filename stem + timestamp proximity (when neither has conflicting Content IDs).
    /// Ambiguous or conflicting candidates remain separate assets rather than silently merging.
    /// </summary>
    public static IReadOnlyList<PairedAssetGroup> PairFolder(IReadOnlyList<PairingCandidateFile> filesInSameFolder)
    {
        if (filesInSameFolder.Count == 0)
        {
            return Array.Empty<PairedAssetGroup>();
        }

        var stills = new List<PairingCandidateFile>();
        var movVideos = new List<PairingCandidateFile>();
        var otherVideos = new List<PairingCandidateFile>();

        foreach (var file in filesInSameFolder)
        {
            if (file.Sniffed.IsStillImage)
            {
                stills.Add(file);
            }
            else if (file.Sniffed.IsAppleMov)
            {
                movVideos.Add(file);
            }
            else if (file.Sniffed.IsVideo)
            {
                otherVideos.Add(file);
            }
        }

        var usedStills = new HashSet<Guid>();
        var usedMovs = new HashSet<Guid>();
        var results = new List<PairedAssetGroup>();

        // Tier 1: Pair by exact Apple Content Identifier
        var stillsByContentId = stills
            .Where(s => !string.IsNullOrWhiteSpace(s.Metadata.AppleContentIdentifier))
            .GroupBy(s => s.Metadata.AppleContentIdentifier!.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        var movsByContentId = movVideos
            .Where(m => !string.IsNullOrWhiteSpace(m.Metadata.AppleContentIdentifier))
            .GroupBy(m => m.Metadata.AppleContentIdentifier!.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        foreach (var (contentId, matchedStills) in stillsByContentId)
        {
            if (!movsByContentId.TryGetValue(contentId, out var matchedMovs))
            {
                continue;
            }

            if (matchedStills.Count == 1 && matchedMovs.Count == 1)
            {
                var still = matchedStills[0];
                var mov = matchedMovs[0];
                usedStills.Add(still.TrackingId);
                usedMovs.Add(mov.TrackingId);
                results.Add(new PairedAssetGroup(AssetKind.LivePhoto, PairingConfidence.AppleContentIdentifier, still, mov));
            }
            else
            {
                // Ambiguous multiple candidates sharing the same content ID: keep separate!
                foreach (var still in matchedStills)
                {
                    usedStills.Add(still.TrackingId);
                    results.Add(new PairedAssetGroup(AssetKind.Unpaired, PairingConfidence.AmbiguousMultipleCandidates, still, null));
                }

                foreach (var mov in matchedMovs)
                {
                    usedMovs.Add(mov.TrackingId);
                    results.Add(new PairedAssetGroup(AssetKind.Unpaired, PairingConfidence.AmbiguousMultipleCandidates, mov, null));
                }
            }
        }

        // Tier 2: Pair remaining files by identical stem + timestamp proximity + no conflicting Content IDs
        var remainingStillsByStem = stills
            .Where(s => !usedStills.Contains(s.TrackingId))
            .GroupBy(s => Path.GetFileNameWithoutExtension(s.FileName), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        var remainingMovsByStem = movVideos
            .Where(m => !usedMovs.Contains(m.TrackingId))
            .GroupBy(m => Path.GetFileNameWithoutExtension(m.FileName), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        foreach (var (stem, stemStills) in remainingStillsByStem)
        {
            if (!remainingMovsByStem.TryGetValue(stem, out var stemMovs))
            {
                continue;
            }

            if (stemStills.Count != 1 || stemMovs.Count != 1)
            {
                // Ambiguous stems in the same folder -> keep separate
                continue;
            }

            var still = stemStills[0];
            var mov = stemMovs[0];

            // Conflicting non-empty content IDs forbid pairing
            var stillCid = still.Metadata.AppleContentIdentifier?.Trim();
            var movCid = mov.Metadata.AppleContentIdentifier?.Trim();
            if (!string.IsNullOrEmpty(stillCid) && !string.IsNullOrEmpty(movCid) &&
                !string.Equals(stillCid, movCid, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!IsPlausibleLivePair(still, mov))
            {
                continue;
            }

            usedStills.Add(still.TrackingId);
            usedMovs.Add(mov.TrackingId);
            results.Add(new PairedAssetGroup(AssetKind.LivePhoto, PairingConfidence.FilenameAndTimestamp, still, mov));
        }

        // Remaining unpaired stills
        foreach (var still in stills.Where(s => !usedStills.Contains(s.TrackingId)))
        {
            results.Add(new PairedAssetGroup(AssetKind.Still, PairingConfidence.NotApplicable, still, null));
        }

        // Remaining MOVs: if it carries an Apple Content Identifier without a still partner, mark Unpaired
        foreach (var mov in movVideos.Where(m => !usedMovs.Contains(m.TrackingId)))
        {
            if (!string.IsNullOrWhiteSpace(mov.Metadata.AppleContentIdentifier))
            {
                results.Add(new PairedAssetGroup(AssetKind.Unpaired, PairingConfidence.UnpairedMissingPartner, mov, null));
            }
            else
            {
                results.Add(new PairedAssetGroup(AssetKind.Video, PairingConfidence.NotApplicable, mov, null));
            }
        }

        // Other videos (MP4/M4V)
        foreach (var video in otherVideos)
        {
            results.Add(new PairedAssetGroup(AssetKind.Video, PairingConfidence.NotApplicable, video, null));
        }

        return results;
    }

    private static bool IsPlausibleLivePair(PairingCandidateFile still, PairingCandidateFile mov)
    {
        if (mov.Metadata.DurationSeconds is { } dur && dur > MaxLiveVideoDurationSeconds)
        {
            return false;
        }

        var stillTime = still.Metadata.CaptureTimeUtc ?? still.ModifiedUtc;
        var movTime = mov.Metadata.CaptureTimeUtc ?? mov.ModifiedUtc;
        var delta = (stillTime - movTime).Duration();
        return delta <= MaxFilenamePairingDelta || mov.Metadata.DurationSeconds is <= MaxLiveVideoDurationSeconds;
    }
}
