using System.Text;
using AppleLive.Core.Models;

namespace AppleLive.Core.Domain;

public static class MediaTypeSniffer
{
    private static readonly HashSet<string> StillExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".heic", ".heif", ".png", ".webp", ".gif"
    };

    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mov", ".mp4", ".m4v"
    };

    private static readonly HashSet<string> HeicBrands = new(StringComparer.Ordinal)
    {
        "heic", "heix", "hevc", "hevx", "mif1", "msf1", "heim", "heis", "hevm", "hevs", "avif"
    };

    private static readonly HashSet<string> Mp4Brands = new(StringComparer.Ordinal)
    {
        "mp41", "mp42", "isom", "iso2", "iso5", "iso6", "avc1", "M4V ", "m4v ", "f4v "
    };

    public static bool IsCandidateExtension(string fileName)
    {
        var ext = Path.GetExtension(fileName);
        return StillExtensions.Contains(ext) || VideoExtensions.Contains(ext);
    }

    public static SniffedMediaInfo Sniff(string fileName, ReadOnlySpan<byte> headerBytes)
    {
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        if (headerBytes.Length < 4)
        {
            return BuildFallback(ext, isHeaderValid: false);
        }

        // JPEG: FF D8 FF
        if (headerBytes[0] == 0xFF && headerBytes[1] == 0xD8 && headerBytes[2] == 0xFF)
        {
            return new SniffedMediaInfo(true, FileRole.Photo, "JPEG", true, false, false, true);
        }

        // PNG: 89 50 4E 47 0D 0A 1A 0A
        if (headerBytes.Length >= 8 &&
            headerBytes[0] == 0x89 && headerBytes[1] == 0x50 && headerBytes[2] == 0x4E && headerBytes[3] == 0x47 &&
            headerBytes[4] == 0x0D && headerBytes[5] == 0x0A && headerBytes[6] == 0x1A && headerBytes[7] == 0x0A)
        {
            return new SniffedMediaInfo(true, FileRole.Photo, "PNG", true, false, false, true);
        }

        // GIF: GIF87a / GIF89a
        if (headerBytes.Length >= 6 &&
            headerBytes[0] == (byte)'G' && headerBytes[1] == (byte)'I' && headerBytes[2] == (byte)'F' &&
            headerBytes[3] == (byte)'8' && (headerBytes[4] == (byte)'7' || headerBytes[4] == (byte)'9') &&
            headerBytes[5] == (byte)'a')
        {
            return new SniffedMediaInfo(true, FileRole.Photo, "GIF", true, false, false, true);
        }

        // WEBP: RIFF....WEBP
        if (headerBytes.Length >= 12 &&
            headerBytes[0] == (byte)'R' && headerBytes[1] == (byte)'I' && headerBytes[2] == (byte)'F' && headerBytes[3] == (byte)'F' &&
            headerBytes[8] == (byte)'W' && headerBytes[9] == (byte)'E' && headerBytes[10] == (byte)'B' && headerBytes[11] == (byte)'P')
        {
            return new SniffedMediaInfo(true, FileRole.Photo, "WEBP", true, false, false, true);
        }

        // ISO-BMFF: size (4 bytes) + "ftyp" (4 bytes) + major_brand (4 bytes)
        if (headerBytes.Length >= 12 &&
            headerBytes[4] == (byte)'f' && headerBytes[5] == (byte)'t' && headerBytes[6] == (byte)'y' && headerBytes[7] == (byte)'p')
        {
            var brand = Encoding.ASCII.GetString(headerBytes.Slice(8, 4));
            if (HeicBrands.Contains(brand))
            {
                return new SniffedMediaInfo(true, FileRole.Photo, "HEIC", true, false, false, true);
            }

            if (string.Equals(brand, "qt  ", StringComparison.Ordinal))
            {
                return new SniffedMediaInfo(true, FileRole.Video, "MOV", false, true, true, true);
            }

            if (Mp4Brands.Contains(brand))
            {
                var format = ext == ".mov" ? "MOV" : "MP4";
                return new SniffedMediaInfo(true, FileRole.Video, format, false, true, ext == ".mov", true);
            }

            // Check compatible brands (4-byte chunks after minor_version at offset 16)
            for (var offset = 16; offset + 4 <= headerBytes.Length && offset < 64; offset += 4)
            {
                var compat = Encoding.ASCII.GetString(headerBytes.Slice(offset, 4));
                if (HeicBrands.Contains(compat))
                {
                    return new SniffedMediaInfo(true, FileRole.Photo, "HEIC", true, false, false, true);
                }

                if (string.Equals(compat, "qt  ", StringComparison.Ordinal))
                {
                    return new SniffedMediaInfo(true, FileRole.Video, "MOV", false, true, true, true);
                }

                if (Mp4Brands.Contains(compat))
                {
                    return new SniffedMediaInfo(true, FileRole.Video, "MP4", false, true, ext == ".mov", true);
                }
            }
        }

        return BuildFallback(ext, isHeaderValid: false);
    }

    private static SniffedMediaInfo BuildFallback(string ext, bool isHeaderValid)
    {
        if (StillExtensions.Contains(ext))
        {
            var name = ext.TrimStart('.').ToUpperInvariant();
            return new SniffedMediaInfo(true, FileRole.Photo, name, true, false, false, isHeaderValid);
        }

        if (VideoExtensions.Contains(ext))
        {
            var name = ext.TrimStart('.').ToUpperInvariant();
            return new SniffedMediaInfo(true, FileRole.Video, name, false, true, ext == ".mov", isHeaderValid);
        }

        return new SniffedMediaInfo(false, FileRole.Other, "UNKNOWN", false, false, false, false);
    }
}
