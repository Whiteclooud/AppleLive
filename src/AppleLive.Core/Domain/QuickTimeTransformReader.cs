using System.Buffers.Binary;
using System.Text;

namespace AppleLive.Core.Domain;

/// <summary>
/// Represents the normalized display rotation and horizontal mirror flag derived from a QuickTime/ISO-BMFF movie.
/// </summary>
public readonly record struct VideoDisplayTransform(int RotationDegrees, bool FlipHorizontal)
{
    public static VideoDisplayTransform Identity => new(0, false);

    public double ScaleX => FlipHorizontal ? -1.0 : 1.0;
}

/// <summary>
/// Pure C# QuickTime/ISO-BMFF box parser that reads video track display transformation matrices.
/// </summary>
public static class QuickTimeTransformReader
{
    private readonly record struct LinearMatrix(double A, double B, double C, double D)
    {
        public static LinearMatrix Identity => new(1.0, 0.0, 0.0, 1.0);
    }

    public static VideoDisplayTransform TryReadFromFile(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return VideoDisplayTransform.Identity;
        }

        try
        {
            if (!File.Exists(fullPath))
            {
                return VideoDisplayTransform.Identity;
            }

            using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return ReadFromStream(fs);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return VideoDisplayTransform.Identity;
        }
    }

    public static VideoDisplayTransform ReadFromStream(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanRead || !stream.CanSeek)
        {
            return VideoDisplayTransform.Identity;
        }

        try
        {
            var length = stream.Length;
            if (length < 8)
            {
                return VideoDisplayTransform.Identity;
            }

            return WalkTopLevelForMoov(stream, 0, length, 0);
        }
        catch (Exception ex) when (ex is IOException or EndOfStreamException or ArgumentOutOfRangeException)
        {
            return VideoDisplayTransform.Identity;
        }
    }

    public static VideoDisplayTransform FromMatrix(double a, double b, double c, double d)
    {
        if (Math.Abs(a) + Math.Abs(b) < 1e-4 || Math.Abs(c) + Math.Abs(d) < 1e-4)
        {
            return VideoDisplayTransform.Identity;
        }

        var det = a * d - b * c;
        var flipHorizontal = det < 0;
        var radians = flipHorizontal ? Math.Atan2(b, d) : Math.Atan2(b, a);
        var degrees = ((int)Math.Round(radians * 180.0 / Math.PI / 90.0) * 90 % 360 + 360) % 360;
        return new VideoDisplayTransform(degrees, flipHorizontal);
    }

    private static VideoDisplayTransform WalkTopLevelForMoov(Stream stream, long start, long end, int depth)
    {
        if (depth > 6)
        {
            return VideoDisplayTransform.Identity;
        }

        var pos = start;
        while (TryReadBoxHeader(stream, pos, end, out var type, out var payloadStart, out var boxEnd))
        {
            if (type == "moov")
            {
                return ReadMoov(stream, payloadStart, boxEnd, depth + 1);
            }

            pos = boxEnd;
        }

        return VideoDisplayTransform.Identity;
    }

    private static VideoDisplayTransform ReadMoov(Stream stream, long start, long end, int depth)
    {
        if (depth > 6)
        {
            return VideoDisplayTransform.Identity;
        }

        var movieMatrix = LinearMatrix.Identity;
        LinearMatrix? videoTrackMatrix = null;

        var pos = start;
        while (TryReadBoxHeader(stream, pos, end, out var type, out var payloadStart, out var boxEnd))
        {
            var payloadLen = boxEnd - payloadStart;
            if (type == "mvhd")
            {
                if (TryReadHeaderMatrix(stream, payloadStart, payloadLen, isTrackHeader: false, out var mvhdMatrix))
                {
                    movieMatrix = mvhdMatrix;
                }
            }
            else if (type == "trak" && videoTrackMatrix is null)
            {
                if (TryReadVideoTrackMatrix(stream, payloadStart, boxEnd, depth + 1, out var tkhdMatrix))
                {
                    videoTrackMatrix = tkhdMatrix;
                }
            }

            pos = boxEnd;
        }

        if (videoTrackMatrix is not { } v)
        {
            return VideoDisplayTransform.Identity;
        }

        // Row-vector multiplication M = T * V
        var t = movieMatrix;
        var a = t.A * v.A + t.B * v.C;
        var b = t.A * v.B + t.B * v.D;
        var c = t.C * v.A + t.D * v.C;
        var d = t.C * v.B + t.D * v.D;
        return FromMatrix(a, b, c, d);
    }

    private static bool TryReadVideoTrackMatrix(Stream stream, long start, long end, int depth, out LinearMatrix matrix)
    {
        matrix = LinearMatrix.Identity;
        if (depth > 6)
        {
            return false;
        }

        var isVideoTrack = false;
        LinearMatrix? tkhdMatrix = null;

        var pos = start;
        while (TryReadBoxHeader(stream, pos, end, out var type, out var payloadStart, out var boxEnd))
        {
            var payloadLen = boxEnd - payloadStart;
            if (type == "tkhd")
            {
                if (TryReadHeaderMatrix(stream, payloadStart, payloadLen, isTrackHeader: true, out var parsed))
                {
                    tkhdMatrix = parsed;
                }
            }
            else if (type == "mdia")
            {
                if (IsVideoMediaBox(stream, payloadStart, boxEnd, depth + 1))
                {
                    isVideoTrack = true;
                }
            }

            pos = boxEnd;
        }

        if (isVideoTrack && tkhdMatrix is { } m)
        {
            matrix = m;
            return true;
        }

        return false;
    }

    private static bool IsVideoMediaBox(Stream stream, long start, long end, int depth)
    {
        if (depth > 6)
        {
            return false;
        }

        Span<byte> buf = stackalloc byte[12];
        var pos = start;
        while (TryReadBoxHeader(stream, pos, end, out var type, out var payloadStart, out var boxEnd))
        {
            var payloadLen = boxEnd - payloadStart;
            if (type == "hdlr" && payloadLen >= 12)
            {
                stream.Position = payloadStart;
                if (ReadExact(stream, buf) &&
                    buf[8] == (byte)'v' &&
                    buf[9] == (byte)'i' &&
                    buf[10] == (byte)'d' &&
                    buf[11] == (byte)'e')
                {
                    return true;
                }
            }

            pos = boxEnd;
        }

        return false;
    }

    private static bool TryReadHeaderMatrix(
        Stream stream,
        long payloadStart,
        long payloadLen,
        bool isTrackHeader,
        out LinearMatrix matrix)
    {
        matrix = LinearMatrix.Identity;
        if (payloadLen < 1)
        {
            return false;
        }

        var readLen = (int)Math.Min(payloadLen, 128);
        Span<byte> buf = stackalloc byte[readLen];
        stream.Position = payloadStart;
        if (!ReadExact(stream, buf))
        {
            return false;
        }

        var version = buf[0];
        var matrixOffset = isTrackHeader
            ? (version == 1 ? 52 : 40)
            : (version == 1 ? 48 : 36);

        // We need 20 bytes into the 3x3 matrix (a at +0, b at +4, u at +8, c at +12, d at +16)
        if (buf.Length < matrixOffset + 20)
        {
            return false;
        }

        var a = BinaryPrimitives.ReadInt32BigEndian(buf.Slice(matrixOffset, 4)) / 65536.0;
        var b = BinaryPrimitives.ReadInt32BigEndian(buf.Slice(matrixOffset + 4, 4)) / 65536.0;
        var c = BinaryPrimitives.ReadInt32BigEndian(buf.Slice(matrixOffset + 12, 4)) / 65536.0;
        var d = BinaryPrimitives.ReadInt32BigEndian(buf.Slice(matrixOffset + 16, 4)) / 65536.0;

        matrix = new LinearMatrix(a, b, c, d);
        return true;
    }

    private static bool TryReadBoxHeader(
        Stream stream,
        long pos,
        long end,
        out string type,
        out long payloadStart,
        out long boxEnd)
    {
        type = string.Empty;
        payloadStart = 0;
        boxEnd = 0;

        if (pos < 0 || pos + 8 > end)
        {
            return false;
        }

        Span<byte> header = stackalloc byte[8];
        stream.Position = pos;
        if (!ReadExact(stream, header))
        {
            return false;
        }

        long size = BinaryPrimitives.ReadUInt32BigEndian(header[..4]);
        type = Encoding.ASCII.GetString(header[4..8]);
        long headerLen = 8;

        if (size == 1)
        {
            if (pos + 16 > end)
            {
                return false;
            }

            Span<byte> extHeader = stackalloc byte[8];
            if (!ReadExact(stream, extHeader))
            {
                return false;
            }

            var extSize = BinaryPrimitives.ReadUInt64BigEndian(extHeader);
            if (extSize > (ulong)(end - pos))
            {
                return false;
            }

            size = (long)extSize;
            headerLen = 16;
        }
        else if (size == 0)
        {
            size = end - pos;
        }

        if (size < headerLen || pos + size > end)
        {
            return false;
        }

        payloadStart = pos + headerLen;
        boxEnd = pos + size;
        return true;
    }

    private static bool ReadExact(Stream stream, Span<byte> buffer)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var read = stream.Read(buffer[total..]);
            if (read == 0)
            {
                return false;
            }

            total += read;
        }

        return true;
    }
}
