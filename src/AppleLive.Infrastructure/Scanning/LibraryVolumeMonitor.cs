using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using AppleLive.Core.Abstractions;
using AppleLive.Core.Domain;
using AppleLive.Core.Models;
using AppleLive.Infrastructure.Persistence;

namespace AppleLive.Infrastructure.Scanning;

public sealed class LibraryVolumeMonitor : ILibraryVolumeMonitor
{
    private sealed record LibraryMarkerFile(int FormatVersion, Guid LibraryUuid, DateTimeOffset CreatedAtUtc);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public async Task<VolumeStatusInfo> InspectAsync(
        LibraryRecord library,
        CancellationToken cancellationToken = default)
    {
        return await Task.Run(() => InspectSync(library), cancellationToken).ConfigureAwait(false);
    }

    public async Task<Guid?> TryReadVolumeMarkerUuidAsync(
        string rootPath,
        CancellationToken cancellationToken = default)
    {
        var markerPath = GetMarkerFilePath(rootPath);
        if (!File.Exists(markerPath))
        {
            return null;
        }

        try
        {
            await using var stream = new FileStream(markerPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var marker = await JsonSerializer.DeserializeAsync<LibraryMarkerFile>(stream, JsonOptions, cancellationToken)
                .ConfigureAwait(false);
            return marker?.LibraryUuid;
        }
        catch
        {
            return null;
        }
    }

    public async Task<Guid> EnsureVolumeMarkerAsync(
        string rootPath,
        Guid? preferredUuid = null,
        CancellationToken cancellationToken = default)
    {
        var existing = await TryReadVolumeMarkerUuidAsync(rootPath, cancellationToken).ConfigureAwait(false);
        if (existing is { } uuid && uuid != Guid.Empty)
        {
            return uuid;
        }

        var markerUuid = preferredUuid is { } pref && pref != Guid.Empty ? pref : Guid.NewGuid();
        var markerPath = GetMarkerFilePath(rootPath);
        Directory.CreateDirectory(Path.GetDirectoryName(markerPath)!);

        var marker = new LibraryMarkerFile(1, markerUuid, DateTimeOffset.UtcNow);
        await AtomicJsonSettingsStore.WriteJsonAtomicallyAsync(markerPath, marker, cancellationToken).ConfigureAwait(false);
        return markerUuid;
    }

    private VolumeStatusInfo InspectSync(LibraryRecord library)
    {
        if (string.IsNullOrWhiteSpace(library.RootPath) || !Directory.Exists(library.RootPath))
        {
            return new VolumeStatusInfo(
                LibraryOnlineState.Offline,
                false,
                null,
                null,
                null,
                null,
                $"目录离线或不可访问：{library.RootPath}");
        }

        string? fsFormat = null;
        long? freeBytes = null;
        long? singleFileLimit = null;

        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(library.RootPath));
            if (!string.IsNullOrWhiteSpace(root) && !root.StartsWith(@"\\", StringComparison.Ordinal))
            {
                var drive = new DriveInfo(root);
                if (!drive.IsReady)
                {
                    return new VolumeStatusInfo(
                        LibraryOnlineState.Offline,
                        false,
                        null,
                        null,
                        null,
                        null,
                        $"磁盘未就绪：{root}");
                }

                fsFormat = drive.DriveFormat;
                freeBytes = drive.AvailableFreeSpace;
                if (string.Equals(fsFormat, "FAT32", StringComparison.OrdinalIgnoreCase))
                {
                    singleFileLimit = 4L * 1024 * 1024 * 1024 - 1;
                }
            }
        }
        catch
        {
            // UNC or virtual folder; continue with directory writability probe
        }

        var isWritable = ProbeDirectoryWritableWithoutMutating(library.RootPath);
        Guid? markerUuid = null;
        var markerPath = GetMarkerFilePath(library.RootPath);
        if (File.Exists(markerPath))
        {
            try
            {
                var json = File.ReadAllText(markerPath);
                var marker = JsonSerializer.Deserialize<LibraryMarkerFile>(json, JsonOptions);
                markerUuid = marker?.LibraryUuid;
            }
            catch
            {
                // Ignore corrupt marker
            }
        }

        var state = isWritable ? LibraryOnlineState.Online : LibraryOnlineState.ReadOnly;
        var message = isWritable
            ? (singleFileLimit.HasValue ? $"在线（{fsFormat}，单文件上限 4 GiB）" : $"在线（{fsFormat ?? "本地目录"}）")
            : "只读模式：当前目录不可写入，可浏览已有媒体但无法执行导入";

        return new VolumeStatusInfo(
            state,
            isWritable,
            fsFormat,
            freeBytes,
            singleFileLimit,
            markerUuid,
            message);
    }

    private static bool ProbeDirectoryWritableWithoutMutating(string directoryPath)
    {
        try
        {
            var dirInfo = new DirectoryInfo(directoryPath);
            if (dirInfo.Attributes.HasFlag(FileAttributes.ReadOnly))
            {
                // Note: Windows folders often carry ReadOnly attribute for shell customization; check ACLs before deciding
            }

            var security = dirInfo.GetAccessControl();
            var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier));
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);

            var allowWrite = false;
            var denyWrite = false;

            foreach (FileSystemAccessRule rule in rules)
            {
                if (rule.IdentityReference is not SecurityIdentifier sid) continue;
                var matches = identity.User?.Equals(sid) == true || principal.IsInRole(sid);
                if (!matches) continue;

                var touchesWrite = (rule.FileSystemRights & FileSystemRights.WriteData) == FileSystemRights.WriteData ||
                                   (rule.FileSystemRights & FileSystemRights.CreateFiles) == FileSystemRights.CreateFiles ||
                                   (rule.FileSystemRights & FileSystemRights.FullControl) == FileSystemRights.FullControl;
                if (!touchesWrite) continue;

                if (rule.AccessControlType == AccessControlType.Deny)
                {
                    denyWrite = true;
                }
                else if (rule.AccessControlType == AccessControlType.Allow)
                {
                    allowWrite = true;
                }
            }

            return allowWrite && !denyWrite;
        }
        catch
        {
            // Fallback for filesystems without ACL support (e.g. exFAT/FAT32)
            try
            {
                var root = Path.GetPathRoot(Path.GetFullPath(directoryPath));
                if (!string.IsNullOrWhiteSpace(root) && !root.StartsWith(@"\\", StringComparison.Ordinal))
                {
                    var drive = new DriveInfo(root);
                    return drive.IsReady && drive.DriveType != DriveType.CDRom;
                }
            }
            catch
            {
                // Ignore
            }

            return true;
        }
    }

    public static string GetMarkerFilePath(string rootPath) =>
        Path.Combine(rootPath, ImportTargetPathPlanner.ManagedMetadataFolder, "library.json");
}
