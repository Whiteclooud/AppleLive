using System.Buffers.Binary;
using System.Text;

namespace AppleLive.Core.Domain;

/// <summary>
/// Lightweight visual badge metadata inspected from media file headers/atoms (e.g., HDR / Dolby Vision / Gain Map).
/// </summary>
public readonly record struct MediaBadgeInfo(
    bool IsHdr,
    string? HdrBadgeLabel,
    string? HdrDetailDescription)
{
    public static MediaBadgeInfo None => new(false, null, null);
}

/// <summary>
/// Pure C# read-only header/atom inspector for HDR gain maps, Dolby Vision, HLG, and HDR10 indicators.
/// </summary>
public static class MediaBadgeInspector
{
    private const int HeicProbeBytes = 192 * 1024;
    private const int JpegProbeBytes = 128 * 1024;
    private const int MoovProbeBytes = 512 * 1024;

    public static MediaBadgeInfo TryInspectFile(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return MediaBadgeInfo.None;
        }

        try
        {
            if (!File.Exists(fullPath))
            {
                return MediaBadgeInfo.None;
            }

            using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return InspectStream(fs, Path.GetFileName(fullPath));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return MediaBadgeInfo.None;
        }
    }

    public static MediaBadgeInfo InspectStream(Stream stream, string fileName)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanRead || !stream.CanSeek || stream.Length < 12)
        {
            return MediaBadgeInfo.None;
        }

        try
        {
            var ext = Path.GetExtension(fileName).ToLowerInvariant();
            if (ext is ".heic" or ".heif")
            {
                return InspectHeic(stream);
            }

            if (ext is ".jpg" or ".jpeg")
            {
                return InspectJpeg(stream);
            }

            if (ext is ".mov" or ".mp4" or ".m4v")
            {
                return InspectQuickTime(stream);
            }

            return MediaBadgeInfo.None;
        }
        catch (Exception ex) when (ex is IOException or EndOfStreamException or ArgumentOutOfRangeException)
        {
            return MediaBadgeInfo.None;
        }
    }

    private static MediaBadgeInfo InspectHeic(Stream stream)
    {
        var text = ReadPrefixLatin1(stream, 0, HeicProbeBytes);
        if (text.Contains("hdrgainmap", StringComparison.Ordinal))
        {
            return new MediaBadgeInfo(true, "HDR", "HDR Gain Map");
        }

        if (text.Contains("tmap", StringComparison.Ordinal))
        {
            return new MediaBadgeInfo(true, "HDR", "ISO Gain Map HDR");
        }

        return MediaBadgeInfo.None;
    }

    private static MediaBadgeInfo InspectJpeg(Stream stream)
    {
        var text = ReadPrefixLatin1(stream, 0, JpegProbeBytes);
        if (text.Contains("hdrgm:Version", StringComparison.Ordinal) ||
            text.Contains("GainMapMax", StringComparison.Ordinal))
        {
            return new MediaBadgeInfo(true, "HDR", "Ultra HDR");
        }

        return MediaBadgeInfo.None;
    }

    private static MediaBadgeInfo InspectQuickTime(Stream stream)
    {
        long pos = 0;
        var length = stream.Length;
        Span<byte> hdr = stackalloc byte[8];
        Span<byte> extHdr = stackalloc byte[8];

        while (pos + 8 <= length)
        {
            stream.Position = pos;
            if (!ReadExact(stream, hdr)) break;

            long size = BinaryPrimitives.ReadUInt32BigEndian(hdr[..4]);
            var type = Encoding.ASCII.GetString(hdr[4..8]);
            long headerLen = 8;

            if (size == 1)
            {
                if (pos + 16 > length || !ReadExact(stream, extHdr)) break;
                var extSize = BinaryPrimitives.ReadUInt64BigEndian(extHdr);
                if (extSize > (ulong)(length - pos)) break;
                size = (long)extSize;
                headerLen = 16;
            }
            else if (size == 0)
            {
                size = length - pos;
            }

            if (size < headerLen || pos + size > length) break;

            if (type == "moov")
            {
                var payloadStart = pos + headerLen;
                var toRead = (int)Math.Min(size - headerLen, MoovProbeBytes);
                if (toRead <= 0) return MediaBadgeInfo.None;

                var buf = new byte[toRead];
                stream.Position = payloadStart;
                var read = ReadUpTo(stream, buf);
                var span = buf.AsSpan(0, read);
                var ascii = Encoding.Latin1.GetString(span);

                if (ascii.Contains("dvcC", StringComparison.Ordinal) ||
                    ascii.Contains("dvvC", StringComparison.Ordinal))
                {
                    return new MediaBadgeInfo(true, "HDR", "Dolby Vision HDR");
                }

                // Scan colr box with nclx or nclc color parameters:
                // 'colr' + 4-byte color type ('nclx'/'nclc') + 2B primaries + 2B transfer + 2B matrix
                var searchIdx = 0;
                while (searchIdx <= ascii.Length - 14)
                {
                    var idx = ascii.IndexOf("colr", searchIdx, StringComparison.Ordinal);
                    if (idx < 0 || idx + 14 > span.Length) break;

                    var colorType = ascii.AsSpan(idx + 4, 4);
                    if (colorType.SequenceEqual("nclx") || colorType.SequenceEqual("nclc"))
                    {
                        var transfer = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(idx + 10, 2));
                        if (transfer == 18)
                        {
                            return new MediaBadgeInfo(true, "HDR", "HLG 10-bit HDR");
                        }

                        if (transfer == 16)
                        {
                            return new MediaBadgeInfo(true, "HDR", "HDR10 (PQ)");
                        }
                    }

                    searchIdx = idx + 4;
                }

                return MediaBadgeInfo.None;
            }

            pos += size;
        }

        return MediaBadgeInfo.None;
    }

    private static string ReadPrefixLatin1(Stream stream, long offset, int maxBytes)
    {
        var count = (int)Math.Min(Math.Max(0, stream.Length - offset), maxBytes);
        if (count == 0) return string.Empty;
        stream.Position = offset;
        var buf = new byte[count];
        var read = ReadUpTo(stream, buf);
        return Encoding.Latin1.GetString(buf, 0, read);
    }

    private static int ReadUpTo(Stream stream, byte[] buffer)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var read = stream.Read(buffer, total, buffer.Length - total);
            if (read == 0) break;
            total += read;
        }
        return total;
    }

    private static bool ReadExact(Stream stream, Span<byte> buffer)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var read = stream.Read(buffer[total..]);
            if (read == 0) return false;
            total += read;
        }
        return true;
    }
}
