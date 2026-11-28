using System.Diagnostics;
using MarketAPI.Data;
using MarketAPI.Enums;
using MarketAPI.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace MarketAPI.Diagnostics;

public sealed record CollectorHealth(
    string Status, string State, DateTimeOffset? LastSuccessUtc, double? SecondsSinceLastSuccess,
    int ConsecutiveFailures, string? LastErrorCategory, DateTimeOffset? LastErrorUtc);

internal sealed class CollectionAttempt(long id, DateTimeOffset startedUtc)
{
    private readonly long _startTicks = Stopwatch.GetTimestamp();
    public long Id { get; } = id;
    public DateTimeOffset StartedUtc { get; } = startedUtc;
    public long? BatchId { get; set; }
    public string Operation { get; set; } = "ReadKnownItems";
    public long ElapsedMs => (long)Stopwatch.GetElapsedTime(_startTicks).TotalMilliseconds;
}

public sealed class OperationalMonitor(
    FlightRecorder recorder, TimeProvider clock, IOptions<MarketCollectorOptions> options,
    ILogger<OperationalMonitor> logger)
{
    private readonly object _gate = new();
    private long _nextAttempt;
    private int _activeAttempts;
    private bool _initialized;
    private int _consecutiveFailures;
    private DateTimeOffset? _lastSuccess;
    private string? _lastError;
    private DateTimeOffset? _lastErrorUtc;
    private int _databaseCorruptionObserved;

    public bool DatabaseCorruptionObserved => Volatile.Read(ref _databaseCorruptionObserved) != 0;

    public void ObserveDatabaseError(DiagnosticError error)
    {
        if (error.Category == "SqliteCorruption")
            Volatile.Write(ref _databaseCorruptionObserved, 1);
    }

    internal CollectionAttempt StartCollection()
    {
        var entry = recorder.NewEvent(FlightEventKind.CollectionStarted);
        CollectionAttempt attempt;
        CollectionDetails details;
        lock (_gate)
        {
            attempt = new(++_nextAttempt, entry.TimestampUtc);
            _activeAttempts++;
            details = new(attempt.Id, attempt.StartedUtc,
                ConsecutiveFailures: _consecutiveFailures, LastSuccessUtc: _lastSuccess);
        }
        Publish(entry with { Operation = attempt.Operation, Collection = details });
        return attempt;
    }

    internal void FinishCollection(
        CollectionAttempt attempt, MarketIngestionResult? result, Exception? exception,
        CancellationToken cancellation)
    {
        var canceled = exception is OperationCanceledException && cancellation.IsCancellationRequested;
        var kind = result != null ? FlightEventKind.CollectionSucceeded
            : canceled ? FlightEventKind.CollectionCanceled : FlightEventKind.CollectionFailed;
        var entry = recorder.NewEvent(kind);
        var completed = result == null ? entry.TimestampUtc : new DateTimeOffset(result.CompletedAtUtc, TimeSpan.Zero);
        var error = exception == null ? null : DiagnosticError.Classify(exception, cancellation);
        if (error != null)
            ObserveDatabaseError(error);
        CollectionDetails details;
        lock (_gate)
        {
            _activeAttempts--;
            if (result != null)
            {
                _initialized = true;
                if (!(_lastSuccess >= completed))
                    _lastSuccess = completed;
                _consecutiveFailures = 0;
            }
            else if (!canceled)
            {
                _consecutiveFailures++;
                _lastError = error?.Category;
                _lastErrorUtc = entry.TimestampUtc;
            }

            details = new(attempt.Id, attempt.StartedUtc, result?.CollectionBatchId ?? attempt.BatchId,
                attempt.ElapsedMs, result?.SnapshotsInserted, result?.AggregatesAffected,
                _consecutiveFailures, _lastSuccess, completed);
        }

        Publish(entry with { Operation = result == null ? attempt.Operation : "CommitCollection",
            Error = error, Collection = details });
    }

    public async Task VerifyPriorCollectionAsync(
        IDbContextFactory<MarketDbContext> factory, CancellationToken ct = default)
    {
        DateTimeOffset? verified = null;
        try
        {
            await using var db = await factory.CreateDbContextAsync(ct);
            db.Database.SetCommandTimeout(2);
            var completed = await db.MarketCollectionBatches.AsNoTracking()
                .Where(batch => batch.Status == CollectionStatus.Completed && batch.CompletedAtUtc != null)
                .OrderByDescending(batch => batch.Id)
                .Select(batch => batch.CompletedAtUtc)
                .FirstOrDefaultAsync(ct);
            if (completed is { } value && value <= clock.GetUtcNow().UtcDateTime)
                verified = new(DateTime.SpecifyKind(value, DateTimeKind.Utc));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            var error = DiagnosticError.Classify(ex, ct);
            ObserveDatabaseError(error);
            Publish(recorder.NewEvent(FlightEventKind.CollectorHistoryReadFailed) with
            {
                Operation = "ReadLatestCompletedBatch", Error = error
            });
        }

        lock (_gate)
        {
            _initialized = true;
            if (verified != null && !(_lastSuccess >= verified))
                _lastSuccess = verified;
        }
    }

    public CollectorHealth GetCollectorHealth()
    {
        var settings = options.Value;
        var interval = Math.Clamp(settings.IntervalMinutes, 1, 1440);
        var degradedAfter = Math.Clamp(settings.DegradedAfterMinutes ?? interval * 2, 1, 14400);
        var unhealthyAfter = Math.Clamp(settings.UnhealthyAfterMinutes ?? interval * 4, degradedAfter + 1, 28800);

        lock (_gate)
        {
            var age = clock.GetUtcNow() - _lastSuccess;
            if (age < TimeSpan.Zero)
                age = null; // A clock correction can temporarily invalidate the freshness calculation.
            var status = !settings.Enabled ? "Disabled"
                : _consecutiveFailures >= 3 || age >= TimeSpan.FromMinutes(unhealthyAfter) ? "Unhealthy"
                : _consecutiveFailures > 0 || age >= TimeSpan.FromMinutes(degradedAfter) ? "Degraded"
                : age == null ? "Unknown" : "Healthy";
            var state = !settings.Enabled ? "Disabled" : _activeAttempts > 0 ? "Collecting"
                : !_initialized ? "Initializing" : "Waiting";
            return new(status, state, _lastSuccess, age?.TotalSeconds,
                _consecutiveFailures, _lastError, _lastErrorUtc);
        }
    }

    public void RecordFailure(FlightEventKind kind, string operation, Exception exception,
        CancellationToken ct = default, bool critical = false) =>
        Publish(recorder.NewEvent(kind) with { Operation = operation, Error = DiagnosticError.Classify(exception, ct) },
            critical);

    public void BackupVerified() =>
        Publish(recorder.NewEvent(FlightEventKind.BackupVerified) with { Operation = "VerifyDevelopmentWorkingBackup" });

    public void ReportPreviousInstance()
    {
        if (recorder.Previous is { } previous)
            Log(recorder.NewEvent(FlightEventKind.PreviousInstance) with { Previous = previous });
    }

    public void ReportLifecycle(FlightEventKind kind) => Log(recorder.NewEvent(kind));

    public void ReportMaintenance(SqliteMaintenanceOutcome outcome) =>
        Publish(recorder.NewEvent(FlightEventKind.SqliteMaintenance) with
        {
            Operation = outcome.Reason, Error = outcome.Error, Maintenance = outcome
        });

    private void Publish(FlightEvent entry, bool critical = false)
    {
        if (critical)
            recorder.RecordCritical(entry);
        else
            recorder.Record(entry);
        Log(entry);
    }

    private void Log(FlightEvent entry)
    {
        try
        {
            var level = entry.Error is { Category: not "Cancellation" } ? LogLevel.Error : LogLevel.Information;
            var id = new EventId((int)entry.Event, entry.Event.ToString());
            var instance = entry.Instance;
            var error = entry.Error;
            if (entry.Collection is { } collection)
            {
                logger.Log(level, id,
                    "{Event} instance {InstanceId} PID {ProcessId} started {StartupUtc:O} build {BuildVersion}. " +
                    "Attempt {AttemptId} started {AttemptStartedUtc:O} finished {AttemptCompletedUtc:O}. " +
                    "Operation {Operation}, batch {BatchId}, duration {DurationMs} ms, snapshots {Snapshots}, aggregates {Aggregates}, " +
                    "consecutive failures {ConsecutiveFailures}, last success {LastSuccessUtc:O}. " +
                    "Error {ErrorCategory} ({ExceptionType}), SQLite {SqliteCode}/{SqliteExtendedCode}.",
                    entry.Event, instance.InstanceId, instance.ProcessId, instance.StartupUtc, instance.Version,
                    collection.AttemptId, collection.StartedUtc, collection.CompletedUtc, entry.Operation, collection.BatchId,
                    collection.DurationMs, collection.SnapshotsInserted, collection.AggregateWrites,
                    collection.ConsecutiveFailures, collection.LastSuccessUtc, error?.Category, error?.ExceptionType,
                    error?.SqliteCode, error?.SqliteExtendedCode);
            }
            else if (entry.Previous is { } previous)
            {
                logger.Log(level, id,
                    "{Event} instance {InstanceId}. Previous instance {PreviousInstanceId} assessment {PreviousAssessment}. " +
                    "Last event {PreviousLastEvent} at {PreviousLastEventUtc:O}, lifecycle {PreviousLastLifecycleEvent}, " +
                    "last success {LastSuccessUtc:O}, incomplete records {IncompleteRecords}.",
                    entry.Event, instance.InstanceId, previous.InstanceId, previous.Assessment, previous.LastEvent,
                    previous.LastEventUtc, previous.LastLifecycleEvent, previous.LastSuccessUtc, previous.IncompleteRecords);
            }
            else if (entry.Maintenance is { } maintenance)
            {
                logger.Log(level, id,
                    "{Event} instance {InstanceId} at {CompletedUtc:O}. Status {Status}, reason {Reason}, " +
                    "busy {Busy}, WAL frames {WalFrames}, checkpointed {CheckpointedFrames}, requested pages {RequestedPages}, " +
                    "reclaimed pages {ReclaimedPages}, error {ErrorCategory}, SQLite {SqliteCode}/{SqliteExtendedCode}.",
                    entry.Event, instance.InstanceId, maintenance.CompletedUtc, maintenance.Status, maintenance.Reason,
                    maintenance.Checkpoint?.Busy, maintenance.Checkpoint?.WalFrames, maintenance.Checkpoint?.CheckpointedFrames,
                    maintenance.RequestedVacuumPages, maintenance.ReclaimedPages, error?.Category,
                    error?.SqliteCode, error?.SqliteExtendedCode);
            }
            else
            {
                logger.Log(level, id,
                    "{Event} at {EventUtc:O} instance {InstanceId} PID {ProcessId} started {StartupUtc:O} build {BuildVersion}. " +
                    "Operation {Operation}, error {ErrorCategory} ({ExceptionType}), SQLite {SqliteCode}/{SqliteExtendedCode}.",
                    entry.Event, entry.TimestampUtc, instance.InstanceId, instance.ProcessId, instance.StartupUtc, instance.Version,
                    entry.Operation, error?.Category, error?.ExceptionType, error?.SqliteCode, error?.SqliteExtendedCode);
            }
        }
        catch (Exception)
        {
            // A logging provider must not change the collection or startup outcome.
        }
    }
}
