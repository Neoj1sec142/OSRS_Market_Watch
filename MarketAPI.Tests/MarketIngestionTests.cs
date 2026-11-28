using System.Diagnostics;
using MarketAPI.Controllers;
using MarketAPI.Data;
using MarketAPI.Enums;
using MarketAPI.Models;
using MarketAPI.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MarketAPI.Tests;

public sealed class MarketIngestionTests : IAsyncLifetime
{
    private readonly IngestionFixture _fixture = new();
    private IngestionHost Host => _fixture.Host;

    public Task InitializeAsync() => _fixture.InitializeAsync();
    public Task DisposeAsync() => _fixture.DisposeAsync();

    [Fact]
    public async Task SuccessfulCollectionCommitsCompletedBatchAndEligibleObservations()
    {
        var result = await Host.IngestAsync();
        Assert.Equal(1, result.ItemsMapped);
        Assert.Equal(1, result.SnapshotsInserted);
        Assert.Equal(2, result.AggregatesAffected);
        await using var db = Host.CreateContext();
        var batch = await db.MarketCollectionBatches.SingleAsync();
        Assert.Equal(result.CollectionBatchId, batch.Id);
        Assert.Equal(CollectionStatus.Completed, batch.Status);
        Assert.Equal(result.CompletedAtUtc, batch.CompletedAtUtc);
        Assert.Equal(1, batch.ItemsCollected);
        var snapshot = await db.MarketPriceSnapshots.SingleAsync();
        Assert.Equal(batch.Id, snapshot.CollectionBatchId);
        Assert.Equal(120, snapshot.InstantBuyPrice);
        var aggregates = await db.MarketPriceAggregates.OrderBy(row => row.Interval).ToListAsync();
        Assert.Equal([AggregateInterval.FiveMinutes, AggregateInterval.OneHour],
            aggregates.Select(row => row.Interval));
        Assert.All(aggregates, row => Assert.Equal(115m, row.AverageInstantBuyPrice));

        // Identical source quotes are deduplicated and newer aggregates replace their buckets.
        Host.AggregatePrice = 118;
        var next = await Host.IngestAsync();
        Assert.Equal(0, next.SnapshotsInserted);
        Assert.Equal(2, next.AggregatesAffected);
        Assert.Equal(2, await db.MarketCollectionBatches.CountAsync());
        Assert.Equal(1, await db.MarketPriceSnapshots.CountAsync());
        var refreshed = await db.MarketPriceAggregates.AsNoTracking().ToListAsync();
        Assert.Equal(2, refreshed.Count);
        Assert.All(refreshed, row => Assert.Equal(118m, row.AverageInstantBuyPrice));
    }

