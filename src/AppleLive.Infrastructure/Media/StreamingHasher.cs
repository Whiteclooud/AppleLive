using System.Buffers;
using System.IO;
using System.Security.Cryptography;

namespace AppleLive.Infrastructure.Media;

public static class StreamingHasher
{
    public const int DefaultBufferSize = 128 * 1024;

    public static async Task<(long TotalBytes, string Sha256Hex)> ComputeSha256Async(
        string filePath,
        CancellationToken cancellationToken = default)
    {
        await using var stream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite,
            DefaultBufferSize,
            useAsync: true);

        return await ComputeSha256Async(stream, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<(long TotalBytes, string Sha256Hex)> ComputeSha256Async(
        Stream source,
        CancellationToken cancellationToken = default)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(DefaultBufferSize);
        long total = 0;

        try
        {
            while (true)
            {
                var read = await source.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false);
                if (read <= 0) break;

                hasher.AppendData(buffer, 0, read);
                total += read;
            }

            var hash = hasher.GetHashAndReset();
            return (total, Convert.ToHexStringLower(hash));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public static async Task<(long TotalBytes, string Sha256Hex)> CopyAndHashAsync(
        Stream source,
        Stream destination,
        Action<long>? onBytesCopied = null,
        CancellationToken cancellationToken = default)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(DefaultBufferSize);
        long total = 0;

        try
        {
            while (true)
            {
                var read = await source.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false);
                if (read <= 0) break;

                await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                hasher.AppendData(buffer, 0, read);
                total += read;
                onBytesCopied?.Invoke(total);
            }

            await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
            var hash = hasher.GetHashAndReset();
            return (total, Convert.ToHexStringLower(hash));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
