using AppleLive.Core.Domain;
using Xunit;

namespace AppleLive.Core.Tests;

public sealed class MirrorUrlBuilderTests
{
    private const string SampleUrl = "https://github.com/BtbN/FFmpeg-Builds/releases/download/autobuild-2026-12-09-12-43/ffmpeg.zip";

    [Fact]
    public void BuildDownloadUrl_AppliesPresetsAndNormalizesTrailingSlash()
    {
        Assert.Equal("https://ghproxy.net/" + SampleUrl,
            MirrorUrlBuilder.BuildDownloadUrl(SampleUrl, "https://ghproxy.net"));

        Assert.Equal("https://gh-proxy.com/" + SampleUrl,
            MirrorUrlBuilder.BuildDownloadUrl(SampleUrl, "  https://gh-proxy.com/  "));

        Assert.Equal(SampleUrl,
            MirrorUrlBuilder.BuildDownloadUrl(SampleUrl, string.Empty));

        Assert.Equal(SampleUrl,
            MirrorUrlBuilder.BuildDownloadUrl(SampleUrl, null));
    }

    [Fact]
    public void BuildDownloadUrl_DoesNotDoublePrefix()
    {
        var alreadyPrefixed = "https://ghproxy.net/" + SampleUrl;
        Assert.Equal(alreadyPrefixed,
            MirrorUrlBuilder.BuildDownloadUrl(alreadyPrefixed, "https://ghproxy.net/"));
    }

    [Fact]
    public void BuildCandidateDownloadUrls_OrdersPrimaryThenFallbacksWithoutDuplicates()
    {
        var candidates = MirrorUrlBuilder.BuildCandidateDownloadUrls(SampleUrl, "https://my-mirror.example/");
        Assert.Equal(4, candidates.Count);
        Assert.Equal("https://my-mirror.example/" + SampleUrl, candidates[0]);
        Assert.Equal("https://gh-proxy.com/" + SampleUrl, candidates[1]);
        Assert.Equal(SampleUrl, candidates[2]);
        Assert.Equal("https://ghproxy.net/" + SampleUrl, candidates[3]);

        var deduped = MirrorUrlBuilder.BuildCandidateDownloadUrls(SampleUrl, "https://gh-proxy.com");
        Assert.Equal(3, deduped.Count);
        Assert.Equal("https://gh-proxy.com/" + SampleUrl, deduped[0]);
        Assert.Equal(SampleUrl, deduped[1]);
        Assert.Equal("https://ghproxy.net/" + SampleUrl, deduped[2]);
    }
}
