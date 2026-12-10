using AppleLive.Core.Models;

namespace AppleLive.Core.Domain;

public static class ImportTargetPathPlanner
{
    public const string ManagedOriginalsRootFolder = "iPhone 原片";
    public const string ManagedMetadataFolder = ".local-photo-library";

    public static string PlanRelativeDirectory(DateTimeOffset captureTimeUtc, AssetId assetId)
    {
        var utc = captureTimeUtc.ToUniversalTime();
        var dayStamp = utc.ToString("dd-HHmmss");
        var folderName = $"{dayStamp}_{assetId.ShortString()}";
        return Path.Combine(
            ManagedOriginalsRootFolder,
            utc.ToString("yyyy"),
            utc.ToString("MM"),
            folderName);
    }

    public static string PlanNonOverwritingRelativePath(
        string targetRelativeDirectory,
        string originalFileName,
        Func<string, bool> relativePathExists)
    {
        var sanitized = SanitizeFileName(originalFileName);
        var candidate = Path.Combine(targetRelativeDirectory, sanitized);
        if (!relativePathExists(candidate))
        {
            return candidate;
        }

        var stem = Path.GetFileNameWithoutExtension(sanitized);
        var ext = Path.GetExtension(sanitized);
        var suffix = 1;
        while (true)
        {
            var next = Path.Combine(targetRelativeDirectory, $"{stem}_{suffix}{ext}");
            if (!relativePathExists(next))
            {
                return next;
            }
            suffix++;
        }
    }

    public static string SanitizeFileName(string fileName)
    {
        var nameOnly = Path.GetFileName(fileName);
        if (string.IsNullOrWhiteSpace(nameOnly))
        {
            return "unnamed.bin";
        }

        var invalid = Path.GetInvalidFileNameChars();
        var chars = nameOnly.Select(c => invalid.Contains(c) ? '_' : c).ToArray();
        return new string(chars);
    }
}
