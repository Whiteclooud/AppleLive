using System.Text;
using AppleLive.Core.Domain;
using AppleLive.Core.Models;
using Xunit;

namespace AppleLive.Core.Tests;

public sealed class MediaTypeSnifferTests
{
    [Fact]
    public void Sniff_DetectsJpegHeicMovMp4AndCorruptGracefully()
    {
        var jpeg = MediaTypeSniffer.Sniff("IMG_001.JPG", [0xFF, 0xD8, 0xFF, 0xE1, 0x00, 0x10]);
        Assert.True(jpeg.IsSupportedMedia);
        Assert.True(jpeg.IsStillImage);
        Assert.Equal("JPEG", jpeg.FormatName);
        Assert.True(jpeg.IsHeaderValid);

        byte[] heicHeader = [0x00, 0x00, 0x00, 0x18, .. Encoding.ASCII.GetBytes("ftypheic")];
        var heic = MediaTypeSniffer.Sniff("IMG_002.HEIC", heicHeader);
        Assert.True(heic.IsSupportedMedia);
        Assert.True(heic.IsStillImage);
        Assert.Equal("HEIC", heic.FormatName);
        Assert.True(heic.IsHeaderValid);

        byte[] movHeader = [0x00, 0x00, 0x00, 0x14, .. Encoding.ASCII.GetBytes("ftypqt  ")];
        var mov = MediaTypeSniffer.Sniff("IMG_002.MOV", movHeader);
        Assert.True(mov.IsSupportedMedia);
        Assert.True(mov.IsVideo);
        Assert.True(mov.IsAppleMov);
        Assert.Equal("MOV", mov.FormatName);

        byte[] mp4Header = [0x00, 0x00, 0x00, 0x18, .. Encoding.ASCII.GetBytes("ftypisom")];
        var mp4 = MediaTypeSniffer.Sniff("CLIP.MP4", mp4Header);
        Assert.True(mp4.IsSupportedMedia);
        Assert.True(mp4.IsVideo);
        Assert.False(mp4.IsAppleMov);
        Assert.Equal("MP4", mp4.FormatName);

        // Truncated/corrupted file must not throw
        var corrupt = MediaTypeSniffer.Sniff("BROKEN.HEIC", [0x00, 0x01]);
        Assert.True(corrupt.IsSupportedMedia);
        Assert.False(corrupt.IsHeaderValid);
    }
}
