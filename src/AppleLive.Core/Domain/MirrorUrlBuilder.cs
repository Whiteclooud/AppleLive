using AppleLive.Core.Models;

namespace AppleLive.Core.Domain;

/// <summary>
/// Builds GitHub mirror acceleration URLs and fallback chains for optional user-installed engine archives.
/// </summary>
public static class MirrorUrlBuilder
{
    public static IReadOnlyList<MirrorPreset> DefaultPresets { get; } =
    [
        new MirrorPreset("gh-proxy.com", "公益镜像 (gh-proxy.com)", "https://gh-proxy.com/"),
        new MirrorPreset("ghproxy.net", "公益镜像 (ghproxy.net)", "https://ghproxy.net/"),
        new MirrorPreset("direct", "GitHub 直连（不使用镜像）", string.Empty),
        new MirrorPreset("custom", "自定义镜像前缀", string.Empty)
    ];

    public static string BuildDownloadUrl(string originalUrl, string? mirrorPrefix)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(originalUrl);
        var cleanOriginal = originalUrl.Trim();
        if (string.IsNullOrWhiteSpace(mirrorPrefix))
        {
            return cleanOriginal;
        }

        var cleanPrefix = mirrorPrefix.Trim();
        if (!cleanPrefix.EndsWith('/'))
        {
            cleanPrefix += "/";
        }

        if (cleanOriginal.StartsWith(cleanPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return cleanOriginal;
        }

        return cleanPrefix + cleanOriginal;
    }

    public static IReadOnlyList<string> BuildCandidateDownloadUrls(string originalUrl, string? primaryMirrorPrefix)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(originalUrl);
        var cleanOriginal = originalUrl.Trim();

        var candidates = new List<string>(4);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddIfNew(string url)
        {
            if (!string.IsNullOrWhiteSpace(url) && seen.Add(url))
            {
                candidates.Add(url);
            }
        }

        AddIfNew(BuildDownloadUrl(cleanOriginal, primaryMirrorPrefix));
        AddIfNew(BuildDownloadUrl(cleanOriginal, "https://gh-proxy.com/"));
        AddIfNew(cleanOriginal);
        AddIfNew(BuildDownloadUrl(cleanOriginal, "https://ghproxy.net/"));

        return candidates;
    }
}