    [Fact]
    public async Task RepeatedSnapshotFaultsLeaveNoPartialRowsAndSameScopeCanRetry()
    {
        Host.Configuration[IngestionHost.FaultKey] = "true";
        await using var scope = Host.Services.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<MarketIngestionService>();
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => service.IngestAsync());
            Assert.Contains("Simulated market ingestion failure", failure.Message);
            await AssertNoCollectionAsync();
        }

        Assert.Equal(3, Host.Logs.Warnings.Count(log => log.Message.StartsWith("Simulating market")));
        Host.Configuration[IngestionHost.FaultKey] = "false";
        var result = await service.IngestAsync();
        Assert.Equal(1, result.SnapshotsInserted);
        Assert.Equal(2, result.AggregatesAffected);
        await using var db = Host.CreateContext();
        Assert.Equal(CollectionStatus.Completed, (await db.MarketCollectionBatches.SingleAsync()).Status);
        Assert.Equal(1, await db.MarketPriceSnapshots.CountAsync());
        Assert.Equal(2, await db.MarketPriceAggregates.CountAsync());
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    public async Task SimulationIsIgnoredOutsideDevelopment(string environment)
    {
        Host.Environment.EnvironmentName = environment;
        const string prefix = "MARKET_INGESTION_GUARD_TEST_";
        const string variable = prefix + "MarketCollector__SimulateFailureAfterSnapshots";
        var previous = Environment.GetEnvironmentVariable(variable);
        try
        {
            Environment.SetEnvironmentVariable(variable, "true");
            Host.Configuration.AddEnvironmentVariables(prefix);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, previous);
        }

        Assert.True(Host.Configuration.GetValue<bool>(IngestionHost.FaultKey));
        var result = await Host.IngestAsync();
        Assert.Equal(1, result.SnapshotsInserted);
        Assert.Equal(2, result.AggregatesAffected);
        Assert.DoesNotContain(Host.Logs.Warnings, log => log.Message.StartsWith("Simulating market"));
    }

    [Fact]
    public async Task FailedCollectionLoggingCannotMaskOriginalFailure()
    {
        Host.Configuration[IngestionHost.FaultKey] = "true";
        Host.Logs.BeforeLog = message =>
        {
            if (message.StartsWith("Simulating market") || message.StartsWith("Market collection transaction"))
                throw new InvalidOperationException("Test logging provider failed.");
        };

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => Host.IngestAsync());
        Assert.StartsWith("Simulated market ingestion failure", failure.Message);
        await AssertNoCollectionAsync();
    }

    [Fact]
    public async Task CancellationAndLoggingFailureAfterCommitPreserveSuccess()
    {
        using var cancellation = new CancellationTokenSource();
        Host.Logs.BeforeLog = message =>
        {
            if (message.StartsWith("GE ingestion "))
            {
                cancellation.Cancel();
                throw new InvalidOperationException("Test logging provider failed.");
            }
        };

        await using var scope = Host.Services.CreateAsyncScope();
        var ingestion = scope.ServiceProvider.GetRequiredService<MarketIngestionService>();
        var result = await ingestion.IngestAsync(cancellation.Token);
        Assert.True(cancellation.IsCancellationRequested);
        await using var db = Host.CreateContext();
        var batch = await db.MarketCollectionBatches.SingleAsync();
        Assert.Equal(result.CollectionBatchId, batch.Id);
        Assert.Equal(CollectionStatus.Completed, batch.Status);
    }

    [Fact]
    public async Task AggregateFailureRollsBackEarlierAggregateUpdateAndNewSnapshot()
    {
        var initial = await Host.IngestAsync();
        await using var db = Host.CreateContext();
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TRIGGER fail_hourly_update BEFORE UPDATE ON MarketPriceAggregates
            WHEN NEW.Interval = 60
            BEGIN
                SELECT CASE
                    WHEN (SELECT count(*) FROM MarketPriceSnapshots) = 2
                         AND (SELECT AverageInstantBuyPrice FROM MarketPriceAggregates
                              WHERE Interval = 5) = '118.0'
                    THEN RAISE(ABORT, 'hourly aggregate fault after earlier writes')
                    ELSE RAISE(ABORT, 'earlier writes were missing')
                END;
            END;
            """);
        Host.Price++;
        Host.AggregatePrice = 118;
        var failure = await Assert.ThrowsAsync<SqliteException>(() => Host.IngestAsync());
        Assert.Contains("hourly aggregate fault after earlier writes", failure.Message);

        Assert.Equal(initial.CollectionBatchId, (await db.MarketCollectionBatches.SingleAsync()).Id);
        Assert.Equal(120, (await db.MarketPriceSnapshots.SingleAsync()).InstantBuyPrice);
        var aggregates = await db.MarketPriceAggregates.ToListAsync();
        Assert.Equal(2, aggregates.Count);
        Assert.All(aggregates, row => Assert.Equal(115m, row.AverageInstantBuyPrice));

        await db.Database.ExecuteSqlRawAsync("DROP TRIGGER fail_hourly_update;");
        var retry = await Host.IngestAsync();
        Assert.Equal(1, retry.SnapshotsInserted);
        Assert.Equal(2, retry.AggregatesAffected);
    }

    [Fact]
    public async Task CancellationDuringAggregateWritesRollsBackCollection()
    {
        using var cancellation = new CancellationTokenSource();
        await using var scope = Host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MarketDbContext>();
        await db.Database.OpenConnectionAsync();
        var connection = (SqliteConnection)db.Database.GetDbConnection();
        connection.CreateFunction("cancel_collection", () =>
        {
            cancellation.Cancel();
            return 0;
        });
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TRIGGER cancel_during_aggregate AFTER INSERT ON MarketPriceAggregates
            WHEN NEW.Interval = 5
            BEGIN
                SELECT cancel_collection();
            END;
            """);

        var service = scope.ServiceProvider.GetRequiredService<MarketIngestionService>();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.IngestAsync(cancellation.Token));
        await AssertNoCollectionAsync();
        await db.Database.ExecuteSqlRawAsync("DROP TRIGGER cancel_during_aggregate;");
        Assert.Equal(1, (await service.IngestAsync()).SnapshotsInserted);
    }

    [Fact]
    public async Task DatabaseRejectsDuplicateSnapshotAndAggregateKeys()
    {
        await Host.IngestAsync();
        await using var db = Host.CreateContext();
        var snapshot = await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlRawAsync("""
            INSERT INTO MarketPriceSnapshots (MarketItemId, CollectionBatchId, CollectedAtUtc)
            SELECT MarketItemId, CollectionBatchId, CollectedAtUtc FROM MarketPriceSnapshots;
            """));
        var aggregate = await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlRawAsync("""
            INSERT INTO MarketPriceAggregates (MarketItemId, Interval, BucketStartUtc,
                InstantBuyVolume, InstantSellVolume, CollectedAtUtc)
            SELECT MarketItemId, Interval, BucketStartUtc,
                InstantBuyVolume, InstantSellVolume, CollectedAtUtc FROM MarketPriceAggregates
            WHERE Interval = 5;
            """));
        Assert.Equal(2067, snapshot.SqliteExtendedErrorCode);
        Assert.Equal(2067, aggregate.SqliteExtendedErrorCode);
    }

    [Fact]
    public async Task StartupReportsOnlyOldRunningBatchesAndPreservesTheirObservations()
    {
        var now = DateTime.UtcNow;
        var historicalStart = now.AddDays(-10);
        await using (var db = Host.CreateContext())
        {
            db.MarketItems.Add(new MarketItem { Id = 1, Name = "Historical item" });
            db.MarketCollectionBatches.AddRange(
                new MarketCollectionBatch { Id = 2525, StartedAtUtc = historicalStart },
                new MarketCollectionBatch { Id = 2526, StartedAtUtc = now.AddMinutes(-2) },
                new MarketCollectionBatch
                {
                    Id = 2527, StartedAtUtc = historicalStart, Status = CollectionStatus.Completed
                });
            db.MarketPriceSnapshots.Add(new MarketPriceSnapshot
            {
                MarketItemId = 1, CollectionBatchId = 2525, CollectedAtUtc = historicalStart,
                InstantBuyPrice = 80
            });
            await db.SaveChangesAsync();
        }

        await Host.InitializeAsync();
        var warning = Assert.Single(Host.Logs.Warnings, log => log.Message.StartsWith("Potentially abandoned"));
        Assert.Equal(2525L, warning.Fields["BatchId"]);
        var loggedStart = Assert.IsType<DateTime>(warning.Fields["StartedAtUtc"]);
        Assert.Equal(historicalStart, loggedStart);
        Assert.Equal(DateTimeKind.Utc, loggedStart.Kind);
        Assert.Equal(1L, warning.Fields["SnapshotCount"]);

        var startupWarningAttempted = false;
        Host.Logs.BeforeLog = message =>
        {
            if (message.StartsWith("Potentially abandoned"))
            {
                startupWarningAttempted = true;
                throw new InvalidOperationException("Test logging provider failed.");
            }
        };
        await Host.InitializeAsync();
        Assert.True(startupWarningAttempted);
        Host.Logs.BeforeLog = null;

        Host.Configuration[IngestionHost.FaultKey] = "true";
        await Assert.ThrowsAsync<InvalidOperationException>(() => Host.IngestAsync());
        Host.Configuration[IngestionHost.FaultKey] = "false";
        await Host.IngestAsync();

        await using var verification = Host.CreateContext();
        var historical = await verification.MarketCollectionBatches.FindAsync(2525L);
        Assert.Equal(CollectionStatus.Running, historical!.Status);
        Assert.Equal(historicalStart, historical.StartedAtUtc);
        Assert.Null(historical.CompletedAtUtc);
        Assert.Null(historical.ErrorMessage);
        Assert.Equal(4, await verification.MarketCollectionBatches.CountAsync());
        Assert.Equal(80, (await verification.MarketPriceSnapshots
            .SingleAsync(row => row.CollectionBatchId == 2525)).InstantBuyPrice);
    }

    [Fact]
    public async Task ArchiveDevelopmentGateAndDestructiveRetentionGuardRemainInEffect()
    {
        Host.Environment.EnvironmentName = Environments.Production;
        await Host.IngestAsync();
        await using var scope = Host.Services.CreateAsyncScope();
        var archive = ActivatorUtilities.CreateInstance<DevArchiveController>(scope.ServiceProvider);
        Assert.IsType<NotFoundResult>(await archive.GetStatus(CancellationToken.None));

        var retention = scope.ServiceProvider.GetRequiredService<MarketRetentionService>();
        await retention.RunAsync();
        var enabled = new MarketRetentionService(
            scope.ServiceProvider.GetRequiredService<IDbContextFactory<MarketDbContext>>(),
            scope.ServiceProvider.GetRequiredService<DatabaseWriteCoordinator>(),
            Microsoft.Extensions.Options.Options.Create(
                new MarketStorageOptions { EnableDestructiveRetention = true }),
            NullLogger<MarketRetentionService>.Instance);
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => enabled.RunAsync());
        Assert.Contains("Destructive retention is prohibited", failure.Message);
        await using var db = Host.CreateContext();
        Assert.Equal(1, await db.MarketCollectionBatches.CountAsync());
        Assert.Equal(1, await db.MarketPriceSnapshots.CountAsync());
        Assert.Equal(2, await db.MarketPriceAggregates.CountAsync());
    }

    [Fact]
    public async Task KillingCollectorDuringAggregateInsertLeavesNoPartialCollection()
    {
        await using (var setup = Host.CreateContext())
            await setup.Database.ExecuteSqlRawAsync("""
                CREATE TABLE CrashTestSpillProbe (Payload BLOB NOT NULL);
                """);

        using var child = StartCrashTestProcess("--pause-collection");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            Assert.Equal(IngestionHost.CrashMarker, await child.StandardOutput.ReadLineAsync(timeout.Token));
            // The small fixture's committed writes cannot account for this WAL growth.
            Assert.True(new FileInfo(_fixture.DatabasePath + "-wal").Length > 512 * 1024,
                "Expected uncommitted pages to spill into the WAL before killing the collector.");
            Assert.False(child.HasExited);
            child.Kill();
        }
        finally
        {
            if (!child.HasExited)
                child.Kill();
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
        Assert.NotEqual(0, child.ExitCode);
        Assert.True(new FileInfo(_fixture.DatabasePath + "-wal").Length > 512 * 1024);

        // The fixture disables connection pooling and the parent has closed its
        // setup context. Only the newly launched process may open the database.
        using (var recovery = StartCrashTestProcess("--recover-collection"))
        {
            var stderr = recovery.StandardError.ReadToEndAsync();
            try
            {
                await recovery.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            }
            finally
            {
                if (!recovery.HasExited)
                {
                    recovery.Kill();
                    await recovery.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                }
            }
            Assert.True(recovery.ExitCode == 0, await stderr);
        }

        await using var reopened = Host.CreateContext();
        var batch = await reopened.MarketCollectionBatches.SingleAsync();
        Assert.Equal(CollectionStatus.Completed, batch.Status);
        Assert.Equal(1, await reopened.MarketPriceSnapshots.CountAsync());
        Assert.Equal(2, await reopened.MarketPriceAggregates.CountAsync());
    }

    private Process StartCrashTestProcess(string operation)
    {
        var start = new ProcessStartInfo(System.Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = operation == "--recover-collection",
            UseShellExecute = false,
            CreateNoWindow = true
        };
        start.ArgumentList.Add(typeof(MarketIngestionTests).Assembly.Location);
        start.ArgumentList.Add(operation);
        start.ArgumentList.Add(_fixture.DatabasePath);
        return Process.Start(start)!;
    }

    private async Task AssertNoCollectionAsync()
    {
        await using var db = Host.CreateContext();
        Assert.Equal(0, await db.MarketCollectionBatches.CountAsync());
        Assert.Equal(0, await db.MarketPriceSnapshots.CountAsync());
        Assert.Equal(0, await db.MarketPriceAggregates.CountAsync());
        Assert.Equal(1, await db.MarketItems.CountAsync());
    }
}
