using System.IO;
using Microsoft.Data.Sqlite;

namespace AppleLive.Infrastructure.Persistence;

public sealed record SchemaMigrationStep(int TargetVersion, string Description, Action<SqliteConnection, SqliteTransaction> Apply);

public static class SchemaMigrator
{
    public const int CurrentSchemaVersion = 1;

    public static IReadOnlyList<SchemaMigrationStep> DefaultMigrations { get; } =
    [
        new SchemaMigrationStep(1, "Initial AppleLive catalog schema", ApplyV1)
    ];

    public static void EnsureMigrated(
        string dbPath,
        IReadOnlyList<SchemaMigrationStep>? customMigrations = null)
    {
        var migrations = customMigrations ?? DefaultMigrations;
        var dir = Path.GetDirectoryName(dbPath)!;
        Directory.CreateDirectory(dir);

        var dbExistedBefore = File.Exists(dbPath);
        int currentVersion;

        using (var conn = OpenConnection(dbPath))
        {
            ConfigureConnectionPragmas(conn);
            currentVersion = ReadCurrentVersion(conn);
        }

        var pending = migrations
            .Where(m => m.TargetVersion > currentVersion)
            .OrderBy(m => m.TargetVersion)
            .ToList();

        if (pending.Count == 0)
        {
            return;
        }

        string? backupPath = null;
        if (dbExistedBefore && currentVersion > 0)
        {
            // Flush WAL into main file and clear pools before taking a verbatim backup
            SqliteConnection.ClearAllPools();
            backupPath = $"{dbPath}.bak.v{currentVersion}.{Guid.NewGuid():N}";
            File.Copy(dbPath, backupPath, overwrite: true);
        }

        try
        {
            using var conn = OpenConnection(dbPath);
            ConfigureConnectionPragmas(conn);

            foreach (var step in pending)
            {
                using var tx = conn.BeginTransaction();
                step.Apply(conn, tx);
                RecordSchemaVersion(conn, tx, step.TargetVersion, step.Description);
                tx.Commit();
            }
        }
        catch (Exception ex)
        {
            SqliteConnection.ClearAllPools();

            if (backupPath is not null && File.Exists(backupPath))
            {
                TryDeleteWalSidecars(dbPath);
                File.Copy(backupPath, dbPath, overwrite: true);
            }

            throw new InvalidOperationException(
                $"数据库架构迁移失败，已还原至迁移前版本 v{currentVersion}: {ex.Message}",
                ex);
        }
        finally
        {
            if (backupPath is not null && File.Exists(backupPath))
            {
                try { File.Delete(backupPath); } catch { /* best effort */ }
            }
        }
    }

