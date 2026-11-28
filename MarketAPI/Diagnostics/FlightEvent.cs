using System.Reflection;
using System.Text.Json.Serialization;
using MarketAPI.Services;

namespace MarketAPI.Diagnostics;

[JsonConverter(typeof(JsonStringEnumConverter<FlightEventKind>))]
public enum FlightEventKind
{
    Startup = 1000,
    PreviousInstance = 1001,
    GracefulShutdown = 1002,
    StartupFailed = 1003,
    FatalManagedException = 1004,
    CollectionStarted = 1010,
    CollectionSucceeded = 1011,
    CollectionFailed = 1012,
    CollectionCanceled = 1013,
    CollectorHistoryReadFailed = 1014,
    BackupVerified = 1020,
    BackupFailed = 1021,
    SqliteMaintenance = 1030
}

public sealed record ApplicationInstance(Guid InstanceId, int ProcessId, DateTimeOffset StartupUtc, string? Version)
{
    public static ApplicationInstance Create(TimeProvider clock) =>
        new(Guid.NewGuid(), Environment.ProcessId, clock.GetUtcNow(),
            typeof(ApplicationInstance).Assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);
}

public sealed record CollectionDetails(
    long AttemptId, DateTimeOffset StartedUtc, long? BatchId = null, long? DurationMs = null,
    int? SnapshotsInserted = null, int? AggregateWrites = null, int? ConsecutiveFailures = null,
    DateTimeOffset? LastSuccessUtc = null, DateTimeOffset? CompletedUtc = null);

public sealed record PreviousInstanceDetails(
    Guid InstanceId, DateTimeOffset StartupUtc, string Assessment, FlightEventKind LastEvent,
    DateTimeOffset LastEventUtc, FlightEventKind? LastLifecycleEvent, DateTimeOffset? LastSuccessUtc,
    bool IncompleteRecords);

public sealed record FlightEvent(
    FlightEventKind Event, DateTimeOffset TimestampUtc, ApplicationInstance Instance,
    string? Operation = null, DiagnosticError? Error = null, CollectionDetails? Collection = null,
    PreviousInstanceDetails? Previous = null, long? DroppedEvents = null,
    SqliteMaintenanceOutcome? Maintenance = null);

public sealed record BackupEvidence(
    DateTimeOffset? LastVerifiedUtc = null, DateTimeOffset? LastAttemptUtc = null,
    string? LastAttemptStatus = null, DiagnosticError? LastError = null);
