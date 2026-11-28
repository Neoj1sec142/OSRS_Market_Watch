using System.Security.Cryptography;
using System.Text.Json;
using MarketAPI.Diagnostics;
using MarketAPI.Enums;
using MarketAPI.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MarketAPI.Tests;

public sealed class StorageAndBackupTests : IAsyncLifetime
{
    private readonly IngestionFixture _fixture = new();
    private IngestionHost Host => _fixture.Host;
    private SqliteMaintenanceService Maintenance => Host.Services.GetRequiredService<SqliteMaintenanceService>();

    public Task InitializeAsync() => _fixture.InitializeAsync();
    public Task DisposeAsync() => _fixture.DisposeAsync();

    [Fact]
    public async Task MetricsReportNewIncrementalDatabaseAndLeaveExistingModeUntouched()
    {
        var initial = (await Maintenance.GetStorageStatusAsync()).Metrics!;
        Assert.Equal("Incremental", initial.AutoVacuumMode);
        Assert.Equal("wal", initial.JournalMode);
        Assert.True(initial.DatabaseBytes > 0);
        Assert.True(initial.PageCount > 0);
        Assert.Equal(initial.FreePages * initial.PageSizeBytes, initial.ApproximateReclaimableBytes);
        Assert.Equal("Disabled", (await Maintenance.RunOnceAsync()).Reason);

        var path = _fixture.DatabasePath + ".existing";
        await using (var original = await OpenAsync(path, create: true))
        {
            await ExecuteAsync(original, "PRAGMA auto_vacuum=NONE; CREATE TABLE Existing (Id INTEGER PRIMARY KEY);");
        }
        await using var existing = new IngestionHost(path);
        existing.Configuration["SqliteMaintenance:EnableIncrementalVacuum"] = "true";
        await existing.InitializeAsync();
        var maintenance = existing.Services.GetRequiredService<SqliteMaintenanceService>();
        Assert.Equal("None", (await maintenance.GetStorageStatusAsync()).Metrics!.AutoVacuumMode);
        Assert.Equal("RequiresIncrementalLayout", (await maintenance.RunOnceAsync()).Reason);
    }

    [Fact]
    public async Task IncrementalVacuumReclaimsOnlyBoundedFreePagesAndPreservesCollectionHistory()
    {
        Configure("EnableIncrementalVacuum", "true");
        Configure("MinFreePages", "1");
        Configure("MaxVacuumPages", "5");
        var recorder = Host.Services.GetRequiredService<FlightRecorder>();
        await recorder.StartAsync();
        var collected = await Host.IngestAsync();
        await using var anchor = await OpenAsync(_fixture.DatabasePath);
        await ExecuteAsync(anchor, """
            CREATE TABLE Scratch (Payload BLOB);
            WITH RECURSIVE n(x) AS (SELECT 1 UNION ALL SELECT x+1 FROM n WHERE x<80)
            INSERT INTO Scratch SELECT zeroblob(4096) FROM n;
            DELETE FROM Scratch;
            """);
        var before = (await Maintenance.GetStorageStatusAsync()).Metrics!;
        Assert.True(before.FreePages > 5);
        Assert.True(before.WalBytes > 0);
        Assert.Equal(100d * before.FreePages / before.PageCount, before.FreePagePercentage);
        var outcome = await Maintenance.RunOnceAsync();
        Assert.Equal("Completed", outcome.Status);
        Assert.Equal("IncrementalVacuum", outcome.Reason);
        Assert.Equal(5, outcome.RequestedVacuumPages);
        Assert.InRange(outcome.ReclaimedPages, 1, 5);
        var after = await Maintenance.GetStorageStatusAsync();
        Assert.Equal(before.PageCount - outcome.ReclaimedPages, after.Metrics!.PageCount);
        Assert.Equal(outcome, after.LastMaintenance);

        await using var db = Host.CreateContext();
        Assert.Equal(collected.CollectionBatchId, (await db.MarketCollectionBatches.SingleAsync()).Id);
        Assert.Equal(1, await db.MarketPriceSnapshots.CountAsync());
        Assert.Equal(2, await db.MarketPriceAggregates.CountAsync());
        Assert.True(await recorder.StopAsync(graceful: true));
        await using var restarted = new IngestionHost(_fixture.DatabasePath);
        await restarted.Services.GetRequiredService<FlightRecorder>().StartAsync();
        Assert.Equal(outcome, (await restarted.Services.GetRequiredService<SqliteMaintenanceService>()
            .GetStorageStatusAsync()).LastMaintenance);
    }

