using System.Runtime.CompilerServices;
using AppleLive.Core.Abstractions;
using AppleLive.Core.Domain;
using AppleLive.Core.Models;

namespace AppleLive.Device.Windows.Simulated;

public sealed class SimulatedPhoneMediaSource : IPhoneMediaSource
{
    private readonly string _deviceRootPath;
    private readonly DeviceId _deviceId;
    private readonly string _friendlyName;

    public bool SimulateDisconnected { get; set; }
    public bool SimulateLocked { get; set; }
    public string? FailMidStreamForFileName { get; set; }
    public long FailAfterBytes { get; set; } = 16;
    public HashSet<string> CloudOnlyFileNames { get; } = new(StringComparer.OrdinalIgnoreCase);

    public string ProviderName => "Simulated iPhone DCIM Source";

    public SimulatedPhoneMediaSource(
        string deviceRootPath,
        string deviceId = "sim-iphone-01",
        string friendlyName = "Simulated iPhone")
    {
        _deviceRootPath = deviceRootPath;
        _deviceId = new DeviceId(deviceId);
        _friendlyName = friendlyName;
    }

    public Task<DeviceStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        if (SimulateDisconnected || !Directory.Exists(_deviceRootPath))
        {
            return Task.FromResult(new DeviceStatus(
                null, null, DeviceConnectionState.Disconnected, "设备未连接（模拟断开）", false));
        }

        if (SimulateLocked)
        {
            return Task.FromResult(new DeviceStatus(
                _deviceId, _friendlyName, DeviceConnectionState.LockedOrUntrusted, "设备已锁定或未信任（模拟）", false));
        }

        return Task.FromResult(new DeviceStatus(
            _deviceId, _friendlyName, DeviceConnectionState.ConnectedReady, $"已就绪：{_friendlyName}", true));
    }

    public async IAsyncEnumerable<DeviceMediaCandidate> EnumerateAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var status = await GetStatusAsync(cancellationToken).ConfigureAwait(false);
        if (!status.CanEnumerateMedia)
        {
            throw new InvalidOperationException(status.Message);
        }

        var files = Directory.GetFiles(_deviceRootPath, "*", SearchOption.AllDirectories)
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase);

        foreach (var filePath in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = Path.GetFileName(filePath);
            if (!MediaTypeSniffer.IsCandidateExtension(name)) continue;

            var rel = Path.GetRelativePath(_deviceRootPath, filePath).Replace('\\', '/');
            var folder = Path.GetDirectoryName(rel)?.Replace('\\', '/') ?? string.Empty;
            var info = new FileInfo(filePath);
            var isCloud = CloudOnlyFileNames.Contains(name) || info.Length == 0;
            var ext = Path.GetExtension(name);
            var role = ext.Equals(".mov", StringComparison.OrdinalIgnoreCase) ||
                       ext.Equals(".mp4", StringComparison.OrdinalIgnoreCase) ||
                       ext.Equals(".m4v", StringComparison.OrdinalIgnoreCase)
                ? FileRole.Video
                : FileRole.Photo;

            yield return new DeviceMediaCandidate(
                _deviceId,
                new DeviceResourceId(filePath),
                rel,
                name,
                folder,
                role,
                isCloud ? 0 : info.Length,
                new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero),
                new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero),
                AppleContentIdentifier: null,
                IsCloudOnlyOrUnreadable: isCloud,
                UnreadableReason: isCloud ? "该原片仅保存在 iCloud（未下载到本机）" : null);
        }
    }

    public Task<Stream> OpenReadAsync(DeviceResourceId resourceId, CancellationToken cancellationToken = default)
    {
        if (SimulateDisconnected)
        {
            throw new IOException("设备在传输过程中已断开连接（模拟断线）");
        }

        if (!File.Exists(resourceId.Value))
        {
            throw new FileNotFoundException("设备资源不存在", resourceId.Value);
        }

        var fileName = Path.GetFileName(resourceId.Value);
        Stream inner = new FileStream(resourceId.Value, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (!string.IsNullOrEmpty(FailMidStreamForFileName) &&
            string.Equals(fileName, FailMidStreamForFileName, StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult<Stream>(new FaultInjectingReadStream(inner, FailAfterBytes));
        }

        return Task.FromResult(inner);
    }

    private sealed class FaultInjectingReadStream(Stream inner, long maxBytes) : Stream
    {
        private long _readSoFar;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position { get => _readSoFar; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_readSoFar >= maxBytes)
            {
                throw new IOException("模拟 USB 传输中断或拔出设备");
            }

            var allowed = (int)Math.Min(count, maxBytes - _readSoFar);
            var read = inner.Read(buffer, offset, allowed);
            _readSoFar += read;
            if (_readSoFar >= maxBytes)
            {
                throw new IOException("模拟 USB 传输中断或拔出设备");
            }
            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_readSoFar >= maxBytes)
            {
                throw new IOException("模拟 USB 传输中断或拔出设备");
            }

            var allowed = (int)Math.Min(buffer.Length, maxBytes - _readSoFar);
            var read = await inner.ReadAsync(buffer[..allowed], cancellationToken).ConfigureAwait(false);
            _readSoFar += read;
            if (_readSoFar >= maxBytes)
            {
                throw new IOException("模拟 USB 传输中断或拔出设备");
            }
            return read;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }
}
