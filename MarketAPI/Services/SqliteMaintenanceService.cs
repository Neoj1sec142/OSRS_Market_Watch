using MarketAPI.Data;
using MarketAPI.Diagnostics;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace MarketAPI.Services;

public sealed class SqliteMaintenanceOptions
{
    public bool EnablePassiveCheckpoint { get; set; }
    public bool EnableIncrementalVacuum { get; set; }
    public int IntervalMinutes { get; set; } = 60;
    public int MaxVacuumPages { get; set; } = 64;
    public int MinFreePages { get; set; } = 128;
    public long MaxWalBytes { get; set; } = 8 * 1024 * 1024;
    public long MinAvailableDiskBytes { get; set; } = 512 * 1024 * 1024;
    public bool Enabled => EnablePassiveCheckpoint || EnableIncrementalVacuum;
}

public sealed record SqliteStorageMetrics(
    long DatabaseBytes, long WalBytes, long PageCount, long FreePages, long PageSizeBytes,
    double FreePagePercentage, string AutoVacuumMode, long ApproximateReclaimableBytes, string JournalMode);

public sealed record SqliteCheckpointResult(long Busy, long WalFrames, long CheckpointedFrames)
{
    public bool Complete => Busy == 0 && WalFrames >= 0 && WalFrames == CheckpointedFrames;
}

public sealed record SqliteMaintenanceOutcome(
    DateTimeOffset CompletedUtc, string Status, string Reason, SqliteCheckpointResult? Checkpoint = null,
    int RequestedVacuumPages = 0, long ReclaimedPages = 0, DiagnosticError? Error = null);

public sealed record SqliteStorageStatus(
    SqliteStorageMetrics? Metrics, SqliteMaintenanceOutcome? LastMaintenance, DiagnosticError? Error = null);

