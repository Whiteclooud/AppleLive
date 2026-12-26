using System.Globalization;
using System.IO;
using System.Text.Json;
using AppleLive.Core.Abstractions;
using AppleLive.Core.Domain;
using AppleLive.Core.Models;
using Microsoft.Data.Sqlite;

namespace AppleLive.Infrastructure.Persistence;

public sealed class SqliteLibraryStore : ILibraryStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly AppDataPaths _paths;
    private readonly ILibraryVolumeMonitor _volumeMonitor;
    private readonly IClock _clock;
    private readonly SemaphoreSlim _writeGate = new(1, 1);

    public SqliteLibraryStore(
        AppDataPaths paths,
        ILibraryVolumeMonitor volumeMonitor,
        IClock clock)
    {
        _paths = paths;
        _volumeMonitor = volumeMonitor;
        _clock = clock;
    }

    public async Task<IReadOnlyList<LibraryRecord>> ListLibrariesAsync(CancellationToken cancellationToken = default)
    {
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await LoadRegistryUnsafeAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<LibraryRecord> RegisterOrOpenLibraryAsync(
        string rootPath,
        Guid? markerUuid,
        CancellationToken cancellationToken = default)
    {
        var normalizedRoot = NormalizeRootPath(rootPath);
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var libraries = (await LoadRegistryUnsafeAsync(cancellationToken).ConfigureAwait(false)).ToList();
            var now = _clock.UtcNow;

            LibraryRecord? existing = null;
            if (markerUuid is { } uuid && uuid != Guid.Empty)
            {
                existing = libraries.FirstOrDefault(l => l.VolumeMarkerUuid == uuid);
            }

            existing ??= libraries.FirstOrDefault(l =>
                string.Equals(NormalizeRootPath(l.RootPath), normalizedRoot, StringComparison.OrdinalIgnoreCase));

            LibraryRecord result;
            if (existing is not null)
            {
                result = existing with
                {
                    RootPath = normalizedRoot,
                    DisplayName = GetDisplayName(normalizedRoot),
                    VolumeMarkerUuid = markerUuid ?? existing.VolumeMarkerUuid,
                    LastOpenedAtUtc = now
                };
                var idx = libraries.FindIndex(l => l.Id == existing.Id);
                libraries[idx] = result;
            }
            else
            {
                result = new LibraryRecord(
                    LibraryId.New(),
                    GetDisplayName(normalizedRoot),
                    normalizedRoot,
                    markerUuid,
                    SchemaMigrator.CurrentSchemaVersion,
                    now,
                    now,
                    null);
                libraries.Add(result);
            }

            await SaveRegistryUnsafeAsync(libraries, cancellationToken).ConfigureAwait(false);

            var dbPath = _paths.GetCatalogDbPath(result.Id);
            SchemaMigrator.EnsureMigrated(dbPath);
            await UpsertLibraryRowAsync(dbPath, result, cancellationToken).ConfigureAwait(false);

            return result;
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task UpdateLibraryRootPathAsync(
        LibraryId libraryId,
        string newRootPath,
        CancellationToken cancellationToken = default)
    {
        var normalized = NormalizeRootPath(newRootPath);
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var libraries = (await LoadRegistryUnsafeAsync(cancellationToken).ConfigureAwait(false)).ToList();
            var idx = libraries.FindIndex(l => l.Id == libraryId);
            if (idx < 0) return;

            var updated = libraries[idx] with
            {
                RootPath = normalized,
                DisplayName = GetDisplayName(normalized),
                LastOpenedAtUtc = _clock.UtcNow
            };
            libraries[idx] = updated;
            await SaveRegistryUnsafeAsync(libraries, cancellationToken).ConfigureAwait(false);

            var dbPath = _paths.GetCatalogDbPath(libraryId);
            SchemaMigrator.EnsureMigrated(dbPath);
            await UpsertLibraryRowAsync(dbPath, updated, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task MarkLibraryScannedAsync(
        LibraryId libraryId,
        DateTimeOffset scannedAtUtc,
        CancellationToken cancellationToken = default)
    {
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var libraries = (await LoadRegistryUnsafeAsync(cancellationToken).ConfigureAwait(false)).ToList();
            var idx = libraries.FindIndex(l => l.Id == libraryId);
            if (idx < 0) return;

            var updated = libraries[idx] with { LastScannedAtUtc = scannedAtUtc };
            libraries[idx] = updated;
            await SaveRegistryUnsafeAsync(libraries, cancellationToken).ConfigureAwait(false);

            var dbPath = _paths.GetCatalogDbPath(libraryId);
            SchemaMigrator.EnsureMigrated(dbPath);
            await UpsertLibraryRowAsync(dbPath, updated, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<LibraryStatus> GetStatusAsync(LibraryId libraryId, CancellationToken cancellationToken = default)
    {
        var libraries = await ListLibrariesAsync(cancellationToken).ConfigureAwait(false);
        var library = libraries.FirstOrDefault(l => l.Id == libraryId)
            ?? throw new KeyNotFoundException($"未找到图库 {libraryId}");

        var vol = await _volumeMonitor.InspectAsync(library, cancellationToken).ConfigureAwait(false);
        var dbPath = _paths.GetCatalogDbPath(libraryId);
        var count = 0;

        if (File.Exists(dbPath))
        {
            await using var conn = OpenConfiguredConnection(dbPath);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(1) FROM Assets WHERE LibraryId = $libId;";
            cmd.Parameters.AddWithValue("$libId", libraryId.ToString());
            count = Convert.ToInt32(await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
        }

        return new LibraryStatus(
            library,
            vol.OnlineState,
            vol.IsWritable,
            vol.FileSystemFormat,
            vol.AvailableFreeBytes,
            vol.SingleFileLimitBytes,
            count,
            vol.DiagnosticMessage);
    }

    public async Task UpsertScannedAssetsAsync(
        LibraryId libraryId,
        IReadOnlyList<(AssetRecord Asset, IReadOnlyList<AssetFileRecord> Files)> entries,
        CancellationToken cancellationToken = default)
    {
        if (entries.Count == 0) return;

        var dbPath = _paths.GetCatalogDbPath(libraryId);
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            SchemaMigrator.EnsureMigrated(dbPath);
            await using var conn = OpenConfiguredConnection(dbPath);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            foreach (var (asset, files) in entries)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // Remove any previous Asset rows owning the same relative paths (e.g., when Still+MOV newly pair into LivePhoto)
                foreach (var file in files)
                {
                    await using var findOldCmd = conn.CreateCommand();
                    findOldCmd.Transaction = tx;
                    findOldCmd.CommandText = "SELECT AssetId FROM AssetFiles WHERE LibraryId = $lib AND RelativePath = $rel;";
                    findOldCmd.Parameters.AddWithValue("$lib", libraryId.ToString());
                    findOldCmd.Parameters.AddWithValue("$rel", file.RelativePath);
                    var oldAssetId = await findOldCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
                    if (oldAssetId is not null && !string.Equals(oldAssetId, asset.Id.ToString(), StringComparison.Ordinal))
                    {
                        await using var delOldCmd = conn.CreateCommand();
                        delOldCmd.Transaction = tx;
                        delOldCmd.CommandText = "DELETE FROM Assets WHERE Id = $oldId;";
                        delOldCmd.Parameters.AddWithValue("$oldId", oldAssetId);
                        await delOldCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                    }
                }

                await UpsertAssetAndFilesTxAsync(conn, tx, asset, files, cancellationToken).ConfigureAwait(false);
            }

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task RemoveMissingPathsNotInSetAsync(
        LibraryId libraryId,
        IReadOnlySet<string> seenRelativePaths,
        CancellationToken cancellationToken = default)
    {
        var dbPath = _paths.GetCatalogDbPath(libraryId);
        if (!File.Exists(dbPath)) return;

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var conn = OpenConfiguredConnection(dbPath);
            var staleAssetIds = new HashSet<string>(StringComparer.Ordinal);

            await using (var selectCmd = conn.CreateCommand())
            {
                selectCmd.CommandText = "SELECT AssetId, RelativePath FROM AssetFiles WHERE LibraryId = $lib;";
                selectCmd.Parameters.AddWithValue("$lib", libraryId.ToString());
                await using var reader = await selectCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    var assetId = reader.GetString(0);
                    var relPath = reader.GetString(1);
                    if (!seenRelativePaths.Contains(relPath))
                    {
                        staleAssetIds.Add(assetId);
                    }
                }
            }

            if (staleAssetIds.Count == 0) return;

            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            foreach (var assetId in staleAssetIds)
            {
                await using var delCmd = conn.CreateCommand();
                delCmd.Transaction = tx;
                delCmd.CommandText = "DELETE FROM Assets WHERE Id = $id AND LibraryId = $lib;";
                delCmd.Parameters.AddWithValue("$id", assetId);
                delCmd.Parameters.AddWithValue("$lib", libraryId.ToString());
                await delCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task ClearLibraryIndexAsync(LibraryId libraryId, CancellationToken cancellationToken = default)
    {
        var dbPath = _paths.GetCatalogDbPath(libraryId);
        if (!File.Exists(dbPath)) return;

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var conn = OpenConfiguredConnection(dbPath);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                DELETE FROM AssetFiles WHERE LibraryId = $lib;
                DELETE FROM Assets WHERE LibraryId = $lib;
                DELETE FROM ScanCheckpoints WHERE LibraryId = $lib;
                """;
            cmd.Parameters.AddWithValue("$lib", libraryId.ToString());
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<AssetPageResult> QueryAsync(AssetQuery query, CancellationToken cancellationToken = default)
    {
        var dbPath = _paths.GetCatalogDbPath(query.LibraryId);
        if (!File.Exists(dbPath))
        {
            return new AssetPageResult(Array.Empty<AssetSummary>(), false, null, null);
        }

        await using var conn = OpenConfiguredConnection(dbPath);
        await using var cmd = conn.CreateCommand();

        var clauses = new List<string> { "LibraryId = $libId" };
        cmd.Parameters.AddWithValue("$libId", query.LibraryId.ToString());

        switch (query.KindFilter)
        {
            case MediaKindFilter.LivePhoto:
                clauses.Add("Kind = $kind");
                cmd.Parameters.AddWithValue("$kind", (int)AssetKind.LivePhoto);
                break;
            case MediaKindFilter.Video:
                clauses.Add("Kind = $kind");
                cmd.Parameters.AddWithValue("$kind", (int)AssetKind.Video);
                break;
            case MediaKindFilter.Still:
                clauses.Add("Kind = $kind");
                cmd.Parameters.AddWithValue("$kind", (int)AssetKind.Still);
                break;
            case MediaKindFilter.Unpaired:
                clauses.Add("Kind = $kind");
                cmd.Parameters.AddWithValue("$kind", (int)AssetKind.Unpaired);
                break;
        }

        if (query.FolderRelativePath is not null)
        {
            clauses.Add("FolderRelativePath = $folder");
            cmd.Parameters.AddWithValue("$folder", query.FolderRelativePath);
        }

        if (query.DateFromUtc is { } fromUtc)
        {
            clauses.Add("CaptureSortTimeUtcTicks >= $fromTicks");
            cmd.Parameters.AddWithValue("$fromTicks", fromUtc.ToUniversalTime().UtcTicks);
        }

        if (query.DateToUtc is { } toUtc)
        {
            clauses.Add("CaptureSortTimeUtcTicks <= $toTicks");
            cmd.Parameters.AddWithValue("$toTicks", toUtc.ToUniversalTime().UtcTicks);
        }

        if (query.CursorCaptureSortTimeUtc is { } cursorTime && query.CursorAssetId is { } cursorId)
        {
            clauses.Add("(CaptureSortTimeUtcTicks < $curTicks OR (CaptureSortTimeUtcTicks = $curTicks AND Id < $curId))");
            cmd.Parameters.AddWithValue("$curTicks", cursorTime.ToUniversalTime().UtcTicks);
            cmd.Parameters.AddWithValue("$curId", cursorId.ToString());
        }

        var pageSize = Math.Clamp(query.PageSize, 1, 1000);
        cmd.Parameters.AddWithValue("$limit", pageSize + 1);

        cmd.CommandText = $"""
            SELECT
                Id, Kind, PairingConfidence, CaptureSortTimeUtcTicks, CaptureOffsetMinutes,
                CaptureTimeSource, Width, Height, DurationSeconds, FolderRelativePath,
                PrimaryFileName, PrimaryRelativePath, PairedVideoRelativePath,
                PrimaryFileSizeBytes, PrimaryModifiedUtcTicks, DecodeStatus
            FROM Assets
            WHERE {string.Join(" AND ", clauses)}
            ORDER BY CaptureSortTimeUtcTicks DESC, Id DESC
            LIMIT $limit;
            """;

        var items = new List<AssetSummary>(pageSize + 1);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            items.Add(new AssetSummary(
                new AssetId(Guid.Parse(reader.GetString(0))),
                (AssetKind)reader.GetInt32(1),
                (PairingConfidence)reader.GetInt32(2),
                new DateTimeOffset(reader.GetInt64(3), TimeSpan.Zero),
                reader.IsDBNull(4) ? null : reader.GetInt32(4),
                (CaptureTimeSource)reader.GetInt32(5),
                reader.IsDBNull(6) ? null : reader.GetInt32(6),
                reader.IsDBNull(7) ? null : reader.GetInt32(7),
                reader.IsDBNull(8) ? null : reader.GetDouble(8),
                reader.GetString(9),
                reader.GetString(10),
                reader.GetString(11),
                reader.IsDBNull(12) ? null : reader.GetString(12),
                reader.GetInt64(13),
                new DateTimeOffset(reader.GetInt64(14), TimeSpan.Zero),
                (DecodeFailureKind)reader.GetInt32(15)));
        }

        var hasMore = items.Count > pageSize;
        if (hasMore)
        {
            items.RemoveAt(items.Count - 1);
        }

        var last = items.Count > 0 ? items[^1] : null;
        return new AssetPageResult(
            items,
            hasMore,
            last?.CaptureSortTimeUtc,
            last?.Id);
    }

    public async Task<AssetDetail?> GetAssetDetailAsync(
        LibraryId libraryId,
        AssetId assetId,
        CancellationToken cancellationToken = default)
    {
        var dbPath = _paths.GetCatalogDbPath(libraryId);
        if (!File.Exists(dbPath)) return null;

        var libraries = await ListLibrariesAsync(cancellationToken).ConfigureAwait(false);
        var library = libraries.FirstOrDefault(l => l.Id == libraryId);
        if (library is null) return null;

        var vol = await _volumeMonitor.InspectAsync(library, cancellationToken).ConfigureAwait(false);

        await using var conn = OpenConfiguredConnection(dbPath);
        AssetRecord? asset = null;
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT Id, LibraryId, Kind, PairingConfidence, CaptureSortTimeUtcTicks,
                       CaptureOffsetMinutes, CaptureTimeSource, Width, Height, DurationSeconds,
                       FolderRelativePath, PrimaryFileName, IndexedAtUtc
                FROM Assets
                WHERE LibraryId = $lib AND Id = $id;
                """;
            cmd.Parameters.AddWithValue("$lib", libraryId.ToString());
            cmd.Parameters.AddWithValue("$id", assetId.ToString());
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                asset = new AssetRecord(
                    new AssetId(Guid.Parse(reader.GetString(0))),
                    new LibraryId(Guid.Parse(reader.GetString(1))),
                    (AssetKind)reader.GetInt32(2),
                    (PairingConfidence)reader.GetInt32(3),
                    new DateTimeOffset(reader.GetInt64(4), TimeSpan.Zero),
                    reader.IsDBNull(5) ? null : reader.GetInt32(5),
                    (CaptureTimeSource)reader.GetInt32(6),
                    reader.IsDBNull(7) ? null : reader.GetInt32(7),
                    reader.IsDBNull(8) ? null : reader.GetInt32(8),
                    reader.IsDBNull(9) ? null : reader.GetDouble(9),
                    reader.GetString(10),
                    reader.GetString(11),
                    DateTimeOffset.Parse(reader.GetString(12), CultureInfo.InvariantCulture));
            }
        }

        if (asset is null) return null;

        var files = new List<AssetFileRecord>();
        await using (var fileCmd = conn.CreateCommand())
        {
            fileCmd.CommandText = """
                SELECT Id, AssetId, LibraryId, Role, RelativePath, FileName, SizeBytes,
                       ModifiedUtcTicks, FileIdentity, ContentSha256, AppleContentIdentifier,
                       MimeOrFormat, IsImportedByApp, DecodeStatus
                FROM AssetFiles
                WHERE AssetId = $assetId
                ORDER BY Role ASC, FileName ASC;
                """;
            fileCmd.Parameters.AddWithValue("$assetId", assetId.ToString());
            await using var reader = await fileCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                files.Add(new AssetFileRecord(
                    new AssetFileId(Guid.Parse(reader.GetString(0))),
                    new AssetId(Guid.Parse(reader.GetString(1))),
                    new LibraryId(Guid.Parse(reader.GetString(2))),
                    (FileRole)reader.GetInt32(3),
                    reader.GetString(4),
                    reader.GetString(5),
                    reader.GetInt64(6),
                    new DateTimeOffset(reader.GetInt64(7), TimeSpan.Zero),
                    reader.IsDBNull(8) ? null : reader.GetString(8),
                    reader.IsDBNull(9) ? null : reader.GetString(9),
                    reader.IsDBNull(10) ? null : reader.GetString(10),
                    reader.IsDBNull(11) ? null : reader.GetString(11),
                    reader.GetInt32(12) != 0,
                    (DecodeFailureKind)reader.GetInt32(13)));
            }
        }

        return new AssetDetail(asset, files, vol.OnlineState != LibraryOnlineState.Offline, library.RootPath);
    }

    public async Task<IReadOnlyList<FolderNode>> GetFolderTreeAsync(
        LibraryId libraryId,
        CancellationToken cancellationToken = default)
    {
        var dbPath = _paths.GetCatalogDbPath(libraryId);
        if (!File.Exists(dbPath)) return Array.Empty<FolderNode>();

        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        await using (var conn = OpenConfiguredConnection(dbPath))
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT FolderRelativePath, COUNT(1)
                FROM Assets
                WHERE LibraryId = $lib
                GROUP BY FolderRelativePath
                ORDER BY FolderRelativePath ASC;
                """;
            cmd.Parameters.AddWithValue("$lib", libraryId.ToString());
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                counts[reader.GetString(0)] = reader.GetInt32(1);
            }
        }

        return BuildFolderHierarchy(counts);
    }

    public async Task<IReadOnlyList<KnownSourceIndexEntry>> GetKnownSourcesAsync(
        LibraryId libraryId,
        DeviceId deviceId,
        CancellationToken cancellationToken = default)
    {
        var dbPath = _paths.GetCatalogDbPath(libraryId);
        if (!File.Exists(dbPath)) return Array.Empty<KnownSourceIndexEntry>();

        var list = new List<KnownSourceIndexEntry>();
        await using var conn = OpenConfiguredConnection(dbPath);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT s.SourceKey, s.SizeBytes, f.ContentSha256, s.AssetId
            FROM SourceItems s
            LEFT JOIN AssetFiles f ON f.Id = s.AssetFileId
            WHERE s.LibraryId = $lib AND s.DeviceId = $dev;
            """;
        cmd.Parameters.AddWithValue("$lib", libraryId.ToString());
        cmd.Parameters.AddWithValue("$dev", deviceId.Value);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(new KnownSourceIndexEntry(
                reader.GetString(0),
                reader.GetInt64(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                new AssetId(Guid.Parse(reader.GetString(3)))));
        }

        return list;
    }

    public async Task<IReadOnlyList<KnownLibraryFileEntry>> GetKnownFilesAsync(
        LibraryId libraryId,
        CancellationToken cancellationToken = default)
    {
        var dbPath = _paths.GetCatalogDbPath(libraryId);
        if (!File.Exists(dbPath)) return Array.Empty<KnownLibraryFileEntry>();

        var list = new List<KnownLibraryFileEntry>();
        await using var conn = OpenConfiguredConnection(dbPath);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT Id, AssetId, RelativePath, FileName, SizeBytes, ContentSha256
            FROM AssetFiles
            WHERE LibraryId = $lib;
            """;
        cmd.Parameters.AddWithValue("$lib", libraryId.ToString());

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(new KnownLibraryFileEntry(
                new AssetFileId(Guid.Parse(reader.GetString(0))),
                new AssetId(Guid.Parse(reader.GetString(1))),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetInt64(4),
                reader.IsDBNull(5) ? null : reader.GetString(5)));
        }

        return list;
    }

    public async Task UpdateAssetFileSha256Async(
        LibraryId libraryId,
        AssetFileId fileId,
        string sha256,
        CancellationToken cancellationToken = default)
    {
        var dbPath = _paths.GetCatalogDbPath(libraryId);
        if (!File.Exists(dbPath)) return;

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var conn = OpenConfiguredConnection(dbPath);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE AssetFiles SET ContentSha256 = $sha WHERE LibraryId = $lib AND Id = $id;";
            cmd.Parameters.AddWithValue("$sha", sha256);
            cmd.Parameters.AddWithValue("$lib", libraryId.ToString());
            cmd.Parameters.AddWithValue("$id", fileId.ToString());
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task RecordImportJobStartAsync(
        ImportJobRecord job,
        IReadOnlyList<ImportItemRecord> items,
        CancellationToken cancellationToken = default)
    {
        var dbPath = _paths.GetCatalogDbPath(job.LibraryId);
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            SchemaMigrator.EnsureMigrated(dbPath);
            await using var conn = OpenConfiguredConnection(dbPath);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            await using (var devCmd = conn.CreateCommand())
            {
                devCmd.Transaction = tx;
                devCmd.CommandText = """
                    INSERT INTO Devices (Id, FriendlyName, FirstDiscoveredAtUtc, LastSeenAtUtc, ProviderName)
                    VALUES ($id, $name, $now, $now, 'IPhoneMediaSource')
                    ON CONFLICT(Id) DO UPDATE SET
                        FriendlyName = excluded.FriendlyName,
                        LastSeenAtUtc = excluded.LastSeenAtUtc;
                    """;
                devCmd.Parameters.AddWithValue("$id", job.DeviceId.Value);
                devCmd.Parameters.AddWithValue("$name", job.DeviceName);
                devCmd.Parameters.AddWithValue("$now", job.StartedAtUtc.ToString("O"));
                await devCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await UpsertImportJobTxAsync(conn, tx, job, cancellationToken).ConfigureAwait(false);
            foreach (var item in items)
            {
                await UpsertImportItemTxAsync(conn, tx, item, cancellationToken).ConfigureAwait(false);
            }

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task UpsertImportItemsAsync(
        LibraryId libraryId,
        IReadOnlyList<ImportItemRecord> items,
        CancellationToken cancellationToken = default)
    {
        if (items.Count == 0) return;

        var dbPath = _paths.GetCatalogDbPath(libraryId);
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            SchemaMigrator.EnsureMigrated(dbPath);
            await using var conn = OpenConfiguredConnection(dbPath);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            foreach (var item in items)
            {
                await UpsertImportItemTxAsync(conn, tx, item, cancellationToken).ConfigureAwait(false);
            }

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task RecordVerifiedSourceLinkAsync(
        LibraryId libraryId,
        DeviceId deviceId,
        string sourceKey,
        AssetFileId assetFileId,
        AssetId assetId,
        string fileName,
        long sizeBytes,
        DateTimeOffset? modifiedUtc,
        CancellationToken cancellationToken = default)
    {
        var dbPath = _paths.GetCatalogDbPath(libraryId);
        if (!File.Exists(dbPath)) return;

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            SchemaMigrator.EnsureMigrated(dbPath);
            await using var conn = OpenConfiguredConnection(dbPath);
            await using var srcCmd = conn.CreateCommand();
            srcCmd.CommandText = """
                INSERT INTO SourceItems (Id, LibraryId, DeviceId, SourceKey, AssetFileId, AssetId, FileName, SizeBytes, ModifiedUtcTicks, RecordedAtUtc)
                VALUES ($id, $lib, $dev, $key, $afId, $aId, $name, $size, $modTicks, $now)
                ON CONFLICT(LibraryId, DeviceId, SourceKey) DO UPDATE SET
                    AssetFileId = excluded.AssetFileId,
                    AssetId = excluded.AssetId,
                    SizeBytes = excluded.SizeBytes,
                    ModifiedUtcTicks = excluded.ModifiedUtcTicks,
                    RecordedAtUtc = excluded.RecordedAtUtc;
                """;
            srcCmd.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("D"));
            srcCmd.Parameters.AddWithValue("$lib", libraryId.ToString());
            srcCmd.Parameters.AddWithValue("$dev", deviceId.Value);
            srcCmd.Parameters.AddWithValue("$key", sourceKey);
            srcCmd.Parameters.AddWithValue("$afId", assetFileId.ToString());
            srcCmd.Parameters.AddWithValue("$aId", assetId.ToString());
            srcCmd.Parameters.AddWithValue("$name", fileName);
            srcCmd.Parameters.AddWithValue("$size", sizeBytes);
            srcCmd.Parameters.AddWithValue("$modTicks", modifiedUtc.HasValue ? modifiedUtc.Value.ToUniversalTime().UtcTicks : DBNull.Value);
            srcCmd.Parameters.AddWithValue("$now", _clock.UtcNow.ToString("O"));
            await srcCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task UpdateImportItemAsync(ImportItemRecord item, CancellationToken cancellationToken = default)
    {
        // Locate DB owning this job across registered libraries
        var libraries = await ListLibrariesAsync(cancellationToken).ConfigureAwait(false);
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            foreach (var lib in libraries)
            {
                var dbPath = _paths.GetCatalogDbPath(lib.Id);
                if (!File.Exists(dbPath)) continue;

                await using var conn = OpenConfiguredConnection(dbPath);
                await using var checkCmd = conn.CreateCommand();
                checkCmd.CommandText = "SELECT COUNT(1) FROM ImportJobs WHERE Id = $jobId;";
                checkCmd.Parameters.AddWithValue("$jobId", item.JobId.ToString());
                if (Convert.ToInt32(await checkCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) == 0)
                {
                    continue;
                }

                await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
                await UpsertImportItemTxAsync(conn, tx, item, cancellationToken).ConfigureAwait(false);
                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
                return;
            }
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task CompleteImportJobAsync(ImportJobRecord job, CancellationToken cancellationToken = default)
    {
        var dbPath = _paths.GetCatalogDbPath(job.LibraryId);
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            SchemaMigrator.EnsureMigrated(dbPath);
            await using var conn = OpenConfiguredConnection(dbPath);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await UpsertImportJobTxAsync(conn, tx, job, cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task RegisterImportedGroupAsync(
        LibraryId libraryId,
        DeviceId deviceId,
        AssetRecord asset,
        IReadOnlyList<AssetFileRecord> files,
        IReadOnlyList<(string SourceKey, AssetFileId AssetFileId, string FileName, long SizeBytes, DateTimeOffset? ModifiedUtc)> sourceLinks,
        IReadOnlyList<ImportItemRecord> updatedItems,
        CancellationToken cancellationToken = default)
    {
        var dbPath = _paths.GetCatalogDbPath(libraryId);
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            SchemaMigrator.EnsureMigrated(dbPath);
            await using var conn = OpenConfiguredConnection(dbPath);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            await UpsertAssetAndFilesTxAsync(conn, tx, asset, files, cancellationToken).ConfigureAwait(false);

            foreach (var link in sourceLinks)
            {
                await using var srcCmd = conn.CreateCommand();
                srcCmd.Transaction = tx;
                srcCmd.CommandText = """
                    INSERT INTO SourceItems (Id, LibraryId, DeviceId, SourceKey, AssetFileId, AssetId, FileName, SizeBytes, ModifiedUtcTicks, RecordedAtUtc)
                    VALUES ($id, $lib, $dev, $key, $afId, $aId, $name, $size, $modTicks, $now)
                    ON CONFLICT(LibraryId, DeviceId, SourceKey) DO UPDATE SET
                        AssetFileId = excluded.AssetFileId,
                        AssetId = excluded.AssetId,
                        SizeBytes = excluded.SizeBytes,
                        ModifiedUtcTicks = excluded.ModifiedUtcTicks,
                        RecordedAtUtc = excluded.RecordedAtUtc;
                    """;
                srcCmd.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("D"));
                srcCmd.Parameters.AddWithValue("$lib", libraryId.ToString());
                srcCmd.Parameters.AddWithValue("$dev", deviceId.Value);
                srcCmd.Parameters.AddWithValue("$key", link.SourceKey);
                srcCmd.Parameters.AddWithValue("$afId", link.AssetFileId.ToString());
                srcCmd.Parameters.AddWithValue("$aId", asset.Id.ToString());
                srcCmd.Parameters.AddWithValue("$name", link.FileName);
                srcCmd.Parameters.AddWithValue("$size", link.SizeBytes);
                srcCmd.Parameters.AddWithValue("$modTicks", link.ModifiedUtc.HasValue ? link.ModifiedUtc.Value.ToUniversalTime().UtcTicks : DBNull.Value);
                srcCmd.Parameters.AddWithValue("$now", _clock.UtcNow.ToString("O"));
                await srcCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            foreach (var item in updatedItems)
            {
                await UpsertImportItemTxAsync(conn, tx, item, cancellationToken).ConfigureAwait(false);
            }

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<IReadOnlyList<ImportJobRecord>> ListImportJobsAsync(
        LibraryId libraryId,
        CancellationToken cancellationToken = default)
    {
        var dbPath = _paths.GetCatalogDbPath(libraryId);
        if (!File.Exists(dbPath)) return Array.Empty<ImportJobRecord>();

        var jobs = new List<ImportJobRecord>();
        await using var conn = OpenConfiguredConnection(dbPath);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT Id, LibraryId, DeviceId, DeviceName, StartedAtUtc, CompletedAtUtc,
                   IsCancelled, TotalItems, SucceededItems, SkippedDuplicateItems,
                   AwaitingPartnerItems, FailedItems
            FROM ImportJobs
            WHERE LibraryId = $lib
            ORDER BY StartedAtUtc DESC;
            """;
        cmd.Parameters.AddWithValue("$lib", libraryId.ToString());

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            jobs.Add(new ImportJobRecord(
                new ImportJobId(Guid.Parse(reader.GetString(0))),
                new LibraryId(Guid.Parse(reader.GetString(1))),
                new DeviceId(reader.GetString(2)),
                reader.GetString(3),
                DateTimeOffset.Parse(reader.GetString(4), CultureInfo.InvariantCulture),
                reader.IsDBNull(5) ? null : DateTimeOffset.Parse(reader.GetString(5), CultureInfo.InvariantCulture),
                reader.GetInt32(6) != 0,
                reader.GetInt32(7),
                reader.GetInt32(8),
                reader.GetInt32(9),
                reader.GetInt32(10),
                reader.GetInt32(11)));
        }

        return jobs;
    }

    public async Task<IReadOnlyList<ImportItemRecord>> ListImportItemsAsync(
        ImportJobId jobId,
        CancellationToken cancellationToken = default)
    {
        var libraries = await ListLibrariesAsync(cancellationToken).ConfigureAwait(false);
        foreach (var lib in libraries)
        {
            var dbPath = _paths.GetCatalogDbPath(lib.Id);
            if (!File.Exists(dbPath)) continue;

            await using var conn = OpenConfiguredConnection(dbPath);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT Id, JobId, GroupId, SourceKey, FileName, Role, Status, FailureCategory,
                       TargetRelativePath, StagingRelativePath, ExpectedSizeBytes, CopiedSizeBytes,
                       ComputedSha256, CommittedAssetId, ErrorMessage, UpdatedAtUtc
                FROM ImportItems
                WHERE JobId = $jobId
                ORDER BY UpdatedAtUtc DESC, FileName ASC;
                """;
            cmd.Parameters.AddWithValue("$jobId", jobId.ToString());

            var items = new List<ImportItemRecord>();
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                items.Add(new ImportItemRecord(
                    Guid.Parse(reader.GetString(0)),
                    new ImportJobId(Guid.Parse(reader.GetString(1))),
                    Guid.Parse(reader.GetString(2)),
                    reader.GetString(3),
                    reader.GetString(4),
                    (FileRole)reader.GetInt32(5),
                    (JobItemStatus)reader.GetInt32(6),
                    (FailureCategory)reader.GetInt32(7),
                    reader.IsDBNull(8) ? null : reader.GetString(8),
                    reader.IsDBNull(9) ? null : reader.GetString(9),
                    reader.GetInt64(10),
                    reader.GetInt64(11),
                    reader.IsDBNull(12) ? null : reader.GetString(12),
                    reader.IsDBNull(13) ? null : new AssetId(Guid.Parse(reader.GetString(13))),
                    reader.IsDBNull(14) ? null : reader.GetString(14),
                    DateTimeOffset.Parse(reader.GetString(15), CultureInfo.InvariantCulture)));
            }

            if (items.Count > 0) return items;
        }

        return Array.Empty<ImportItemRecord>();
    }

    public async Task CreateRestoreJobAsync(
        RestoreJobRecord job,
        IReadOnlyList<RestoreItemRecord> items,
        CancellationToken cancellationToken = default)
    {
        var dbPath = _paths.GetCatalogDbPath(job.LibraryId);
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            SchemaMigrator.EnsureMigrated(dbPath);
            await using var conn = OpenConfiguredConnection(dbPath);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await UpsertRestoreJobAndItemsTxAsync(conn, tx, job, items, cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task UpdateRestoreJobAndItemsAsync(
        RestoreJobRecord job,
        IReadOnlyList<RestoreItemRecord> items,
        CancellationToken cancellationToken = default)
    {
        await CreateRestoreJobAsync(job, items, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<RestoreJobRecord>> ListRestoreJobsAsync(
        LibraryId libraryId,
        CancellationToken cancellationToken = default)
    {
        var dbPath = _paths.GetCatalogDbPath(libraryId);
        if (!File.Exists(dbPath)) return Array.Empty<RestoreJobRecord>();

        var jobs = new List<RestoreJobRecord>();
        await using var conn = OpenConfiguredConnection(dbPath);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT Id, LibraryId, BundlePath, CreatedAtUtc, TotalItems,
                   SucceededItems, AwaitingConfirmationItems, NeedsReviewItems, FailedItems
            FROM RestoreJobs
            WHERE LibraryId = $lib
            ORDER BY CreatedAtUtc DESC;
            """;
        cmd.Parameters.AddWithValue("$lib", libraryId.ToString());

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            jobs.Add(ReadRestoreJob(reader));
        }

        return jobs;
    }

    public async Task<IReadOnlyList<RestoreItemRecord>> ListRestoreItemsAsync(
        RestoreJobId jobId,
        CancellationToken cancellationToken = default)
    {
        var libraries = await ListLibrariesAsync(cancellationToken).ConfigureAwait(false);
        foreach (var lib in libraries)
        {
            var dbPath = _paths.GetCatalogDbPath(lib.Id);
            if (!File.Exists(dbPath)) continue;

            await using var conn = OpenConfiguredConnection(dbPath);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT Id, JobId, AssetId, Kind, DisplayName, Status,
                       PhoneAssetLocalIdentifier, ErrorMessage, UpdatedAtUtc
                FROM RestoreItems
                WHERE JobId = $jobId
                ORDER BY DisplayName ASC;
                """;
            cmd.Parameters.AddWithValue("$jobId", jobId.ToString());

            var items = new List<RestoreItemRecord>();
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                items.Add(new RestoreItemRecord(
                    Guid.Parse(reader.GetString(0)),
                    new RestoreJobId(Guid.Parse(reader.GetString(1))),
                    new AssetId(Guid.Parse(reader.GetString(2))),
                    (AssetKind)reader.GetInt32(3),
                    reader.GetString(4),
                    (JobItemStatus)reader.GetInt32(5),
                    reader.IsDBNull(6) ? null : reader.GetString(6),
                    reader.IsDBNull(7) ? null : reader.GetString(7),
                    DateTimeOffset.Parse(reader.GetString(8), CultureInfo.InvariantCulture)));
            }

            if (items.Count > 0) return items;
        }

        return Array.Empty<RestoreItemRecord>();
    }

    public async Task<RestoreJobRecord?> GetRestoreJobByBatchIdAsync(
        Guid batchId,
        CancellationToken cancellationToken = default)
    {
        var libraries = await ListLibrariesAsync(cancellationToken).ConfigureAwait(false);
        var idStr = batchId.ToString("D");
        foreach (var lib in libraries)
        {
            var dbPath = _paths.GetCatalogDbPath(lib.Id);
            if (!File.Exists(dbPath)) continue;

            await using var conn = OpenConfiguredConnection(dbPath);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT Id, LibraryId, BundlePath, CreatedAtUtc, TotalItems,
                       SucceededItems, AwaitingConfirmationItems, NeedsReviewItems, FailedItems
                FROM RestoreJobs
                WHERE Id = $id;
                """;
            cmd.Parameters.AddWithValue("$id", idStr);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return ReadRestoreJob(reader);
            }
        }

        return null;
    }

    private static RestoreJobRecord ReadRestoreJob(SqliteDataReader reader) =>
        new(
            new RestoreJobId(Guid.Parse(reader.GetString(0))),
            new LibraryId(Guid.Parse(reader.GetString(1))),
            reader.GetString(2),
            DateTimeOffset.Parse(reader.GetString(3), CultureInfo.InvariantCulture),
            reader.GetInt32(4),
            reader.GetInt32(5),
            reader.GetInt32(6),
            reader.GetInt32(7),
            reader.GetInt32(8));

    private static SqliteConnection OpenConfiguredConnection(string dbPath)
    {
        var conn = SchemaMigrator.OpenConnection(dbPath);
        SchemaMigrator.ConfigureConnectionPragmas(conn);
        return conn;
    }

    private async Task<IReadOnlyList<LibraryRecord>> LoadRegistryUnsafeAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_paths.LibrariesRegistryPath))
        {
            return Array.Empty<LibraryRecord>();
        }

        await using var stream = new FileStream(
            _paths.LibrariesRegistryPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read);

        var loaded = await JsonSerializer.DeserializeAsync<List<LibraryRecord>>(stream, JsonOptions, cancellationToken)
            .ConfigureAwait(false);

        return loaded ?? [];
    }

    private async Task SaveRegistryUnsafeAsync(List<LibraryRecord> libraries, CancellationToken cancellationToken)
    {
        await AtomicJsonSettingsStore.WriteJsonAtomicallyAsync(_paths.LibrariesRegistryPath, libraries, cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task UpsertLibraryRowAsync(
        string dbPath,
        LibraryRecord library,
        CancellationToken cancellationToken)
    {
        await using var conn = OpenConfiguredConnection(dbPath);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO Libraries (Id, DisplayName, RootPath, VolumeMarkerUuid, IndexSchemaVersion, CreatedAtUtc, LastOpenedAtUtc, LastScannedAtUtc)
            VALUES ($id, $name, $root, $uuid, $ver, $created, $opened, $scanned)
            ON CONFLICT(Id) DO UPDATE SET
                DisplayName = excluded.DisplayName,
                RootPath = excluded.RootPath,
                VolumeMarkerUuid = excluded.VolumeMarkerUuid,
                IndexSchemaVersion = excluded.IndexSchemaVersion,
                LastOpenedAtUtc = excluded.LastOpenedAtUtc,
                LastScannedAtUtc = excluded.LastScannedAtUtc;
            """;
        cmd.Parameters.AddWithValue("$id", library.Id.ToString());
        cmd.Parameters.AddWithValue("$name", library.DisplayName);
        cmd.Parameters.AddWithValue("$root", library.RootPath);
        cmd.Parameters.AddWithValue("$uuid", library.VolumeMarkerUuid.HasValue ? library.VolumeMarkerUuid.Value.ToString("D") : DBNull.Value);
        cmd.Parameters.AddWithValue("$ver", library.IndexSchemaVersion);
        cmd.Parameters.AddWithValue("$created", library.CreatedAtUtc.ToString("O"));
        cmd.Parameters.AddWithValue("$opened", library.LastOpenedAtUtc.ToString("O"));
        cmd.Parameters.AddWithValue("$scanned", library.LastScannedAtUtc.HasValue ? library.LastScannedAtUtc.Value.ToString("O") : DBNull.Value);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task UpsertAssetAndFilesTxAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        AssetRecord asset,
        IReadOnlyList<AssetFileRecord> files,
        CancellationToken cancellationToken)
    {
        var primaryFile = files.FirstOrDefault(f => f.Role == FileRole.Photo)
            ?? files.FirstOrDefault(f => f.Role == FileRole.Video)
            ?? files.First();
        var pairedVideo = files.FirstOrDefault(f => f.Role == FileRole.PairedVideo);
        var worstDecode = files.Select(f => f.DecodeStatus).FirstOrDefault(d => d != DecodeFailureKind.None);

        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO Assets (
                    Id, LibraryId, Kind, PairingConfidence, CaptureSortTimeUtcTicks, CaptureSortTimeUtcIso,
                    CaptureOffsetMinutes, CaptureTimeSource, Width, Height, DurationSeconds,
                    FolderRelativePath, PrimaryFileName, PrimaryRelativePath, PairedVideoRelativePath,
                    PrimaryFileSizeBytes, PrimaryModifiedUtcTicks, DecodeStatus, IndexedAtUtc)
                VALUES (
                    $id, $lib, $kind, $conf, $ticks, $iso,
                    $off, $src, $w, $h, $dur,
                    $folder, $pName, $pRel, $vRel,
                    $pSize, $pMod, $dec, $idxAt)
                ON CONFLICT(Id) DO UPDATE SET
                    Kind = excluded.Kind,
                    PairingConfidence = excluded.PairingConfidence,
                    CaptureSortTimeUtcTicks = excluded.CaptureSortTimeUtcTicks,
                    CaptureSortTimeUtcIso = excluded.CaptureSortTimeUtcIso,
                    CaptureOffsetMinutes = excluded.CaptureOffsetMinutes,
                    CaptureTimeSource = excluded.CaptureTimeSource,
                    Width = excluded.Width,
                    Height = excluded.Height,
                    DurationSeconds = excluded.DurationSeconds,
                    FolderRelativePath = excluded.FolderRelativePath,
                    PrimaryFileName = excluded.PrimaryFileName,
                    PrimaryRelativePath = excluded.PrimaryRelativePath,
                    PairedVideoRelativePath = excluded.PairedVideoRelativePath,
                    PrimaryFileSizeBytes = excluded.PrimaryFileSizeBytes,
                    PrimaryModifiedUtcTicks = excluded.PrimaryModifiedUtcTicks,
                    DecodeStatus = excluded.DecodeStatus,
                    IndexedAtUtc = excluded.IndexedAtUtc;
                """;
            cmd.Parameters.AddWithValue("$id", asset.Id.ToString());
            cmd.Parameters.AddWithValue("$lib", asset.LibraryId.ToString());
            cmd.Parameters.AddWithValue("$kind", (int)asset.Kind);
            cmd.Parameters.AddWithValue("$conf", (int)asset.PairingConfidence);
            cmd.Parameters.AddWithValue("$ticks", asset.CaptureSortTimeUtc.ToUniversalTime().UtcTicks);
            cmd.Parameters.AddWithValue("$iso", asset.CaptureSortTimeUtc.ToUniversalTime().ToString("O"));
            cmd.Parameters.AddWithValue("$off", asset.CaptureOffsetMinutes.HasValue ? asset.CaptureOffsetMinutes.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("$src", (int)asset.CaptureTimeSource);
            cmd.Parameters.AddWithValue("$w", asset.Width.HasValue ? asset.Width.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("$h", asset.Height.HasValue ? asset.Height.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("$dur", asset.DurationSeconds.HasValue ? asset.DurationSeconds.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("$folder", asset.FolderRelativePath);
            cmd.Parameters.AddWithValue("$pName", asset.PrimaryFileName);
            cmd.Parameters.AddWithValue("$pRel", primaryFile.RelativePath);
            cmd.Parameters.AddWithValue("$vRel", pairedVideo is not null ? pairedVideo.RelativePath : DBNull.Value);
            cmd.Parameters.AddWithValue("$pSize", primaryFile.SizeBytes);
            cmd.Parameters.AddWithValue("$pMod", primaryFile.ModifiedUtc.ToUniversalTime().UtcTicks);
            cmd.Parameters.AddWithValue("$dec", (int)worstDecode);
            cmd.Parameters.AddWithValue("$idxAt", asset.IndexedAtUtc.ToString("O"));
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using (var delFilesCmd = conn.CreateCommand())
        {
            delFilesCmd.Transaction = tx;
            delFilesCmd.CommandText = "DELETE FROM AssetFiles WHERE AssetId = $assetId;";
            delFilesCmd.Parameters.AddWithValue("$assetId", asset.Id.ToString());
            await delFilesCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        foreach (var file in files)
        {
            await using var fileCmd = conn.CreateCommand();
            fileCmd.Transaction = tx;
            fileCmd.CommandText = """
                INSERT INTO AssetFiles (
                    Id, AssetId, LibraryId, Role, RelativePath, FileName, SizeBytes, ModifiedUtcTicks,
                    FileIdentity, ContentSha256, AppleContentIdentifier, MimeOrFormat, IsImportedByApp, DecodeStatus)
                VALUES (
                    $id, $aId, $lib, $role, $rel, $name, $size, $mod,
                    $fid, $sha, $cid, $mime, $imp, $dec)
                ON CONFLICT(LibraryId, RelativePath) DO UPDATE SET
                    AssetId = excluded.AssetId,
                    Role = excluded.Role,
                    FileName = excluded.FileName,
                    SizeBytes = excluded.SizeBytes,
                    ModifiedUtcTicks = excluded.ModifiedUtcTicks,
                    FileIdentity = excluded.FileIdentity,
                    ContentSha256 = COALESCE(excluded.ContentSha256, AssetFiles.ContentSha256),
                    AppleContentIdentifier = excluded.AppleContentIdentifier,
                    MimeOrFormat = excluded.MimeOrFormat,
                    IsImportedByApp = excluded.IsImportedByApp,
                    DecodeStatus = excluded.DecodeStatus;
                """;
            fileCmd.Parameters.AddWithValue("$id", file.Id.ToString());
            fileCmd.Parameters.AddWithValue("$aId", asset.Id.ToString());
            fileCmd.Parameters.AddWithValue("$lib", libraryIdOrDefault(file.LibraryId, asset.LibraryId).ToString());
            fileCmd.Parameters.AddWithValue("$role", (int)file.Role);
            fileCmd.Parameters.AddWithValue("$rel", file.RelativePath);
            fileCmd.Parameters.AddWithValue("$name", file.FileName);
            fileCmd.Parameters.AddWithValue("$size", file.SizeBytes);
            fileCmd.Parameters.AddWithValue("$mod", file.ModifiedUtc.ToUniversalTime().UtcTicks);
            fileCmd.Parameters.AddWithValue("$fid", file.FileIdentity is not null ? file.FileIdentity : DBNull.Value);
            fileCmd.Parameters.AddWithValue("$sha", file.ContentSha256 is not null ? file.ContentSha256 : DBNull.Value);
            fileCmd.Parameters.AddWithValue("$cid", file.AppleContentIdentifier is not null ? file.AppleContentIdentifier : DBNull.Value);
            fileCmd.Parameters.AddWithValue("$mime", file.MimeOrFormat is not null ? file.MimeOrFormat : DBNull.Value);
            fileCmd.Parameters.AddWithValue("$imp", file.IsImportedByApp ? 1 : 0);
            fileCmd.Parameters.AddWithValue("$dec", (int)file.DecodeStatus);
            await fileCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        static LibraryId libraryIdOrDefault(LibraryId a, LibraryId b) => a.Value == Guid.Empty ? b : a;
    }

    private static async Task UpsertImportJobTxAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        ImportJobRecord job,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO ImportJobs (
                Id, LibraryId, DeviceId, DeviceName, StartedAtUtc, CompletedAtUtc, IsCancelled,
                TotalItems, SucceededItems, SkippedDuplicateItems, AwaitingPartnerItems, FailedItems)
            VALUES (
                $id, $lib, $dev, $dname, $start, $end, $cancel,
                $tot, $suc, $skip, $await, $fail)
            ON CONFLICT(Id) DO UPDATE SET
                CompletedAtUtc = excluded.CompletedAtUtc,
                IsCancelled = excluded.IsCancelled,
                TotalItems = excluded.TotalItems,
                SucceededItems = excluded.SucceededItems,
                SkippedDuplicateItems = excluded.SkippedDuplicateItems,
                AwaitingPartnerItems = excluded.AwaitingPartnerItems,
                FailedItems = excluded.FailedItems;
            """;
        cmd.Parameters.AddWithValue("$id", job.Id.ToString());
        cmd.Parameters.AddWithValue("$lib", job.LibraryId.ToString());
        cmd.Parameters.AddWithValue("$dev", job.DeviceId.Value);
        cmd.Parameters.AddWithValue("$dname", job.DeviceName);
        cmd.Parameters.AddWithValue("$start", job.StartedAtUtc.ToString("O"));
        cmd.Parameters.AddWithValue("$end", job.CompletedAtUtc.HasValue ? job.CompletedAtUtc.Value.ToString("O") : DBNull.Value);
        cmd.Parameters.AddWithValue("$cancel", job.IsCancelled ? 1 : 0);
        cmd.Parameters.AddWithValue("$tot", job.TotalItems);
        cmd.Parameters.AddWithValue("$suc", job.SucceededItems);
        cmd.Parameters.AddWithValue("$skip", job.SkippedDuplicateItems);
        cmd.Parameters.AddWithValue("$await", job.AwaitingPartnerItems);
        cmd.Parameters.AddWithValue("$fail", job.FailedItems);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task UpsertImportItemTxAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        ImportItemRecord item,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO ImportItems (
                Id, JobId, GroupId, SourceKey, FileName, Role, Status, FailureCategory,
                TargetRelativePath, StagingRelativePath, ExpectedSizeBytes, CopiedSizeBytes,
                ComputedSha256, CommittedAssetId, ErrorMessage, UpdatedAtUtc)
            VALUES (
                $id, $job, $grp, $src, $name, $role, $st, $fc,
                $trel, $srel, $esize, $csize,
                $sha, $caid, $err, $upd)
            ON CONFLICT(Id) DO UPDATE SET
                Status = excluded.Status,
                FailureCategory = excluded.FailureCategory,
                TargetRelativePath = excluded.TargetRelativePath,
                StagingRelativePath = excluded.StagingRelativePath,
                CopiedSizeBytes = excluded.CopiedSizeBytes,
                ComputedSha256 = excluded.ComputedSha256,
                CommittedAssetId = excluded.CommittedAssetId,
                ErrorMessage = excluded.ErrorMessage,
                UpdatedAtUtc = excluded.UpdatedAtUtc;
            """;
        cmd.Parameters.AddWithValue("$id", item.Id.ToString("D"));
        cmd.Parameters.AddWithValue("$job", item.JobId.ToString());
        cmd.Parameters.AddWithValue("$grp", item.GroupId.ToString("D"));
        cmd.Parameters.AddWithValue("$src", item.SourceKey);
        cmd.Parameters.AddWithValue("$name", item.FileName);
        cmd.Parameters.AddWithValue("$role", (int)item.Role);
        cmd.Parameters.AddWithValue("$st", (int)item.Status);
        cmd.Parameters.AddWithValue("$fc", (int)item.FailureCategory);
        cmd.Parameters.AddWithValue("$trel", item.TargetRelativePath is not null ? item.TargetRelativePath : DBNull.Value);
        cmd.Parameters.AddWithValue("$srel", item.StagingRelativePath is not null ? item.StagingRelativePath : DBNull.Value);
        cmd.Parameters.AddWithValue("$esize", item.ExpectedSizeBytes);
        cmd.Parameters.AddWithValue("$csize", item.CopiedSizeBytes);
        cmd.Parameters.AddWithValue("$sha", item.ComputedSha256 is not null ? item.ComputedSha256 : DBNull.Value);
        cmd.Parameters.AddWithValue("$caid", item.CommittedAssetId.HasValue ? item.CommittedAssetId.Value.ToString() : DBNull.Value);
        cmd.Parameters.AddWithValue("$err", item.ErrorMessage is not null ? item.ErrorMessage : DBNull.Value);
        cmd.Parameters.AddWithValue("$upd", item.UpdatedAtUtc.ToString("O"));
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task UpsertRestoreJobAndItemsTxAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        RestoreJobRecord job,
        IReadOnlyList<RestoreItemRecord> items,
        CancellationToken cancellationToken)
    {
        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO RestoreJobs (
                    Id, LibraryId, BundlePath, CreatedAtUtc, TotalItems,
                    SucceededItems, AwaitingConfirmationItems, NeedsReviewItems, FailedItems)
                VALUES ($id, $lib, $path, $created, $tot, $suc, $await, $rev, $fail)
                ON CONFLICT(Id) DO UPDATE SET
                    SucceededItems = excluded.SucceededItems,
                    AwaitingConfirmationItems = excluded.AwaitingConfirmationItems,
                    NeedsReviewItems = excluded.NeedsReviewItems,
                    FailedItems = excluded.FailedItems;
                """;
            cmd.Parameters.AddWithValue("$id", job.Id.ToString());
            cmd.Parameters.AddWithValue("$lib", job.LibraryId.ToString());
            cmd.Parameters.AddWithValue("$path", job.BundlePath);
            cmd.Parameters.AddWithValue("$created", job.CreatedAtUtc.ToString("O"));
            cmd.Parameters.AddWithValue("$tot", job.TotalItems);
            cmd.Parameters.AddWithValue("$suc", job.SucceededItems);
            cmd.Parameters.AddWithValue("$await", job.AwaitingConfirmationItems);
            cmd.Parameters.AddWithValue("$rev", job.NeedsReviewItems);
            cmd.Parameters.AddWithValue("$fail", job.FailedItems);
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        foreach (var item in items)
        {
            await using var iCmd = conn.CreateCommand();
            iCmd.Transaction = tx;
            iCmd.CommandText = """
                INSERT INTO RestoreItems (
                    Id, JobId, AssetId, Kind, DisplayName, Status,
                    PhoneAssetLocalIdentifier, ErrorMessage, UpdatedAtUtc)
                VALUES ($id, $job, $asset, $kind, $name, $st, $localId, $err, $upd)
                ON CONFLICT(Id) DO UPDATE SET
                    Status = excluded.Status,
                    PhoneAssetLocalIdentifier = excluded.PhoneAssetLocalIdentifier,
                    ErrorMessage = excluded.ErrorMessage,
                    UpdatedAtUtc = excluded.UpdatedAtUtc;
                """;
            iCmd.Parameters.AddWithValue("$id", item.Id.ToString("D"));
            iCmd.Parameters.AddWithValue("$job", item.JobId.ToString());
            iCmd.Parameters.AddWithValue("$asset", item.AssetId.ToString());
            iCmd.Parameters.AddWithValue("$kind", (int)item.Kind);
            iCmd.Parameters.AddWithValue("$name", item.DisplayName);
            iCmd.Parameters.AddWithValue("$st", (int)item.Status);
            iCmd.Parameters.AddWithValue("$localId", item.PhoneAssetLocalIdentifier is not null ? item.PhoneAssetLocalIdentifier : DBNull.Value);
            iCmd.Parameters.AddWithValue("$err", item.ErrorMessage is not null ? item.ErrorMessage : DBNull.Value);
            iCmd.Parameters.AddWithValue("$upd", item.UpdatedAtUtc.ToString("O"));
            await iCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static IReadOnlyList<FolderNode> BuildFolderHierarchy(Dictionary<string, int> counts)
    {
        var allPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rel in counts.Keys)
        {
            if (string.IsNullOrEmpty(rel))
            {
                allPaths.Add(string.Empty);
                continue;
            }

            var parts = rel.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
            var current = string.Empty;
            foreach (var part in parts)
            {
                current = string.IsNullOrEmpty(current) ? part : $"{current}/{part}";
                allPaths.Add(current);
            }
        }

        if (counts.ContainsKey(string.Empty))
        {
            allPaths.Add(string.Empty);
        }

        FolderNode BuildNode(string relPath)
        {
            var directCount = counts.TryGetValue(relPath, out var c) ? c : 0;
            var name = string.IsNullOrEmpty(relPath) ? "根目录" : Path.GetFileName(relPath);
            var childPrefix = string.IsNullOrEmpty(relPath) ? string.Empty : relPath + "/";

            var childPaths = allPaths
                .Where(p => !string.IsNullOrEmpty(p) &&
                            p.StartsWith(childPrefix, StringComparison.OrdinalIgnoreCase) &&
                            !p[childPrefix.Length..].Contains('/'))
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .Select(BuildNode)
                .ToList();

            return new FolderNode(name, relPath, directCount, childPaths);
        }

        var topLevel = new List<FolderNode>();
        if (allPaths.Contains(string.Empty))
        {
            topLevel.Add(new FolderNode("根目录", string.Empty, counts[string.Empty], Array.Empty<FolderNode>()));
        }

        foreach (var path in allPaths
            .Where(p => !string.IsNullOrEmpty(p) && !p.Contains('/'))
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            topLevel.Add(BuildNode(path));
        }

        return topLevel;
    }

    private static string NormalizeRootPath(string path)
    {
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full);
        if (string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
        {
            return full;
        }
        return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static string GetDisplayName(string rootPath)
    {
        var name = Path.GetFileName(rootPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        return string.IsNullOrWhiteSpace(name) ? rootPath : name;
    }
}
