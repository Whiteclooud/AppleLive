using System.Buffers.Binary;
using System.IO;
using System.Text;
using Microsoft.Data.Sqlite;
using SkiaSharp;

namespace AppleLive.Infrastructure.Tests;

internal sealed class TempTestWorkspace : IDisposable
{
    public string Root { get; }
    public string AppDataDir { get; }
    public string LibraryDir { get; }
    public string DeviceDir { get; }

    public TempTestWorkspace()
    {
        Root = Path.Combine(Path.GetTempPath(), "AppleLiveTests_" + Guid.NewGuid().ToString("N"));
        AppDataDir = Path.Combine(Root, "AppData");
        LibraryDir = Path.Combine(Root, "UserPhotos");
        DeviceDir = Path.Combine(Root, "PhoneDCIM", "100APPLE");
        Directory.CreateDirectory(AppDataDir);
        Directory.CreateDirectory(LibraryDir);
        Directory.CreateDirectory(DeviceDir);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(Root))
            {
                Directory.Delete(Root, recursive: true);
            }
        }
        catch
        {
            // Best effort temp cleanup
        }
    }
}

internal static class TestMediaFactory
{
    public static void WriteValidJpeg(string path, byte r = 40, byte g = 120, byte b = 100, int width = 64, int height = 48)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var stride = width * 4;
        var pixels = new byte[stride * height];
        for (var i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = b;
            pixels[i + 1] = g;
            pixels[i + 2] = r;
            pixels[i + 3] = 255;
        }

        var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque);
        using var image = SKImage.FromPixelCopy(info, pixels, stride);
        using var encoded = image.Encode(SKEncodedImageFormat.Jpeg, 85);
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        encoded.SaveTo(fs);
    }

    public static void WriteMinimalQuickTimeMov(string path, string? appleContentId = null, double durationSeconds = 2.0)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        // ftyp atom: size(4) + "ftyp" + "qt  " + minor(4) + "qt  "
        var ftyp = BuildAtom("ftyp", [
            .. Encoding.ASCII.GetBytes("qt  "),
            0x00, 0x00, 0x00, 0x00,
            .. Encoding.ASCII.GetBytes("qt  ")
        ]);

        // mvhd version 0 (100 bytes payload)
        var mvhdPayload = new byte[100];
        uint timescale = 600;
        uint durationUnits = (uint)(durationSeconds * timescale);
        BinaryPrimitives.WriteUInt32BigEndian(mvhdPayload.AsSpan(12, 4), timescale);
        BinaryPrimitives.WriteUInt32BigEndian(mvhdPayload.AsSpan(16, 4), durationUnits);
        var mvhd = BuildAtom("mvhd", mvhdPayload);

        var moovChildren = new List<byte>();
        moovChildren.AddRange(mvhd);

        if (!string.IsNullOrWhiteSpace(appleContentId))
        {
            var keyName = Encoding.UTF8.GetBytes("com.apple.quicktime.content.identifier");
            var keyEntry = new List<byte>();
            var keySize = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(keySize, 8 + keyName.Length);
            keyEntry.AddRange(keySize);
            keyEntry.AddRange(Encoding.ASCII.GetBytes("mdta"));
            keyEntry.AddRange(keyName);

            var keysHeader = new byte[8];
            BinaryPrimitives.WriteUInt32BigEndian(keysHeader.AsSpan(4, 4), 1); // count = 1
            var keysAtom = BuildAtom("keys", [.. keysHeader, .. keyEntry]);

            var valBytes = Encoding.UTF8.GetBytes(appleContentId);
            var dataAtom = BuildAtom("data", [
                0x00, 0x00, 0x00, 0x01, // UTF-8 type
                0x00, 0x00, 0x00, 0x00,
                .. valBytes
            ]);

            var itemIndexBytes = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(itemIndexBytes, 1);
            var ilstItem = new List<byte>();
            var ilstItemSize = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(ilstItemSize, 8 + dataAtom.Length);
            ilstItem.AddRange(ilstItemSize);
            ilstItem.AddRange(itemIndexBytes);
            ilstItem.AddRange(dataAtom);

            var ilstAtom = BuildAtom("ilst", ilstItem.ToArray());
            var metaAtom = BuildAtom("meta", [.. keysAtom, .. ilstAtom]);
            moovChildren.AddRange(metaAtom);
        }

        var moov = BuildAtom("moov", moovChildren.ToArray());
        var bytes = new byte[ftyp.Length + moov.Length];
        Buffer.BlockCopy(ftyp, 0, bytes, 0, ftyp.Length);
        Buffer.BlockCopy(moov, 0, bytes, ftyp.Length, moov.Length);
        File.WriteAllBytes(path, bytes);
    }

    private static byte[] BuildAtom(string type, byte[] payload)
    {
        var atom = new byte[8 + payload.Length];
        BinaryPrimitives.WriteInt32BigEndian(atom.AsSpan(0, 4), atom.Length);
        Encoding.ASCII.GetBytes(type, atom.AsSpan(4, 4));
        Buffer.BlockCopy(payload, 0, atom, 8, payload.Length);
        return atom;
    }
}
