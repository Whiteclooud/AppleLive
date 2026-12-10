using System.Diagnostics;
using System.IO;
using AppleLive.Core.Models;
using AppleLive.Infrastructure.Persistence;
using AppleLive.Infrastructure.Scanning;
using Microsoft.Data.Sqlite;
using Xunit;
using Xunit.Abstractions;

namespace AppleLive.Infrastructure.Tests;

public sealed class SqliteLibraryStoreTests(ITestOutputHelper output)
{
    [Fact]
    public async Task SchemaMigration_RollsBackToPriorVersionWhenUpgradeFails()
    {
        using var ws = new TempTestWorkspace();
        var paths = new AppDataPaths(ws.AppDataDir);
        var store = new SqliteLibraryStore(paths, new LibraryVolumeMonitor(), new SystemClock());

        var lib = await store.RegisterOrOpenLibraryAsync(ws.LibraryDir, null);
        var assetId = AssetId.New();
        var asset = new AssetRecord(
            assetId, lib.Id, AssetKind.Still, PairingConfidence.NotApplicable,
            DateTimeOffset.UtcNow, 480, CaptureTimeSource.ExifDateTimeOriginal,
            100, 100, null, string.Empty, "KEEP_ME.JPG", DateTimeOffset.UtcNow);
        var file = new AssetFileRecord(
            AssetFileId.New(), assetId, lib.Id, FileRole.Photo, "KEEP_ME.JPG", "KEEP_ME.JPG",
            1234, DateTimeOffset.UtcNow, null, "abc", null, "JPEG", false, DecodeFailureKind.None);

        await store.UpsertScannedAssetsAsync(lib.Id, [(asset, [file])]);

        var dbPath = paths.GetCatalogDbPath(lib.Id);
        var brokenMigrations = new List<SchemaMigrationStep>
        {
            SchemaMigrator.DefaultMigrations[0],
            new(2, "Failing v2 migration", (conn, tx) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "DROP TABLE Assets;";
                cmd.ExecuteNonQuery();
                throw new InvalidOperationException("Simulated migration crash");
            })
        };

        var ex = Assert.Throws<InvalidOperationException>(() =>
            SchemaMigrator.EnsureMigrated(dbPath, brokenMigrations));
        Assert.Contains("已还原至迁移前版本 v1", ex.Message);

        // Verify original v1 data is completely intact
        var page = await store.QueryAsync(new AssetQuery(lib.Id, PageSize: 10));
        var item = Assert.Single(page.Items);
        Assert.Equal("KEEP_ME.JPG", item.PrimaryFileName);

        using var verifyConn = SchemaMigrator.OpenConnection(dbPath);
        Assert.Equal(1, SchemaMigrator.ReadCurrentVersion(verifyConn));
    }

    [Fact]
    public async Task LoadTest_100000Assets_CursorPaginationMeetsPerformanceTarget()
    {
        using var ws = new TempTestWorkspace();
        var paths = new AppDataPaths(ws.AppDataDir);
        var store = new SqliteLibraryStore(paths, new LibraryVolumeMonitor(), new SystemClock());
        var lib = await store.RegisterOrOpenLibraryAsync(ws.LibraryDir, null);
        var dbPath = paths.GetCatalogDbPath(lib.Id);

        // Bulk insert 100,000 mixed assets (Still / Video / LivePhoto) directly inside a single transaction for benchmark setup
        const int totalCount = 100_000;
        var baseTime = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        await using (var conn = SchemaMigrator.OpenConnection(dbPath))
        {
            SchemaMigrator.ConfigureConnectionPragmas(conn);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync();
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO Assets (
                    Id, LibraryId, Kind, PairingConfidence, CaptureSortTimeUtcTicks, CaptureSortTimeUtcIso,
                    CaptureOffsetMinutes, CaptureTimeSource, Width, Height, DurationSeconds,
                    FolderRelativePath, PrimaryFileName, PrimaryRelativePath, PairedVideoRelativePath,
                    PrimaryFileSizeBytes, PrimaryModifiedUtcTicks, DecodeStatus, IndexedAtUtc)
                VALUES (
                    $id, $lib, $kind, 0, $ticks, $iso,
                    480, 1, 4032, 3024, $dur,
                    $folder, $pName, $pRel, $vRel,
                    2048000, $ticks, 0, $iso);
                """;

            var pId = cmd.Parameters.Add("$id", SqliteType.Text);
            var pLib = cmd.Parameters.AddWithValue("$lib", lib.Id.ToString());
            var pKind = cmd.Parameters.Add("$kind", SqliteType.Integer);
            var pTicks = cmd.Parameters.Add("$ticks", SqliteType.Integer);
            var pIso = cmd.Parameters.Add("$iso", SqliteType.Text);
            var pDur = cmd.Parameters.Add("$dur", SqliteType.Real);
            var pFolder = cmd.Parameters.Add("$folder", SqliteType.Text);
            var pName = cmd.Parameters.Add("$pName", SqliteType.Text);
            var pRel = cmd.Parameters.Add("$pRel", SqliteType.Text);
            var pVRel = cmd.Parameters.Add("$vRel", SqliteType.Text);

            for (var i = 0; i < totalCount; i++)
            {
                var t = baseTime.AddSeconds(i);
                var kind = i % 3 == 0 ? AssetKind.LivePhoto : (i % 5 == 0 ? AssetKind.Video : AssetKind.Still);
                var name = $"IMG_{i:D6}.HEIC";
                pId.Value = Guid.NewGuid().ToString("D");
                pKind.Value = (int)kind;
                pTicks.Value = t.UtcTicks;
                pIso.Value = t.ToString("O");
                pDur.Value = kind == AssetKind.Still ? DBNull.Value : 2.5;
                pFolder.Value = $"2026/{(i % 12) + 1:D2}";
                pName.Value = name;
                pRel.Value = $"2026/{(i % 12) + 1:D2}/{name}";
                pVRel.Value = kind == AssetKind.LivePhoto ? $"2026/{(i % 12) + 1:D2}/IMG_{i:D6}.MOV" : DBNull.Value;
                cmd.ExecuteNonQuery();
            }

            await tx.CommitAsync();
        }

        // Measure first-screen query (NFR-007 target <= 1000 ms)
        var swFirst = Stopwatch.StartNew();
        var firstPage = await store.QueryAsync(new AssetQuery(lib.Id, PageSize: 150));
        swFirst.Stop();

        Assert.Equal(150, firstPage.Items.Count);
        Assert.True(firstPage.HasMore);
        Assert.True(swFirst.ElapsedMilliseconds < 1000, $"First page took {swFirst.ElapsedMilliseconds}ms");

        // Measure deep cursor page query (keyset pagination, zero OFFSET scan)
        var swNext = Stopwatch.StartNew();
        var secondPage = await store.QueryAsync(new AssetQuery(
            lib.Id,
            CursorCaptureSortTimeUtc: firstPage.NextCursorCaptureSortTimeUtc,
            CursorAssetId: firstPage.NextCursorAssetId,
            PageSize: 150));
        swNext.Stop();

        Assert.Equal(150, secondPage.Items.Count);
        Assert.True(secondPage.Items[0].CaptureSortTimeUtc <= firstPage.Items[^1].CaptureSortTimeUtc);
        Assert.True(swNext.ElapsedMilliseconds < 500, $"Cursor page took {swNext.ElapsedMilliseconds}ms");

        output.WriteLine($"100k SQLite first page (150 rows): {swFirst.ElapsedMilliseconds} ms, second cursor page: {swNext.ElapsedMilliseconds} ms");
    }
}
