using MarketAPI.Data;
using MarketAPI.Diagnostics;
using MarketAPI.Enums;
using MarketAPI.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MarketAPI.Tests;

internal static class CrashTestProcess
{
    public static async Task<int> Main(string[] args)
    {
        if (args is not [var operation, var databasePath] ||
            operation is not ("--pause-collection" or "--recover-collection"))
            return 2;

        databasePath = Path.GetFullPath(databasePath);
        var fixtureDirectory = new FileInfo(databasePath).Directory!;
        if (Path.GetFileName(databasePath) != "market.db" ||
            !fixtureDirectory.Name.StartsWith("market-ingestion-", StringComparison.Ordinal) ||
            Path.GetRelativePath(Path.GetTempPath(), fixtureDirectory.Parent!.FullName) != "." ||
            !File.Exists(databasePath))
            return 2;

        await using var host = new IngestionHost(databasePath);
        var recorder = host.Services.GetRequiredService<FlightRecorder>();
        await recorder.StartAsync();
        try
        {
            if (operation == "--recover-collection")
            {
                Assert.NotNull(recorder.Previous);
                Assert.NotEqual(recorder.Instance.InstanceId, recorder.Previous.InstanceId);
                Assert.Equal(FlightEventKind.Startup, recorder.Previous.LastLifecycleEvent);
                Assert.Equal("NoGracefulShutdownRecorded", recorder.Previous.Assessment);
                await RecoverCollectionAsync(host);
                await recorder.StopAsync(graceful: true);
                return 0;
            }

            await PauseCollectionAsync(host);
            return 3;
        }
        catch (SqliteException ex)
        {
            Console.Error.WriteLine($"SQLite primary {ex.SqliteErrorCode}, extended {ex.SqliteExtendedErrorCode}: {ex}");
            return 4;
        }
    }

    private static async Task PauseCollectionAsync(IngestionHost host)
    {
        // A temporary trigger pauses actual ingestion inside its transaction.
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MarketDbContext>();
        await db.Database.OpenConnectionAsync();
        var connection = (SqliteConnection)db.Database.GetDbConnection();
        using var release = new ManualResetEventSlim();
        connection.CreateFunction("pause_collection", () =>
        {
            Console.WriteLine(IngestionHost.CrashMarker);
            Console.Out.Flush();
            release.Wait();
            return 0;
        });
        await db.Database.ExecuteSqlRawAsync("""
            PRAGMA cache_size = 8;
            PRAGMA cache_spill = ON;

            CREATE TEMP TRIGGER pause_during_aggregate AFTER INSERT ON MarketPriceAggregates
            WHEN NEW.Interval = 5
            BEGIN
                SELECT CASE WHEN (SELECT count(*) FROM MarketPriceSnapshots) <> 1
                    THEN RAISE(ABORT, 'expected one uncommitted snapshot before aggregate insert')
                END;
                INSERT INTO CrashTestSpillProbe (Payload) VALUES (zeroblob(1048576));
                SELECT pause_collection();
            END;
            """);

        await scope.ServiceProvider.GetRequiredService<MarketIngestionService>().IngestAsync();
    }

    private static async Task RecoverCollectionAsync(IngestionHost host)
    {
        await host.InitializeAsync();
        await using (var db = host.CreateContext())
        {
            await db.Database.OpenConnectionAsync();
            Assert.Equal(0, await db.MarketCollectionBatches.CountAsync());
            Assert.Equal(0, await db.MarketPriceSnapshots.CountAsync());
            Assert.Equal(0, await db.MarketPriceAggregates.CountAsync());
            Assert.Equal(1, await db.MarketItems.CountAsync());
            await using var command = db.Database.GetDbConnection().CreateCommand();
            command.CommandText = "PRAGMA journal_mode;";
            Assert.Equal("wal", await command.ExecuteScalarAsync());
            command.CommandText = "PRAGMA integrity_check;";
            Assert.Equal("ok", await command.ExecuteScalarAsync());
            command.CommandText = "SELECT count(*) FROM CrashTestSpillProbe;";
            Assert.Equal(0L, await command.ExecuteScalarAsync());
        }

        var result = await host.IngestAsync();
        Assert.Equal(1, result.SnapshotsInserted);
        Assert.Equal(2, result.AggregatesAffected);
        await using var verification = host.CreateContext();
        var batch = await verification.MarketCollectionBatches.SingleAsync();
        Assert.Equal(result.CollectionBatchId, batch.Id);
        Assert.Equal(CollectionStatus.Completed, batch.Status);
    }
}