    public static SqliteConnection OpenConnection(string dbPath)
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = true
        };
        var conn = new SqliteConnection(builder.ConnectionString);
        conn.Open();
        return conn;
    }

    public static void ConfigureConnectionPragmas(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            PRAGMA journal_mode = WAL;
            PRAGMA synchronous = NORMAL;
            PRAGMA foreign_keys = ON;
            PRAGMA busy_timeout = 5000;
            """;
        cmd.ExecuteNonQuery();
    }

    public static int ReadCurrentVersion(SqliteConnection conn)
    {
        using var checkCmd = conn.CreateCommand();
        checkCmd.CommandText = """
            SELECT COUNT(1)
            FROM sqlite_master
            WHERE type = 'table' AND name = 'SchemaVersion';
            """;
        var exists = Convert.ToInt32(checkCmd.ExecuteScalar()) > 0;
        if (!exists)
        {
            return 0;
        }

        using var verCmd = conn.CreateCommand();
        verCmd.CommandText = "SELECT COALESCE(MAX(Version), 0) FROM SchemaVersion;";
        return Convert.ToInt32(verCmd.ExecuteScalar());
    }

    private static void RecordSchemaVersion(
        SqliteConnection conn,
        SqliteTransaction tx,
        int version,
        string description)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS SchemaVersion (
                Version INTEGER PRIMARY KEY,
                Description TEXT NOT NULL,
                AppliedAtUtc TEXT NOT NULL
            );
            INSERT INTO SchemaVersion (Version, Description, AppliedAtUtc)
            VALUES ($version, $desc, $applied);
            """;
        cmd.Parameters.AddWithValue("$version", version);
        cmd.Parameters.AddWithValue("$desc", description);
        cmd.Parameters.AddWithValue("$applied", DateTimeOffset.UtcNow.ToString("O"));
        cmd.ExecuteNonQuery();
    }

    private static void ApplyV1(SqliteConnection conn, SqliteTransaction tx)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS Libraries (
                Id TEXT PRIMARY KEY,
                DisplayName TEXT NOT NULL,
                RootPath TEXT NOT NULL,
                VolumeMarkerUuid TEXT NULL,
                IndexSchemaVersion INTEGER NOT NULL,
                CreatedAtUtc TEXT NOT NULL,
                LastOpenedAtUtc TEXT NOT NULL,
                LastScannedAtUtc TEXT NULL
            );

            CREATE TABLE IF NOT EXISTS Assets (
                Id TEXT PRIMARY KEY,
                LibraryId TEXT NOT NULL,
                Kind INTEGER NOT NULL,
                PairingConfidence INTEGER NOT NULL,
                CaptureSortTimeUtcTicks INTEGER NOT NULL,
                CaptureSortTimeUtcIso TEXT NOT NULL,
                CaptureOffsetMinutes INTEGER NULL,
                CaptureTimeSource INTEGER NOT NULL,
                Width INTEGER NULL,
                Height INTEGER NULL,
                DurationSeconds REAL NULL,
                FolderRelativePath TEXT NOT NULL,
                PrimaryFileName TEXT NOT NULL,
                PrimaryRelativePath TEXT NOT NULL,
                PairedVideoRelativePath TEXT NULL,
                PrimaryFileSizeBytes INTEGER NOT NULL,
                PrimaryModifiedUtcTicks INTEGER NOT NULL,
                DecodeStatus INTEGER NOT NULL,
                IndexedAtUtc TEXT NOT NULL
            );

            CREATE INDEX IF NOT EXISTS IX_Assets_Library_Timeline
                ON Assets (LibraryId, CaptureSortTimeUtcTicks DESC, Id DESC);

            CREATE INDEX IF NOT EXISTS IX_Assets_Library_Folder
                ON Assets (LibraryId, FolderRelativePath, CaptureSortTimeUtcTicks DESC, Id DESC);

            CREATE TABLE IF NOT EXISTS AssetFiles (
                Id TEXT PRIMARY KEY,
                AssetId TEXT NOT NULL,
                LibraryId TEXT NOT NULL,
                Role INTEGER NOT NULL,
                RelativePath TEXT NOT NULL,
                FileName TEXT NOT NULL,
                SizeBytes INTEGER NOT NULL,
                ModifiedUtcTicks INTEGER NOT NULL,
                FileIdentity TEXT NULL,
                ContentSha256 TEXT NULL,
                AppleContentIdentifier TEXT NULL,
                MimeOrFormat TEXT NULL,
                IsImportedByApp INTEGER NOT NULL,
                DecodeStatus INTEGER NOT NULL,
                FOREIGN KEY (AssetId) REFERENCES Assets(Id) ON DELETE CASCADE
            );

            CREATE UNIQUE INDEX IF NOT EXISTS IX_AssetFiles_Library_RelPath
                ON AssetFiles (LibraryId, RelativePath);

            CREATE INDEX IF NOT EXISTS IX_AssetFiles_AssetId
                ON AssetFiles (AssetId);

            CREATE INDEX IF NOT EXISTS IX_AssetFiles_Sha256
                ON AssetFiles (LibraryId, SizeBytes, ContentSha256);

            CREATE TABLE IF NOT EXISTS Devices (
                Id TEXT PRIMARY KEY,
                FriendlyName TEXT NOT NULL,
                FirstDiscoveredAtUtc TEXT NOT NULL,
                LastSeenAtUtc TEXT NOT NULL,
                ProviderName TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS SourceItems (
                Id TEXT PRIMARY KEY,
                LibraryId TEXT NOT NULL,
                DeviceId TEXT NOT NULL,
                SourceKey TEXT NOT NULL,
                AssetFileId TEXT NOT NULL,
                AssetId TEXT NOT NULL,
                FileName TEXT NOT NULL,
                SizeBytes INTEGER NOT NULL,
                ModifiedUtcTicks INTEGER NULL,
                RecordedAtUtc TEXT NOT NULL
            );

            CREATE UNIQUE INDEX IF NOT EXISTS IX_SourceItems_Device_Key
                ON SourceItems (LibraryId, DeviceId, SourceKey);

            CREATE TABLE IF NOT EXISTS ImportJobs (
                Id TEXT PRIMARY KEY,
                LibraryId TEXT NOT NULL,
                DeviceId TEXT NOT NULL,
                DeviceName TEXT NOT NULL,
                StartedAtUtc TEXT NOT NULL,
                CompletedAtUtc TEXT NULL,
                IsCancelled INTEGER NOT NULL,
                TotalItems INTEGER NOT NULL,
                SucceededItems INTEGER NOT NULL,
                SkippedDuplicateItems INTEGER NOT NULL,
                AwaitingPartnerItems INTEGER NOT NULL,
                FailedItems INTEGER NOT NULL
            );

            CREATE TABLE IF NOT EXISTS ImportItems (
                Id TEXT PRIMARY KEY,
                JobId TEXT NOT NULL,
                GroupId TEXT NOT NULL,
                SourceKey TEXT NOT NULL,
                FileName TEXT NOT NULL,
                Role INTEGER NOT NULL,
                Status INTEGER NOT NULL,
                FailureCategory INTEGER NOT NULL,
                TargetRelativePath TEXT NULL,
                StagingRelativePath TEXT NULL,
                ExpectedSizeBytes INTEGER NOT NULL,
                CopiedSizeBytes INTEGER NOT NULL,
                ComputedSha256 TEXT NULL,
                CommittedAssetId TEXT NULL,
                ErrorMessage TEXT NULL,
                UpdatedAtUtc TEXT NOT NULL,
                FOREIGN KEY (JobId) REFERENCES ImportJobs(Id) ON DELETE CASCADE
            );

            CREATE TABLE IF NOT EXISTS RestoreJobs (
                Id TEXT PRIMARY KEY,
                LibraryId TEXT NOT NULL,
                BundlePath TEXT NOT NULL,
                CreatedAtUtc TEXT NOT NULL,
                TotalItems INTEGER NOT NULL,
                SucceededItems INTEGER NOT NULL,
                AwaitingConfirmationItems INTEGER NOT NULL,
                NeedsReviewItems INTEGER NOT NULL,
                FailedItems INTEGER NOT NULL
            );

            CREATE TABLE IF NOT EXISTS RestoreItems (
                Id TEXT PRIMARY KEY,
                JobId TEXT NOT NULL,
                AssetId TEXT NOT NULL,
                Kind INTEGER NOT NULL,
                DisplayName TEXT NOT NULL,
                Status INTEGER NOT NULL,
                PhoneAssetLocalIdentifier TEXT NULL,
                ErrorMessage TEXT NULL,
                UpdatedAtUtc TEXT NOT NULL,
                FOREIGN KEY (JobId) REFERENCES RestoreJobs(Id) ON DELETE CASCADE
            );

            CREATE TABLE IF NOT EXISTS ScanCheckpoints (
                LibraryId TEXT PRIMARY KEY,
                LastCompletedAtUtc TEXT NOT NULL,
                IndexedCount INTEGER NOT NULL
            );
            """;
        cmd.ExecuteNonQuery();
    }

    private static void TryDeleteWalSidecars(string dbPath)
    {
        foreach (var suffix in new[] { "-wal", "-shm" })
        {
            var p = dbPath + suffix;
            if (File.Exists(p))
            {
                try { File.Delete(p); } catch { /* best effort */ }
            }
        }
    }
}
