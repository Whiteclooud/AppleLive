using System.Buffers.Binary;
using System.Text;
using AppleLive.Core.Domain;
using Xunit;

namespace AppleLive.Core.Tests;

public sealed class MediaBadgeInspectorTests
{
    [Fact]
    public void InspectStream_DetectsHeicHdrGainMapAndSdr()
    {
        var hdrBytes = Encoding.Latin1.GetBytes("\0\0\0\x18ftypheic....urn:com:apple:photo:2020:aux:hdrgainmap....");
        using var hdrMs = new MemoryStream(hdrBytes);
        var hdr = MediaBadgeInspector.InspectStream(hdrMs, "IMG_4685.HEIC");
        Assert.True(hdr.IsHdr);
        Assert.Equal("HDR", hdr.HdrBadgeLabel);
        Assert.Equal("HDR Gain Map", hdr.HdrDetailDescription);

        var sdrBytes = Encoding.Latin1.GetBytes("\0\0\0\x18ftypheic....plain-heic-payload....");
        using var sdrMs = new MemoryStream(sdrBytes);
        var sdr = MediaBadgeInspector.InspectStream(sdrMs, "IMG_4619.HEIC");
        Assert.False(sdr.IsHdr);
        Assert.Null(sdr.HdrBadgeLabel);
    }

    [Fact]
    public void InspectStream_DetectsUltraHdrJpeg()
    {
        var jpgBytes = Encoding.Latin1.GetBytes("\xff\xd8\xff\xe1<x:xmpmeta xmlns:hdrgm=\"http://ns.adobe.com/hdr-gain-map/1.0/\"><rdf:Description hdrgm:Version=\"1.0\"/></x:xmpmeta>");
        using var ms = new MemoryStream(jpgBytes);
        var info = MediaBadgeInspector.InspectStream(ms, "ULTRA.JPG");
        Assert.True(info.IsHdr);
        Assert.Equal("HDR", info.HdrBadgeLabel);
        Assert.Equal("Ultra HDR", info.HdrDetailDescription);
    }

    [Theory]
    [InlineData("dvvC", 1, true, "Dolby Vision HDR")]
    [InlineData("colr", 18, true, "HLG 10-bit HDR")]
    [InlineData("colr", 16, true, "HDR10 (PQ)")]
    [InlineData("colr", 1, false, null)]
    public void InspectStream_DetectsMovDolbyVisionHlgPqAndSdr(
        string markerType,
        ushort transferCharacteristics,
        bool expectedHdr,
        string? expectedDesc)
    {
        byte[] moovPayload;
        if (markerType == "dvvC")
        {
            moovPayload = Encoding.Latin1.GetBytes("....trak....hvcC....dvvC....");
        }
        else
        {
            moovPayload = new byte[20];
            Encoding.ASCII.GetBytes("colr").CopyTo(moovPayload, 2);
            Encoding.ASCII.GetBytes("nclx").CopyTo(moovPayload, 6);
            BinaryPrimitives.WriteUInt16BigEndian(moovPayload.AsSpan(10, 2), 9); // primaries
            BinaryPrimitives.WriteUInt16BigEndian(moovPayload.AsSpan(12, 2), transferCharacteristics);
            BinaryPrimitives.WriteUInt16BigEndian(moovPayload.AsSpan(14, 2), 9); // matrix
        }

        var ftyp = Box("ftyp", Encoding.ASCII.GetBytes("qt  \0\0\0\0qt  "));
        var moov = Box("moov", moovPayload);
        using var ms = new MemoryStream([.. ftyp, .. moov]);

        var res = MediaBadgeInspector.InspectStream(ms, "CLIP.MOV");
        Assert.Equal(expectedHdr, res.IsHdr);
        Assert.Equal(expectedDesc, res.HdrDetailDescription);
        Assert.Equal(expectedHdr ? "HDR" : null, res.HdrBadgeLabel);

        static byte[] Box(string type, byte[] payload)
        {
            var buf = new byte[8 + payload.Length];
            BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(0, 4), (uint)buf.Length);
            Encoding.ASCII.GetBytes(type).CopyTo(buf, 4);
            payload.CopyTo(buf, 8);
            return buf;
        }
    }
}
