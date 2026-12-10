using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace AppleLive.Device.Windows.Wpd;

internal sealed class WpdReadStream : Stream
{
    private IStream? _comStream;
    private readonly Action? _onDispose;
    private readonly long _length;
    private readonly int _maxChunkSize;
    private long _position;
    private bool _disposed;

    public WpdReadStream(IStream comStream, long knownLength, uint optimalChunkSize = 0, Action? onDispose = null)
    {
        _comStream = comStream;
        _length = knownLength;
        _maxChunkSize = optimalChunkSize > 0 ? (int)Math.Min(optimalChunkSize, 256 * 1024) : 0;
        _onDispose = onDispose;
    }

    public override bool CanRead => !_disposed;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => _length;

    public override long Position
    {
        get => _position;
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_comStream is null || count == 0) return 0;

        var effectiveCount = _maxChunkSize > 0 ? Math.Min(count, _maxChunkSize) : count;
        var temp = offset == 0 ? buffer : new byte[effectiveCount];
        var bytesReadPtr = Marshal.AllocCoTaskMem(sizeof(int));
        try
        {
            _comStream.Read(temp, effectiveCount, bytesReadPtr);
            var read = Marshal.ReadInt32(bytesReadPtr);
            if (read > 0 && offset != 0)
            {
                Buffer.BlockCopy(temp, 0, buffer, offset, read);
            }

            _position += read;
            return read;
        }
        finally
        {
            Marshal.FreeCoTaskMem(bytesReadPtr);
        }
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Read(buffer, offset, count));
    }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var temp = new byte[buffer.Length];
        var read = Read(temp, 0, temp.Length);
        if (read > 0)
        {
            temp.AsSpan(0, read).CopyTo(buffer.Span);
        }
        return ValueTask.FromResult(read);
    }

    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (_disposed) return;
        _disposed = true;

        if (_comStream is not null)
        {
            try { Marshal.ReleaseComObject(_comStream); } catch { /* ignore */ }
            _comStream = null;
        }

        _onDispose?.Invoke();
        base.Dispose(disposing);
    }
}
