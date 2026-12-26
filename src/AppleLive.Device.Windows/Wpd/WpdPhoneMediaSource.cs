using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using AppleLive.Core.Abstractions;
using AppleLive.Core.Domain;
using AppleLive.Core.Models;

namespace AppleLive.Device.Windows.Wpd;

public sealed class WpdPhoneMediaSource : IFolderStreamingPhoneMediaSource, IDisposable
{
    private const string ClientName = "AppleLive";

    private sealed class CachedWpdSession : IDisposable
    {
        public required string PnpId { get; init; }
        public required IPortableDevice Device { get; init; }
        public required IPortableDeviceContent Content { get; init; }
        public required IPortableDeviceProperties Properties { get; init; }
        public required IPortableDeviceResources Resources { get; init; }

        public void Dispose()
        {
            ReleaseCom(Resources);
            ReleaseCom(Properties);
            ReleaseCom(Content);
            CloseAndReleaseDevice(Device);
        }
    }

    private readonly object _sessionLock = new();
    private CachedWpdSession? _cachedSession;
    private bool _disposed;

    public string ProviderName => "Windows Portable Devices (WPD)";

    public async Task<DeviceStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        return await Task.Run(GetStatusSync, cancellationToken).ConfigureAwait(false);
    }

    public async IAsyncEnumerable<DeviceMediaCandidate> EnumerateAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var channel = Channel.CreateBounded<DeviceMediaCandidate>(new BoundedChannelOptions(128)
        {
            SingleWriter = true,
            SingleReader = true
        });

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var producer = Task.Run(() => ProduceEnumerateItems(channel.Writer, linkedCts.Token), CancellationToken.None);

        try
        {
            await foreach (var item in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                yield return item;
            }
        }
        finally
        {
            linkedCts.Cancel();
            try
            {
                await producer.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected when caller stops early or cancels
            }
        }
    }

    public async IAsyncEnumerable<DeviceFolderBatch> EnumerateByFolderAsync(
        int? maxCandidates = null,
        IProgress<string>? scanProgress = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var channel = Channel.CreateBounded<DeviceFolderBatch>(new BoundedChannelOptions(4)
        {
            SingleWriter = true,
            SingleReader = true
        });

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var producer = Task.Run(
            () => ProduceFolderBatches(channel.Writer, maxCandidates, scanProgress, linkedCts.Token),
            CancellationToken.None);

        try
        {
            await foreach (var batch in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                yield return batch;
            }
        }
        finally
        {
            linkedCts.Cancel();
            try
            {
                await producer.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected when caller stops early or cancels
            }
        }
    }

    public async Task<Stream> OpenReadAsync(
        DeviceResourceId resourceId,
        CancellationToken cancellationToken = default)
    {
        return await Task.Run(() => OpenReadSync(resourceId), cancellationToken).ConfigureAwait(false);
    }

    public void Dispose()
    {
        lock (_sessionLock)
        {
            if (_disposed) return;
            _disposed = true;
            _cachedSession?.Dispose();
            _cachedSession = null;
        }
    }

    private DeviceStatus GetStatusSync()
    {
        IPortableDeviceManager? manager = null;
        try
        {
            manager = (IPortableDeviceManager)WpdNativeMethods.CreateComInstance(WpdGuids.ClsidPortableDeviceManager)!;
            manager.RefreshDeviceList();

            var devices = GetAllWpdDeviceIds(manager);
            var appleDevice = FindAppleDevice(manager, devices);
            if (appleDevice is null)
            {
                ResetCachedSession();
                return new DeviceStatus(
                    null,
                    null,
                    DeviceConnectionState.Disconnected,
                    "未检测到已连接的 iPhone。请使用 USB 线连接手机并确保已安装 Apple Devices 驱动。",
                    CanEnumerateMedia: false);
            }

            var (pnpId, friendlyName) = appleDevice.Value;

            IPortableDevice? device = null;
            IPortableDeviceContent? content = null;
            try
            {
                device = OpenDevice(pnpId);
                device.Content(out content);
                var rootChildren = ListChildObjectIds(content, "DEVICE");
                var hasAccessibleStorageContents = rootChildren.Any(storageId =>
                    ListChildObjectIds(content, storageId).Count > 0);

                if (rootChildren.Count == 0 || !hasAccessibleStorageContents)
                {
                    return new DeviceStatus(
                        new DeviceId(pnpId),
                        friendlyName,
                        DeviceConnectionState.LockedOrUntrusted,
                        $"已检测到 {friendlyName}，但当前无法读取手机照片目录。请：① 解锁 iPhone 屏幕；② 在手机弹窗点击「允许」或「信任」（若未弹出请重新插拔数据线）；③ 建议在 iPhone「设置 → 照片 → 传输到 Mac 或 PC」中选择「保留原片」，完成后点击「刷新设备」。",
                        CanEnumerateMedia: false);
                }

                return new DeviceStatus(
                    new DeviceId(pnpId),
                    friendlyName,
                    DeviceConnectionState.ConnectedReady,
                    $"已就绪：{friendlyName}（通过 {ProviderName} 读取）",
                    CanEnumerateMedia: true);
            }
            catch (UnauthorizedAccessException)
            {
                ResetCachedSession();
                return new DeviceStatus(
                    new DeviceId(pnpId),
                    friendlyName,
                    DeviceConnectionState.LockedOrUntrusted,
                    $"iPhone ({friendlyName}) 当前已锁定或未信任此电脑，请解锁并授予权限。",
                    CanEnumerateMedia: false);
            }
            catch (COMException comEx)
            {
                ResetCachedSession();
                return new DeviceStatus(
                    new DeviceId(pnpId),
                    friendlyName,
                    DeviceConnectionState.Error,
                    $"无法访问 {friendlyName} (0x{comEx.ErrorCode:X8})：{comEx.Message}",
                    CanEnumerateMedia: false);
            }
            finally
            {
                ReleaseCom(content);
                CloseAndReleaseDevice(device);
            }
        }
        catch (Exception ex)
        {
            ResetCachedSession();
            return new DeviceStatus(
                null,
                null,
                DeviceConnectionState.DriverMissing,
                $"WPD 设备接口不可用：{ex.Message}",
                CanEnumerateMedia: false);
        }
        finally
        {
            ReleaseCom(manager);
        }
    }

    private void ProduceEnumerateItems(ChannelWriter<DeviceMediaCandidate> writer, CancellationToken cancellationToken)
    {
        Exception? failure = null;
        IPortableDeviceManager? manager = null;
        IPortableDevice? device = null;
        IPortableDeviceContent? content = null;
        IPortableDeviceProperties? properties = null;
        IPortableDeviceKeyCollection? keys = null;

        try
        {
            manager = (IPortableDeviceManager)WpdNativeMethods.CreateComInstance(WpdGuids.ClsidPortableDeviceManager)!;
            var apple = FindAppleDevice(manager, GetAllWpdDeviceIds(manager));
            if (apple is null) return;

            var (pnpId, _) = apple.Value;
            var deviceId = new DeviceId(pnpId);
            device = OpenDevice(pnpId);
            device.Content(out content);
            content.Properties(out properties);

            keys = (IPortableDeviceKeyCollection)WpdNativeMethods.CreateComInstance(WpdGuids.ClsidPortableDeviceKeyCollection)!;
            var k1 = WpdGuids.WPD_OBJECT_NAME; keys.Add(ref k1);
            var k2 = WpdGuids.WPD_OBJECT_ORIGINAL_FILE_NAME; keys.Add(ref k2);
            var k3 = WpdGuids.WPD_OBJECT_CONTENT_TYPE; keys.Add(ref k3);
            var k4 = WpdGuids.WPD_OBJECT_SIZE; keys.Add(ref k4);
            var k5 = WpdGuids.WPD_OBJECT_DATE_MODIFIED; keys.Add(ref k5);
            var k6 = WpdGuids.WPD_OBJECT_DATE_CREATED; keys.Add(ref k6);
            var k7 = WpdGuids.WPD_OBJECT_PERSISTENT_UNIQUE_ID; keys.Add(ref k7);

            var stack = new Stack<(string ObjectId, string FolderHint)>();
            stack.Push(("DEVICE", string.Empty));

            while (stack.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (parentId, folderHint) = stack.Pop();

                foreach (var childId in ListChildObjectIds(content, parentId))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    IPortableDeviceValues? vals = null;
                    DeviceMediaCandidate? candidate = null;
                    try
                    {
                        properties.GetValues(childId, keys, out vals);
                        var contentType = TryGetGuid(vals, WpdGuids.WPD_OBJECT_CONTENT_TYPE);
                        var origName = TryGetString(vals, WpdGuids.WPD_OBJECT_ORIGINAL_FILE_NAME);
                        var objName = TryGetString(vals, WpdGuids.WPD_OBJECT_NAME);
                        var name = PickBestFileName(origName, objName, childId);

                        if (contentType == WpdGuids.WpdContentTypeFolder ||
                            contentType == WpdGuids.WpdContentTypeFunctionalObject)
                        {
                            var nextFolder = string.IsNullOrEmpty(folderHint) ? name : $"{folderHint}/{name}";
                            stack.Push((childId, nextFolder));
                            continue;
                        }

                        if (!MediaTypeSniffer.IsCandidateExtension(name))
                        {
                            continue;
                        }

                        var size = TryGetUlong(vals, WpdGuids.WPD_OBJECT_SIZE);
                        var persistentId = TryGetString(vals, WpdGuids.WPD_OBJECT_PERSISTENT_UNIQUE_ID) ?? childId;
                        var modDate = TryGetFileTimeOrVariantDate(vals, WpdGuids.WPD_OBJECT_DATE_MODIFIED);
                        var createdDate = TryGetFileTimeOrVariantDate(vals, WpdGuids.WPD_OBJECT_DATE_CREATED);
                        var stableSourceKey = DeduplicationEvaluator.BuildStableWpdSourceKey(
                            folderHint,
                            name,
                            checked((long)size),
                            modDate ?? createdDate,
                            persistentId);
                        var role = InferRole(name);
                        var isUnreadable = size == 0;

                        candidate = new DeviceMediaCandidate(
                            deviceId,
                            new DeviceResourceId(childId),
                            stableSourceKey,
                            name,
                            folderHint,
                            role,
                            checked((long)size),
                            modDate,
                            createdDate ?? modDate,
                            AppleContentIdentifier: null,
                            IsCloudOnlyOrUnreadable: isUnreadable,
                            UnreadableReason: isUnreadable ? "设备端资源大小为 0，可能仅存于 iCloud 或尚未下载到本地" : null);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch
                    {
                        // Skip individual unreadable WPD node without halting enumeration
                    }
                    finally
                    {
                        ReleaseCom(vals);
                    }

                    if (candidate is not null)
                    {
                        writer.WriteAsync(candidate, cancellationToken).AsTask().GetAwaiter().GetResult();
                    }
                }
            }
        }
        catch (Exception ex)
        {
            failure = ex;
        }
        finally
        {
            ReleaseCom(keys);
            ReleaseCom(properties);
            ReleaseCom(content);
            CloseAndReleaseDevice(device);
            ReleaseCom(manager);
            writer.TryComplete(failure);
        }
    }

    private void ProduceFolderBatches(
        ChannelWriter<DeviceFolderBatch> writer,
        int? maxCandidates,
        IProgress<string>? scanProgress,
        CancellationToken cancellationToken)
    {
        Exception? failure = null;
        IPortableDeviceManager? manager = null;
        IPortableDevice? device = null;
        IPortableDeviceContent? content = null;
        IPortableDeviceProperties? properties = null;
        IPortableDeviceKeyCollection? folderKeys = null;
        IPortableDeviceKeyCollection? fileKeys = null;

        try
        {
            manager = (IPortableDeviceManager)WpdNativeMethods.CreateComInstance(WpdGuids.ClsidPortableDeviceManager)!;
            var apple = FindAppleDevice(manager, GetAllWpdDeviceIds(manager));
            if (apple is null) return;

            var (pnpId, _) = apple.Value;
            var deviceId = new DeviceId(pnpId);
            device = OpenDevice(pnpId);
            device.Content(out content);
            content.Properties(out properties);

            folderKeys = (IPortableDeviceKeyCollection)WpdNativeMethods.CreateComInstance(WpdGuids.ClsidPortableDeviceKeyCollection)!;
            var fk1 = WpdGuids.WPD_OBJECT_NAME; folderKeys.Add(ref fk1);
            var fk2 = WpdGuids.WPD_OBJECT_ORIGINAL_FILE_NAME; folderKeys.Add(ref fk2);
            var fk3 = WpdGuids.WPD_OBJECT_CONTENT_TYPE; folderKeys.Add(ref fk3);

            fileKeys = (IPortableDeviceKeyCollection)WpdNativeMethods.CreateComInstance(WpdGuids.ClsidPortableDeviceKeyCollection)!;
            var k1 = WpdGuids.WPD_OBJECT_NAME; fileKeys.Add(ref k1);
            var k2 = WpdGuids.WPD_OBJECT_ORIGINAL_FILE_NAME; fileKeys.Add(ref k2);
            var k3 = WpdGuids.WPD_OBJECT_CONTENT_TYPE; fileKeys.Add(ref k3);
            var k4 = WpdGuids.WPD_OBJECT_SIZE; fileKeys.Add(ref k4);
            var k5 = WpdGuids.WPD_OBJECT_DATE_MODIFIED; fileKeys.Add(ref k5);
            var k6 = WpdGuids.WPD_OBJECT_DATE_CREATED; fileKeys.Add(ref k6);
            var k7 = WpdGuids.WPD_OBJECT_PERSISTENT_UNIQUE_ID; fileKeys.Add(ref k7);

            scanProgress?.Report("正在快速读取 iPhone 相册目录结构...");

            // Fast tree discovery: list object IDs only and inspect folder metadata nodes.
            var leafFolders = new List<(string FolderPath, List<string> ChildIds)>();
            var stack = new Stack<(string ObjectId, string FolderPath, bool IsRoot)>();
            stack.Push(("DEVICE", string.Empty, true));

            while (stack.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (parentId, folderPath, isRoot) = stack.Pop();
                var childIds = ListChildObjectIds(content, parentId);
                if (childIds.Count == 0) continue;

                var nonFolderChildren = new List<string>();
                if (isRoot)
                {
                    foreach (var cid in childIds)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var (isFolder, name) = InspectNodeTypeAndName(properties, folderKeys, cid);
                        if (isFolder)
                        {
                            var nextPath = string.IsNullOrEmpty(folderPath) ? name : $"{folderPath}/{name}";
                            stack.Push((cid, nextPath, false));
                        }
                        else
                        {
                            nonFolderChildren.Add(cid);
                        }
                    }

                    if (nonFolderChildren.Count > 0)
                    {
                        leafFolders.Add((string.IsNullOrEmpty(folderPath) ? "Root" : folderPath, nonFolderChildren));
                    }
                }
                else
                {
                    // Check storage-level vs DCIM/month-level directories cheaply by inspecting the first child.
                    var (firstIsFolder, _) = InspectNodeTypeAndName(properties, folderKeys, childIds[0]);
                    if (firstIsFolder)
                    {
                        foreach (var cid in childIds)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            var (isFolder, name) = InspectNodeTypeAndName(properties, folderKeys, cid);
                            if (isFolder)
                            {
                                var nextPath = string.IsNullOrEmpty(folderPath) ? name : $"{folderPath}/{name}";
                                stack.Push((cid, nextPath, false));
                            }
                            else
                            {
                                nonFolderChildren.Add(cid);
                            }
                        }

                        if (nonFolderChildren.Count > 0)
                        {
                            leafFolders.Add((folderPath, nonFolderChildren));
                        }
                    }
                    else
                    {
                        leafFolders.Add((folderPath, childIds));
                    }
                }
            }

            leafFolders.Sort((a, b) => string.Compare(a.FolderPath, b.FolderPath, StringComparison.OrdinalIgnoreCase));
            var totalFolders = leafFolders.Count;
            var totalDeviceObjects = leafFolders.Sum(f => f.ChildIds.Count);
            scanProgress?.Report($"目录总览完成：共 {totalFolders} 个目录 / {totalDeviceObjects} 个对象，开始按目录边扫描边备份...");

            var totalCandidatesEmitted = 0;
            var totalScannedObjects = 0;
            var stopAfterLimit = false;

            for (var fIdx = 0; fIdx < totalFolders && !stopAfterLimit; fIdx++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (folderPath, childIds) = leafFolders[fIdx];
                var batchCandidates = new List<DeviceMediaCandidate>();

                foreach (var childId in childIds)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    totalScannedObjects++;

                    IPortableDeviceValues? vals = null;
                    try
                    {
                        properties.GetValues(childId, fileKeys, out vals);
                        var contentType = TryGetGuid(vals, WpdGuids.WPD_OBJECT_CONTENT_TYPE);
                        var origName = TryGetString(vals, WpdGuids.WPD_OBJECT_ORIGINAL_FILE_NAME);
                        var objName = TryGetString(vals, WpdGuids.WPD_OBJECT_NAME);
                        var name = PickBestFileName(origName, objName, childId);

                        if (contentType == WpdGuids.WpdContentTypeFolder ||
                            contentType == WpdGuids.WpdContentTypeFunctionalObject)
                        {
                            continue;
                        }

                        if (!MediaTypeSniffer.IsCandidateExtension(name))
                        {
                            continue;
                        }

                        if (maxCandidates is { } limit && totalCandidatesEmitted + batchCandidates.Count >= limit)
                        {
                            var lastName = batchCandidates.Count > 0 ? batchCandidates[^1].FileName : null;
                            if (lastName is null ||
                                !string.Equals(
                                    Path.GetFileNameWithoutExtension(lastName),
                                    Path.GetFileNameWithoutExtension(name),
                                    StringComparison.OrdinalIgnoreCase))
                            {
                                stopAfterLimit = true;
                                break;
                            }
                        }

                        var size = TryGetUlong(vals, WpdGuids.WPD_OBJECT_SIZE);
                        var persistentId = TryGetString(vals, WpdGuids.WPD_OBJECT_PERSISTENT_UNIQUE_ID) ?? childId;
                        var modDate = TryGetFileTimeOrVariantDate(vals, WpdGuids.WPD_OBJECT_DATE_MODIFIED);
                        var createdDate = TryGetFileTimeOrVariantDate(vals, WpdGuids.WPD_OBJECT_DATE_CREATED);
                        var stableSourceKey = DeduplicationEvaluator.BuildStableWpdSourceKey(
                            folderPath,
                            name,
                            checked((long)size),
                            modDate ?? createdDate,
                            persistentId);
                        var role = InferRole(name);
                        var isUnreadable = size == 0;

                        batchCandidates.Add(new DeviceMediaCandidate(
                            deviceId,
                            new DeviceResourceId(childId),
                            stableSourceKey,
                            name,
                            folderPath,
                            role,
                            checked((long)size),
                            modDate,
                            createdDate ?? modDate,
                            AppleContentIdentifier: null,
                            IsCloudOnlyOrUnreadable: isUnreadable,
                            UnreadableReason: isUnreadable ? "设备端资源大小为 0，可能仅存于 iCloud 或尚未下载到本地" : null));
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch
                    {
                        // Skip individual unreadable WPD node without halting enumeration
                    }
                    finally
                    {
                        ReleaseCom(vals);
                    }

                    if (totalScannedObjects == 1 || totalScannedObjects % 15 == 0)
                    {
                        scanProgress?.Report(
                            $"正在读取目录 {fIdx + 1}/{totalFolders} ({folderPath}) · 已扫描 {totalScannedObjects}/{totalDeviceObjects} 项...");
                    }
                }

                totalCandidatesEmitted += batchCandidates.Count;
                var batch = new DeviceFolderBatch(
                    FolderIndex: fIdx + 1,
                    TotalFolders: totalFolders,
                    TotalDeviceObjects: totalDeviceObjects,
                    FolderPath: folderPath,
                    RawObjectCount: childIds.Count,
                    Candidates: batchCandidates);

                writer.WriteAsync(batch, cancellationToken).AsTask().GetAwaiter().GetResult();
            }
        }
        catch (Exception ex)
        {
            failure = ex;
        }
        finally
        {
            ReleaseCom(fileKeys);
            ReleaseCom(folderKeys);
            ReleaseCom(properties);
            ReleaseCom(content);
            CloseAndReleaseDevice(device);
            ReleaseCom(manager);
            writer.TryComplete(failure);
        }
    }

    private static (bool IsFolder, string Name) InspectNodeTypeAndName(
        IPortableDeviceProperties properties,
        IPortableDeviceKeyCollection folderKeys,
        string objectId)
    {
        IPortableDeviceValues? vals = null;
        try
        {
            properties.GetValues(objectId, folderKeys, out vals);
            var contentType = TryGetGuid(vals, WpdGuids.WPD_OBJECT_CONTENT_TYPE);
            var origName = TryGetString(vals, WpdGuids.WPD_OBJECT_ORIGINAL_FILE_NAME);
            var objName = TryGetString(vals, WpdGuids.WPD_OBJECT_NAME);
            var name = PickBestFileName(origName, objName, objectId);
            var isFolder = contentType == WpdGuids.WpdContentTypeFolder ||
                           contentType == WpdGuids.WpdContentTypeFunctionalObject;
            return (isFolder, name);
        }
        catch
        {
            return (false, objectId);
        }
        finally
        {
            ReleaseCom(vals);
        }
    }

    private Stream OpenReadSync(DeviceResourceId resourceId)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                return OpenReadWithSession(resourceId);
            }
            catch (COMException) when (attempt == 0)
            {
                ResetCachedSession();
            }
        }

        return OpenReadWithSession(resourceId);
    }

    private Stream OpenReadWithSession(DeviceResourceId resourceId)
    {
        lock (_sessionLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            var session = EnsureCachedSessionLocked();
            IPortableDeviceKeyCollection? keys = null;
            IPortableDeviceValues? vals = null;

            try
            {
                keys = (IPortableDeviceKeyCollection)WpdNativeMethods.CreateComInstance(WpdGuids.ClsidPortableDeviceKeyCollection)!;
                var sizeKey = WpdGuids.WPD_OBJECT_SIZE;
                keys.Add(ref sizeKey);
                session.Properties.GetValues(resourceId.Value, keys, out vals);
                var size = checked((long)TryGetUlong(vals, WpdGuids.WPD_OBJECT_SIZE));

                uint optimalBuffer = 128 * 1024;
                var resKey = WpdGuids.WPD_RESOURCE_DEFAULT;
                session.Resources.GetStream(resourceId.Value, ref resKey, WpdGuids.StgmRead, ref optimalBuffer, out var comStream);

                return new WpdReadStream(comStream, size, optimalBuffer);
            }
            finally
            {
                ReleaseCom(vals);
                ReleaseCom(keys);
            }
        }
    }

    private CachedWpdSession EnsureCachedSessionLocked()
    {
        if (_cachedSession is not null)
        {
            return _cachedSession;
        }

        IPortableDeviceManager? manager = null;
        IPortableDevice? device = null;
        IPortableDeviceContent? content = null;
        IPortableDeviceProperties? props = null;
        IPortableDeviceResources? resources = null;

        try
        {
            manager = (IPortableDeviceManager)WpdNativeMethods.CreateComInstance(WpdGuids.ClsidPortableDeviceManager)!;
            manager.RefreshDeviceList();
            var apple = FindAppleDevice(manager, GetAllWpdDeviceIds(manager))
                ?? throw new IOException("iPhone 已断开连接");

            device = OpenDevice(apple.PnpId);
            device.Content(out content);
            content.Properties(out props);
            content.Transfer(out resources);

            _cachedSession = new CachedWpdSession
            {
                PnpId = apple.PnpId,
                Device = device,
                Content = content,
                Properties = props,
                Resources = resources
            };

            device = null;
            content = null;
            props = null;
            resources = null;
            return _cachedSession;
        }
        finally
        {
            ReleaseCom(resources);
            ReleaseCom(props);
            ReleaseCom(content);
            CloseAndReleaseDevice(device);
            ReleaseCom(manager);
        }
    }

    private void ResetCachedSession()
    {
        lock (_sessionLock)
        {
            _cachedSession?.Dispose();
            _cachedSession = null;
        }
    }

    private static string[] GetAllWpdDeviceIds(IPortableDeviceManager manager)
    {
        uint count = 0;
        manager.GetDevices(null, ref count);
        if (count == 0) return Array.Empty<string>();

        var ptrs = new IntPtr[count];
        try
        {
            manager.GetDevices(ptrs, ref count);
            var ids = new List<string>((int)count);
            for (var i = 0; i < count && i < ptrs.Length; i++)
            {
                if (ptrs[i] == IntPtr.Zero) continue;
                var id = Marshal.PtrToStringUni(ptrs[i]);
                if (!string.IsNullOrWhiteSpace(id))
                {
                    ids.Add(id);
                }
            }
            return [.. ids];
        }
        finally
        {
            for (var i = 0; i < ptrs.Length; i++)
            {
                if (ptrs[i] != IntPtr.Zero)
                {
                    Marshal.FreeCoTaskMem(ptrs[i]);
                    ptrs[i] = IntPtr.Zero;
                }
            }
        }
    }

    private static (string PnpId, string FriendlyName)? FindAppleDevice(
        IPortableDeviceManager manager,
        string[] deviceIds)
    {
        foreach (var id in deviceIds)
        {
            if (string.IsNullOrWhiteSpace(id)) continue;
            var friendly = GetDeviceString(manager.GetDeviceFriendlyName, id);
            var manufacturer = GetDeviceString(manager.GetDeviceManufacturer, id);
            var description = GetDeviceString(manager.GetDeviceDescription, id);

            var isApple = manufacturer.Contains("Apple", StringComparison.OrdinalIgnoreCase) ||
                          friendly.Contains("iPhone", StringComparison.OrdinalIgnoreCase) ||
                          friendly.Contains("iPad", StringComparison.OrdinalIgnoreCase) ||
                          description.Contains("Apple", StringComparison.OrdinalIgnoreCase) ||
                          description.Contains("iPhone", StringComparison.OrdinalIgnoreCase) ||
                          id.Contains("vid_05ac", StringComparison.OrdinalIgnoreCase);

            if (isApple)
            {
                return (id, string.IsNullOrWhiteSpace(friendly) ? "Apple iPhone" : friendly);
            }
        }

        return null;
    }

    private delegate void DeviceStringQuery(string pnpId, IntPtr buffer, ref uint length);

    private static string GetDeviceString(DeviceStringQuery query, string pnpId)
    {
        uint len = 0;
        query(pnpId, IntPtr.Zero, ref len);
        if (len == 0) return string.Empty;

        var buf = Marshal.AllocHGlobal(checked((int)(len * sizeof(char))));
        try
        {
            query(pnpId, buf, ref len);
            return (Marshal.PtrToStringUni(buf) ?? string.Empty).TrimEnd('\0', ' ');
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    private static IPortableDevice OpenDevice(string pnpId)
    {
        IPortableDeviceValues? clientInfo = null;
        try
        {
            clientInfo = (IPortableDeviceValues)WpdNativeMethods.CreateComInstance(WpdGuids.ClsidPortableDeviceValues)!;
            var kName = WpdGuids.WPD_CLIENT_NAME;
            var kMaj = WpdGuids.WPD_CLIENT_MAJOR_VERSION;
            var kMin = WpdGuids.WPD_CLIENT_MINOR_VERSION;
            var kRev = WpdGuids.WPD_CLIENT_REVISION;
            var kSec = WpdGuids.WPD_CLIENT_SECURITY_QUALITY_OF_SERVICE;
            var kAcc = WpdGuids.WPD_CLIENT_DESIRED_ACCESS;

            clientInfo.SetStringValue(ref kName, ClientName);
            clientInfo.SetUnsignedIntegerValue(ref kMaj, 1);
            clientInfo.SetUnsignedIntegerValue(ref kMin, 0);
            clientInfo.SetUnsignedIntegerValue(ref kRev, 0);
            clientInfo.SetUnsignedIntegerValue(ref kSec, WpdGuids.SecurityImpersonation);
            clientInfo.SetUnsignedIntegerValue(ref kAcc, WpdGuids.GenericRead);

            IPortableDevice device;
            try
            {
                device = (IPortableDevice)WpdNativeMethods.CreateComInstance(WpdGuids.ClsidPortableDevice)!;
                device.Open(pnpId, clientInfo);
                return device;
            }
            catch (COMException)
            {
                device = (IPortableDevice)WpdNativeMethods.CreateComInstance(WpdGuids.ClsidPortableDeviceFtm)!;
                device.Open(pnpId, clientInfo);
                return device;
            }
        }
        finally
        {
            ReleaseCom(clientInfo);
        }
    }

    private static List<string> ListChildObjectIds(IPortableDeviceContent content, string parentId)
    {
        var list = new List<string>();
        IEnumPortableDeviceObjectIDs? enumIds = null;
        try
        {
            content.EnumObjects(0, parentId, null, out enumIds);
            var batch = new IntPtr[32];
            while (true)
            {
                Array.Clear(batch);
                var hr = enumIds.Next((uint)batch.Length, batch, out var fetched);
                try
                {
                    if (fetched == 0) break;
                    var limit = Math.Min((int)fetched, batch.Length);
                    for (var i = 0; i < limit; i++)
                    {
                        if (batch[i] == IntPtr.Zero) continue;
                        var objId = Marshal.PtrToStringUni(batch[i]);
                        if (!string.IsNullOrEmpty(objId))
                        {
                            list.Add(objId);
                        }
                    }
                }
                finally
                {
                    for (var i = 0; i < batch.Length; i++)
                    {
                        if (batch[i] != IntPtr.Zero)
                        {
                            Marshal.FreeCoTaskMem(batch[i]);
                            batch[i] = IntPtr.Zero;
                        }
                    }
                }

                if (hr != 0) break;
            }
        }
        finally
        {
            ReleaseCom(enumIds);
        }
        return list;
    }

    private static string PickBestFileName(string? origName, string? objName, string fallbackId)
    {
        var hasOrigExt = !string.IsNullOrWhiteSpace(origName) && Path.HasExtension(origName);
        var hasObjExt = !string.IsNullOrWhiteSpace(objName) && Path.HasExtension(objName);

        if (hasOrigExt && MediaTypeSniffer.IsCandidateExtension(origName!))
        {
            return origName!;
        }

        if (hasObjExt && MediaTypeSniffer.IsCandidateExtension(objName!))
        {
            return objName!;
        }

        if (hasOrigExt) return origName!;
        if (hasObjExt) return objName!;

        return !string.IsNullOrWhiteSpace(origName)
            ? origName
            : !string.IsNullOrWhiteSpace(objName)
                ? objName
                : fallbackId;
    }

    private static FileRole InferRole(string fileName)
    {
        var ext = Path.GetExtension(fileName);
        return ext.Equals(".mov", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".mp4", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".m4v", StringComparison.OrdinalIgnoreCase)
            ? FileRole.Video
            : FileRole.Photo;
    }

    private static string? TryGetString(IPortableDeviceValues values, PROPERTYKEY key)
    {
        IntPtr ptr = IntPtr.Zero;
        try
        {
            var hr = values.GetStringValue(ref key, out ptr);
            return hr == 0 && ptr != IntPtr.Zero ? Marshal.PtrToStringUni(ptr) : null;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (ptr != IntPtr.Zero)
            {
                Marshal.FreeCoTaskMem(ptr);
            }
        }
    }

    private static Guid TryGetGuid(IPortableDeviceValues values, PROPERTYKEY key)
    {
        try
        {
            return values.GetGuidValue(ref key, out var val) == 0 ? val : Guid.Empty;
        }
        catch
        {
            return Guid.Empty;
        }
    }

    private static ulong TryGetUlong(IPortableDeviceValues values, PROPERTYKEY key)
    {
        try
        {
            if (values.GetUnsignedLargeIntegerValue(ref key, out var val) == 0)
            {
                return val;
            }
        }
        catch
        {
            // Fall through to GetValue
        }

        PROPVARIANT pv = default;
        try
        {
            if (values.GetValue(ref key, out pv) != 0)
            {
                return 0;
            }

            return pv.vt switch
            {
                21 => pv.ulongVal,                                     // VT_UI8
                20 => pv.longVal >= 0 ? (ulong)pv.longVal : 0,         // VT_I8
                19 => pv.uintVal,                                      // VT_UI4
                3 => pv.intVal >= 0 ? (ulong)pv.intVal : 0,            // VT_I4
                _ => 0
            };
        }
        catch
        {
            return 0;
        }
        finally
        {
            WpdNativeMethods.PropVariantClear(ref pv);
        }
    }

    private static DateTimeOffset? TryGetFileTimeOrVariantDate(IPortableDeviceValues values, PROPERTYKEY key)
    {
        PROPVARIANT pv = default;
        try
        {
            if (values.GetValue(ref key, out pv) != 0)
            {
                return null;
            }

            const ushort vtDate = 7;
            const ushort vtLpwstr = 31;
            const ushort vtFileTime = 64;
            if (pv.vt == vtDate)
            {
                return new DateTimeOffset(DateTime.FromOADate(pv.doubleVal).ToUniversalTime(), TimeSpan.Zero);
            }
            if (pv.vt == vtFileTime)
            {
                return new DateTimeOffset(DateTime.FromFileTimeUtc(pv.longVal), TimeSpan.Zero);
            }
            if (pv.vt == vtLpwstr && pv.ptrVal != IntPtr.Zero)
            {
                var raw = Marshal.PtrToStringUni(pv.ptrVal);
                return TryParseWpdDateString(raw);
            }
            return null;
        }
        catch
        {
            return null;
        }
        finally
        {
            WpdNativeMethods.PropVariantClear(ref pv);
        }
    }

    private static DateTimeOffset? TryParseWpdDateString(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var clean = raw.Trim();
        string[] formats =
        [
            "yyyy/MM/dd:HH:mm:ss.fff",
            "yyyy/MM/dd:HH:mm:ss",
            "yyyyMMddTHHmmss",
            "yyyyMMddTHHmmss.fff",
            "yyyy-MM-ddTHH:mm:ss",
            "yyyy-MM-dd HH:mm:ss"
        ];

        if (DateTimeOffset.TryParseExact(clean, formats, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var exact))
        {
            return exact.ToUniversalTime();
        }

        if (DateTimeOffset.TryParse(clean, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var parsed))
        {
            return parsed.ToUniversalTime();
        }

        return null;
    }

    private static void CloseAndReleaseDevice(IPortableDevice? device)
    {
        if (device is null) return;
        try { device.Close(); } catch { /* ignore */ }
        ReleaseCom(device);
    }

    private static void ReleaseCom(object? comObj)
    {
        if (comObj is not null && Marshal.IsComObject(comObj))
        {
            try { Marshal.ReleaseComObject(comObj); } catch { /* ignore */ }
        }
    }
}