    [Fact]
    public async Task PassiveCheckpointDefersAtPinnedReaderAndCompletesAfterReaderReleases()
    {
        Configure("EnablePassiveCheckpoint", "true");
        await using var writer = await OpenAsync(_fixture.DatabasePath);
        await ExecuteAsync(writer, "CREATE TABLE Scratch (Value INTEGER); INSERT INTO Scratch VALUES (7);");
        await using var reader = await OpenAsync(_fixture.DatabasePath);
        await using (var transaction = reader.BeginTransaction(deferred: true))
        {
            await using var snapshot = reader.CreateCommand();
            snapshot.Transaction = transaction;
            snapshot.CommandText = "SELECT count(*) FROM Scratch;";
            Assert.Equal(1L, await snapshot.ExecuteScalarAsync());
            await ExecuteAsync(writer, "INSERT INTO Scratch VALUES (8);");
            var deferred = await Maintenance.RunOnceAsync();
            Assert.Equal("Deferred", deferred.Status);
            Assert.Equal("WalNotFullyCheckpointed", deferred.Reason);
            Assert.False(deferred.Checkpoint!.Complete);
            Assert.True(deferred.Checkpoint.WalFrames > deferred.Checkpoint.CheckpointedFrames);
            Assert.Equal(1L, await snapshot.ExecuteScalarAsync());
            await transaction.CommitAsync();
        }
        var completed = await Maintenance.RunOnceAsync();
        Assert.Equal("Completed", completed.Status);
        Assert.True(completed.Checkpoint!.Complete);
    }

    [Fact]
    public async Task MaintenanceSkipsBusyCoordinatorAndLowAvailableSpace()
    {
        Configure("EnablePassiveCheckpoint", "true");
        Configure("MinAvailableDiskBytes", long.MaxValue.ToString());
        var coordinator = Host.Services.GetRequiredService<DatabaseWriteCoordinator>();
        await coordinator.ExecuteAsync(async token =>
        {
            Assert.Equal("WriterBusy", (await Maintenance.RunOnceAsync(token)).Reason);
        });
        Assert.Equal("InsufficientDiskSpace", (await Maintenance.RunOnceAsync()).Reason);
        Assert.Equal(1, (await Host.IngestAsync()).SnapshotsInserted);
    }

    [Fact]
    public async Task CorruptMaintenanceFixtureIsClassifiedAndFurtherWritesAreSkipped()
    {
        var path = _fixture.DatabasePath + ".malformed";
        await File.WriteAllBytesAsync(path, Enumerable.Repeat((byte)0xA5, 4096).ToArray());
        await using var host = new IngestionHost(path);
        host.Configuration["SqliteMaintenance:EnablePassiveCheckpoint"] = "true";
        host.Configuration["SqliteMaintenance:MinAvailableDiskBytes"] = "1";
        var maintenance = host.Services.GetRequiredService<SqliteMaintenanceService>();
        var original = await File.ReadAllBytesAsync(path);
        var failed = await maintenance.RunOnceAsync();
        Assert.Equal("Failed", failed.Status);
        Assert.Equal("SqliteCorruption", failed.Error!.Category);
        Assert.Equal("CorruptionPreviouslyObserved", (await maintenance.RunOnceAsync()).Reason);
        Assert.Equal(original, await File.ReadAllBytesAsync(path));
    }

