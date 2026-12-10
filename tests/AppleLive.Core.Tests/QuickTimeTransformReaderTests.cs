using System.Buffers.Binary;
using System.Text;
using AppleLive.Core.Domain;
using Xunit;

namespace AppleLive.Core.Tests;

public sealed class QuickTimeTransformReaderTests
{
    [Theory]
    [InlineData(1, 0, 0, 1, 0, false)]
    [InlineData(0, 1, -1, 0, 90, false)]
    [InlineData(-1, 0, 0, -1, 180, false)]
    [InlineData(0, -1, 1, 0, 270, false)]
    [InlineData(-1, 0, 0, 1, 0, true)]
    [InlineData(1, 0, 0, -1, 180, true)]
    public void ReadFromStream_ParsesRotationAndMirrorMatrices(
        int a, int b, int c, int d,
        int expectedDegrees, bool expectedFlip)
    {
        var bytes = BuildSyntheticMov(
            videoMatrix: (a, b, c, d));

        using var ms = new MemoryStream(bytes);
        var transform = QuickTimeTransformReader.ReadFromStream(ms);

        Assert.Equal(expectedDegrees, transform.RotationDegrees);
        Assert.Equal(expectedFlip, transform.FlipHorizontal);
        Assert.Equal(expectedFlip ? -1.0 : 1.0, transform.ScaleX);
    }

    [Fact]
    public void ReadFromStream_SupportsVersion1TkhdAndSkipsAudioTrackBeforeVideoTrack()
    {
        var bytes = BuildSyntheticMov(
            videoMatrix: (-1, 0, 0, -1),
            useVersion1Tkhd: true,
            includeLeadingAudioTrack: true);

        using var ms = new MemoryStream(bytes);
        var transform = QuickTimeTransformReader.ReadFromStream(ms);

        Assert.Equal(180, transform.RotationDegrees);
        Assert.False(transform.FlipHorizontal);
    }

    [Fact]
    public void ReadFromStream_Handles64BitExtendedMdatBeforeMoov()
    {
        var bytes = BuildSyntheticMov(
            videoMatrix: (0, 1, -1, 0),
            useExtended64BitMdat: true);

        using var ms = new MemoryStream(bytes);
        var transform = QuickTimeTransformReader.ReadFromStream(ms);

        Assert.Equal(90, transform.RotationDegrees);
        Assert.False(transform.FlipHorizontal);
    }

    [Fact]
    public void ReadFromStream_CombinesMvhdAndTkhdMatrices()
    {
        var bytes = BuildSyntheticMov(
            videoMatrix: (0, 1, -1, 0),
            movieMatrix: (0, 1, -1, 0));

        using var ms = new MemoryStream(bytes);
        var transform = QuickTimeTransformReader.ReadFromStream(ms);

        Assert.Equal(180, transform.RotationDegrees);
        Assert.False(transform.FlipHorizontal);
    }

    [Theory]
    [InlineData(new byte[0])]
    [InlineData(new byte[] { 0xFF, 0xD8, 0xFF, 0xE1, 0x00, 0x10, 0x45, 0x78 })]
    [InlineData(new byte[] { 0x00, 0x00, 0x00, 0x04, (byte)'m', (byte)'o', (byte)'o', (byte)'v' })]
    public void ReadFromStream_NonMovOrTruncatedReturnsIdentity(byte[] bytes)
    {
        using var ms = new MemoryStream(bytes);
        var transform = QuickTimeTransformReader.ReadFromStream(ms);

        Assert.Equal(VideoDisplayTransform.Identity, transform);
    }

    internal static byte[] BuildSyntheticMov(
        (int A, int B, int C, int D) videoMatrix,
        (int A, int B, int C, int D)? movieMatrix = null,
        bool useVersion1Tkhd = false,
        bool includeLeadingAudioTrack = false,
        bool useExtended64BitMdat = false)
    {
        var ftyp = Box("ftyp", Encoding.ASCII.GetBytes("qt  \0\0\0\0qt  "));
        var mdatPayload = new byte[16];
        var mdat = useExtended64BitMdat ? Box64("mdat", mdatPayload) : Box("mdat", mdatPayload);

        var moovChildren = new List<byte[]>();
        if (movieMatrix is { } mm)
        {
            moovChildren.Add(BuildMvhd(mm.A, mm.B, mm.C, mm.D));
        }
        if (includeLeadingAudioTrack)
        {
            moovChildren.Add(BuildTrack("soun", (0, -1, 1, 0), useVersion1: false));
        }
        moovChildren.Add(BuildTrack("vide", videoMatrix, useVersion1Tkhd));

        var moov = Box("moov", Concat(moovChildren));
        return Concat([ftyp, mdat, moov]);
    }

    private static byte[] BuildMvhd(int a, int b, int c, int d)
    {
        // v0 mvhd payload is 100 bytes; matrix starts at offset 36
        var payload = new byte[100];
        payload[0] = 0; // version 0
        WriteMatrix(payload, 36, a, b, c, d);
        return Box("mvhd", payload);
    }

    private static byte[] BuildTrack(string hdlrSubtype, (int A, int B, int C, int D) matrix, bool useVersion1)
    {
        var tkhdPayload = new byte[useVersion1 ? 96 : 84];
        tkhdPayload[0] = (byte)(useVersion1 ? 1 : 0);
        var matOffset = useVersion1 ? 52 : 40;
        WriteMatrix(tkhdPayload, matOffset, matrix.A, matrix.B, matrix.C, matrix.D);
        var tkhd = Box("tkhd", tkhdPayload);

        var hdlrPayload = new byte[24];
        Encoding.ASCII.GetBytes("mhlr").CopyTo(hdlrPayload, 4);
        Encoding.ASCII.GetBytes(hdlrSubtype).CopyTo(hdlrPayload, 8);
        var hdlr = Box("hdlr", hdlrPayload);
        var mdia = Box("mdia", hdlr);

        return Box("trak", Concat([tkhd, mdia]));
    }

    private static void WriteMatrix(byte[] payload, int offset, int a, int b, int c, int d)
    {
        BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(offset, 4), a << 16);
        BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(offset + 4, 4), b << 16);
        BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(offset + 12, 4), c << 16);
        BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(offset + 16, 4), d << 16);
        BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(offset + 32, 4), 1 << 30); // w = 1.0 in 2.30 fixed point
    }

    private static byte[] Box(string type, byte[] payload)
    {
        var buf = new byte[8 + payload.Length];
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(0, 4), (uint)buf.Length);
        Encoding.ASCII.GetBytes(type).CopyTo(buf, 4);
        payload.CopyTo(buf, 8);
        return buf;
    }

    private static byte[] Box64(string type, byte[] payload)
    {
        var buf = new byte[16 + payload.Length];
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(0, 4), 1u);
        Encoding.ASCII.GetBytes(type).CopyTo(buf, 4);
        BinaryPrimitives.WriteUInt64BigEndian(buf.AsSpan(8, 8), (ulong)buf.Length);
        payload.CopyTo(buf, 16);
        return buf;
    }

    private static byte[] Concat(IReadOnlyList<byte[]> parts)
    {
        var total = 0;
        foreach (var p in parts) total += p.Length;
        var result = new byte[total];
        var offset = 0;
        foreach (var p in parts)
        {
            p.CopyTo(result, offset);
            offset += p.Length;
        }
        return result;
    }
}