public sealed class SqliteMaintenanceService(
    IDbContextFactory<MarketDbContext> factory, DatabaseWriteCoordinator coordinator,
    IOptions<SqliteMaintenanceOptions> options, OperationalMonitor diagnostics, TimeProvider clock,
    FlightRecorder recorder)
{
    private SqliteMaintenanceOutcome? _lastMaintenance;
    private SqliteMaintenanceOutcome? LastMaintenance =>
        Volatile.Read(ref _lastMaintenance) ?? recorder.LastRecordedMaintenance;

    public async Task<SqliteStorageStatus> GetStorageStatusAsync(CancellationToken ct = default)
    {
        try
        {
            var database = await GetDatabaseAsync(ct);
            await using var connection = new SqliteConnection(database.ToString());
            await connection.OpenAsync(ct);
            var metrics = await ReadMetricsAsync(connection, database.DataSource, ct);
            return new(metrics, LastMaintenance);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            var error = DiagnosticError.Classify(ex, ct);
            diagnostics.ObserveDatabaseError(error);
            return new(null, LastMaintenance, error);
        }
    }

    public async Task<SqliteMaintenanceOutcome> RunOnceAsync(CancellationToken ct = default)
    {
        const string preflight = "InspectMaintenanceSafety";
        var operation = preflight;
        SqliteCheckpointResult? checkpoint = null;
        var requestedPages = 0;
        SqliteMaintenanceOutcome outcome;
        try
        {
            var settings = options.Value;
            if (!settings.Enabled)
                return Skipped("Disabled");

            outcome = await coordinator.TryExecuteAsync(async token =>
            {
                var collector = diagnostics.GetCollectorHealth();
                if (collector.State == "Collecting")
                    return Skipped("CollectorBusy");
                if (diagnostics.DatabaseCorruptionObserved)
                    return Skipped("CorruptionPreviouslyObserved");
                if (collector.Status is not ("Healthy" or "Disabled"))
                    return Skipped("CollectorNotHealthy");

                var database = await GetDatabaseAsync(token);
                if (new DriveInfo(Path.GetDirectoryName(database.DataSource)!).AvailableFreeSpace <
                    Math.Max(16L * 1024 * 1024, settings.MinAvailableDiskBytes))
                    return Skipped("InsufficientDiskSpace");

                var walLimit = Math.Clamp(settings.MaxWalBytes, 64L * 1024, 64L * 1024 * 1024);
                if (WalBytes(database.DataSource) > walLimit)
                    return Skipped("WalOverLimit");

                SqliteStorageMetrics metrics;
                await using (var probe = new SqliteConnection(database.ToString()))
                {
                    await probe.OpenAsync(token);
                    await using var schema = probe.CreateCommand();
                    schema.CommandText = "SELECT 1 FROM MarketCollectionBatches LIMIT 1;";
                    await schema.ExecuteScalarAsync(token);
                    metrics = await ReadMetricsAsync(probe, database.DataSource, token);
                }

                if (!string.Equals(metrics.JournalMode, "wal", StringComparison.OrdinalIgnoreCase))
                    return Skipped("DatabaseNotInWalMode");
                if (metrics.WalBytes > walLimit)
                    return Skipped("WalOverLimit");

                var vacuumSkip = !settings.EnableIncrementalVacuum ? "VacuumDisabled"
                    : metrics.AutoVacuumMode != "Incremental" ? "RequiresIncrementalLayout"
                    : metrics.FreePages < Math.Max(1, settings.MinFreePages) ? "InsufficientFreePages" : null;
                if (vacuumSkip != null && (!settings.EnablePassiveCheckpoint || metrics.WalBytes == 0))
                    return Skipped(vacuumSkip == "VacuumDisabled" ? "WalEmpty" : vacuumSkip);

                database.Mode = SqliteOpenMode.ReadWrite;
                await using var connection = new SqliteConnection(database.ToString());
                await connection.OpenAsync(token);

                operation = "PassiveCheckpoint";
                checkpoint = await PassiveCheckpointAsync(connection, token);
                if (!checkpoint.Complete)
                    return new(clock.GetUtcNow(), "Deferred", "WalNotFullyCheckpointed", checkpoint);
                if (vacuumSkip != null)
                    return new(clock.GetUtcNow(), "Completed", vacuumSkip, checkpoint);

                operation = "IncrementalVacuum";
                requestedPages = (int)Math.Min(metrics.FreePages, Math.Clamp(settings.MaxVacuumPages, 1, 256));
                await using var vacuum = connection.CreateCommand();
                vacuum.CommandText = FormattableString.Invariant($"PRAGMA main.incremental_vacuum({requestedPages});");
                await using (var progress = await vacuum.ExecuteReaderAsync(token))
                {
                    // SQLite returns a row for each step. Finish the statement before measuring.
                    while (await progress.ReadAsync(token))
                        token.ThrowIfCancellationRequested();
                }

                operation = "MeasureVacuumResult";
                var after = await ReadMetricsAsync(connection, database.DataSource, token);
                return new(clock.GetUtcNow(), "Completed", "IncrementalVacuum", checkpoint,
                    requestedPages, Math.Max(0, metrics.PageCount - after.PageCount));
            }, ct) ?? Skipped("WriterBusy");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            outcome = new(clock.GetUtcNow(), "Failed", operation, checkpoint, requestedPages,
                Error: DiagnosticError.Classify(ex, ct));
        }

        if (outcome.Error != null)
            diagnostics.ObserveDatabaseError(outcome.Error);
        Volatile.Write(ref _lastMaintenance, outcome);
        diagnostics.ReportMaintenance(outcome);
        return outcome;
    }

    private SqliteMaintenanceOutcome Skipped(string reason) => new(clock.GetUtcNow(), "Skipped", reason);

    private async Task<SqliteConnectionStringBuilder> GetDatabaseAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var builder = new SqliteConnectionStringBuilder(db.Database.GetConnectionString())
        {
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
            DefaultTimeout = 1
        };
        if (string.IsNullOrWhiteSpace(builder.DataSource) || builder.DataSource == ":memory:" ||
            builder.DataSource.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Storage operations require a normal file-backed database path.");
        builder.DataSource = Path.GetFullPath(builder.DataSource);
        return builder;
    }

    private static async Task<SqliteStorageMetrics> ReadMetricsAsync(
        SqliteConnection connection, string path, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT page_count, freelist_count, page_size, auto_vacuum, journal_mode
            FROM pragma_page_count(), pragma_freelist_count(), pragma_page_size(),
                 pragma_auto_vacuum(), pragma_journal_mode();
            """;
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            throw new InvalidOperationException("SQLite storage metrics unavailable.");
        var pages = reader.GetInt64(0);
        var free = reader.GetInt64(1);
        var pageSize = reader.GetInt64(2);
        var mode = reader.GetInt64(3) switch
        {
            0 => "None",
            1 => "Full",
            2 => "Incremental",
            _ => "Unknown"
        };
        return new(new FileInfo(path).Length, WalBytes(path), pages, free, pageSize,
            pages > 0 ? 100d * free / pages : 0d, mode, free * pageSize, reader.GetString(4));
    }

    private static long WalBytes(string path)
    {
        try
        {
            return new FileInfo(path + "-wal").Length;
        }
        catch (FileNotFoundException)
        {
            return 0;
        }
    }

    private static async Task<SqliteCheckpointResult> PassiveCheckpointAsync(SqliteConnection connection, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA main.wal_checkpoint(PASSIVE);";
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            throw new InvalidOperationException("SQLite checkpoint result unavailable.");
        return new(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2));
    }
}

public sealed class SqliteMaintenanceWorker(
    SqliteMaintenanceService maintenance, IOptions<SqliteMaintenanceOptions> options) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        SqliteMaintenanceOptions settings;
        try
        {
            settings = options.Value;
        }
        catch (Exception)
        {
            // RunOnce classifies and records invalid settings without faulting the host.
            await maintenance.RunOnceAsync(stoppingToken);
            return;
        }
        if (!settings.Enabled)
            return;

        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(Math.Clamp(settings.IntervalMinutes, 5, 1440)));
        while (await timer.WaitForNextTickAsync(stoppingToken))
            await maintenance.RunOnceAsync(stoppingToken);
    }
}