    [Fact]
    public async Task VerifiedBackupHasWatermarkAndChecksumAndFailedVerificationPreservesIt()
    {
        await using var anchor = await OpenAsync(_fixture.DatabasePath);
        await ExecuteAsync(anchor, "PRAGMA wal_autocheckpoint=0;");
        await using var oldSnapshot = anchor.BeginTransaction(deferred: true);
        await using var prior = anchor.CreateCommand();
        prior.Transaction = oldSnapshot;
        prior.CommandText = "SELECT count(*) FROM MarketCollectionBatches;";
        Assert.Equal(0L, await prior.ExecuteScalarAsync());
        var collected = await Host.IngestAsync();
        Assert.True(new FileInfo(_fixture.DatabasePath + "-wal").Length > 0);
        var otherPath = _fixture.DatabasePath + ".other";
        await using var other = new IngestionHost(otherPath);
        await other.InitializeAsync();
        Host.Configuration["ConnectionStrings:MarketDb"] = new SqliteConnectionStringBuilder { DataSource = otherPath }.ToString();
        await using var scope = Host.Services.CreateAsyncScope();
        var backup = scope.ServiceProvider.GetRequiredService<MarketArchiveBackupService>();
        var verified = await backup.CreateWorkingBackupAsync();
        Assert.Equal(collected.CollectionBatchId, verified.CollectionWatermark!.BatchId);
        Assert.Equal(new DateTimeOffset(collected.CompletedAtUtc), verified.CollectionWatermark.CompletedUtc);
        Assert.Equal(1, verified.SnapshotCount);
        Assert.True(verified.VerifiedUtc >= verified.CreatedUtc);
        var publishedBytes = await File.ReadAllBytesAsync(verified.FilePath);
        Assert.Equal(verified.Sha256, Convert.ToHexString(SHA256.HashData(publishedBytes)).ToLowerInvariant());
        using var manifest = JsonDocument.Parse(await File.ReadAllTextAsync(verified.ManifestPath));
        Assert.Equal(verified.Sha256, manifest.RootElement.GetProperty("sha256").GetString());
        Assert.Equal(collected.CollectionBatchId,
            manifest.RootElement.GetProperty("collectionWatermark").GetProperty("batchId").GetInt64());
        Assert.Equal(Path.GetFileName(verified.FilePath), manifest.RootElement.GetProperty("databaseFile").GetString());
        Assert.Equal(0L, await prior.ExecuteScalarAsync());
        await oldSnapshot.CommitAsync();

        await using (var standalone = await OpenAsync(verified.FilePath, readOnly: true))
        {
            await using var probe = standalone.CreateCommand();
            probe.CommandText = "PRAGMA journal_mode;";
            Assert.Equal("delete", await probe.ExecuteScalarAsync());
            probe.CommandText = "PRAGMA integrity_check;";
            Assert.Equal("ok", await probe.ExecuteScalarAsync());
            probe.CommandText = "SELECT count(*) FROM MarketPriceSnapshots;";
            Assert.Equal(1L, await probe.ExecuteScalarAsync());
        }

        await ExecuteAsync(anchor, """
            PRAGMA foreign_keys=OFF;
            INSERT INTO MarketPriceSnapshots (MarketItemId, CollectionBatchId, CollectedAtUtc)
            VALUES (999999, 999999, '2026-01-01 00:00:00');
            """);
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => backup.CreateWorkingBackupAsync());
        Assert.Contains("foreign key violations", failure.Message);
        Assert.Equal(publishedBytes, await File.ReadAllBytesAsync(verified.FilePath));
        Assert.True(File.Exists(verified.ManifestPath));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(verified.FilePath)!, "*.db"));
    }

    [Fact]
    public async Task TamperedArchiveCannotPublishAndVerifiedLocalExportCannotAuthorizeCleanup()
    {
        await Host.IngestAsync();
        await using (var db = Host.CreateContext())
        {
            await db.Database.ExecuteSqlRawAsync("""
                UPDATE MarketPriceSnapshots SET CollectedAtUtc='2020-01-01 00:00:00.0000000';
                UPDATE MarketPriceAggregates SET BucketStartUtc='2020-01-01 00:00:00.0000000';
                """);
        }
        await using var scope = Host.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var plan = await services.GetRequiredService<MarketArchivePlanningService>().PrepareNextAsync();
        Assert.NotNull(plan);
        var candidate = await services.GetRequiredService<MarketArchiveExtractionService>().CreateCandidateAsync(plan.ArchiveId);
        Assert.True(candidate.RowValuesMatch);
        var publish = services.GetRequiredService<MarketArchivePublicationService>();
        await using (var file = await OpenAsync(candidate.CandidatePath))
            await ExecuteAsync(file, "UPDATE MarketPriceSnapshots SET InstantBuyPrice=1;");
        await Assert.ThrowsAsync<InvalidOperationException>(() => publish.PublishAsync(plan.ArchiveId));

        await using (var file = await OpenAsync(candidate.CandidatePath))
            await ExecuteAsync(file, "UPDATE MarketPriceSnapshots SET InstantBuyPrice=120;");
        var exported = await publish.PublishAsync(plan.ArchiveId);
        Assert.True(File.Exists(exported.ManifestPath));
        Assert.Equal("Exported_NotTransferredOrCommitted", exported.Status);
        var audit = await services.GetRequiredService<MarketArchiveLedgerService>().InspectCoverageAsync();
        Assert.False(audit.SafeToAuthorizeCleanup);
        await using var liveFixture = Host.CreateContext();
        Assert.Equal(ArchiveStatus.Exported, (await liveFixture.MarketArchiveExports.SingleAsync()).Status);
        Assert.Equal(1, await liveFixture.MarketPriceSnapshots.CountAsync());
        Assert.Equal(2, await liveFixture.MarketPriceAggregates.CountAsync());
    }

    private void Configure(string option, string value) => Host.Configuration["SqliteMaintenance:" + option] = value;

    private static async Task<SqliteConnection> OpenAsync(string path, bool create = false, bool readOnly = false)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = create ? SqliteOpenMode.ReadWriteCreate
                : readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWrite,
            Pooling = false
        }.ToString());
        await connection.OpenAsync();
        return connection;
    }

    private static async Task ExecuteAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }
}
