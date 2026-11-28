using MarketAPI.Services;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;

namespace MarketAPI.Diagnostics;

public sealed class FlightRecorder(
    IConfiguration configuration, IHostEnvironment environment, TimeProvider clock,
    ILogger<FlightRecorder> logger) : IAsyncDisposable
{
    private const int MaxSegments = 12;
    private const int MaxSegmentBytes = 4 * 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly Channel<FlightEvent> _queue = Channel.CreateBounded<FlightEvent>(
        new BoundedChannelOptions(128)
        {
            FullMode = BoundedChannelFullMode.Wait,
            AllowSynchronousContinuations = false
        });
    private readonly object _diskGate = new();
    private readonly object _backupGate = new();
    private FileStream? _directoryLease;
    private string _directory = "";
    private int _segmentBytes;
    private int _segments;
    private Task? _pump;
    private readonly TaskCompletionSource _terminalFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _started;
    private int _stopped;
    private int _accepting;
    private int _terminal;
    private int _warned;
    private long _dropped;
    private BackupEvidence _backup = new();

    public ApplicationInstance Instance { get; } = ApplicationInstance.Create(clock);
    public PreviousInstanceDetails? Previous { get; private set; }
    public SqliteMaintenanceOutcome? LastRecordedMaintenance { get; private set; }
    public BackupEvidence Backup => Volatile.Read(ref _backup);

    public async Task StartAsync()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0)
            return;

        try
        {
            await Task.Run(Initialize).WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch (TimeoutException ex)
        {
            _ = Task.Run(() => WarnOnce(ex));
        }
    }

    private void Initialize()
    {
        lock (_diskGate)
        {
            if (Volatile.Read(ref _stopped) != 0)
                return;

            try
            {
                var options = configuration.GetSection("FlightRecorder");
                if (!options.GetValue("Enabled", true))
                    return;

                _directory = Path.GetFullPath(options["Directory"] ?? "logs/flight-recorder",
                    environment.ContentRootPath);
                _segmentBytes = Math.Clamp(options.GetValue("MaxFileBytes", 256 * 1024), 2048, MaxSegmentBytes);
                _segments = Math.Clamp(options.GetValue("FileCount", 4), 2, MaxSegments);
                Directory.CreateDirectory(_directory);
                _directoryLease = new FileStream(Path.Combine(_directory, "writer.lock"),
                    FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

                LoadBackupEvidence();
                Previous = ReadPreviousInstance();
                PruneOldSegments();
                Write(NewEvent(FlightEventKind.Startup), durable: true);
                if (Previous != null)
                    Write(NewEvent(FlightEventKind.PreviousInstance) with { Previous = Previous }, durable: true);
                if (Volatile.Read(ref _terminal) == 0 && Volatile.Read(ref _stopped) == 0)
                {
                    _pump = Task.Run(ConsumeAsync);
                    Volatile.Write(ref _accepting, 1);
                }
            }
            catch (Exception ex)
            {
                ReleaseLease();
                WarnOnce(ex);
            }
        }
    }

    public FlightEvent NewEvent(FlightEventKind kind) => new(kind, clock.GetUtcNow(), Instance);

    public void Record(FlightEvent entry)
    {
        if (entry.Event is FlightEventKind.BackupVerified or FlightEventKind.BackupFailed)
            UpdateBackupEvidence(entry);

        if (Volatile.Read(ref _accepting) != 0 && !_queue.Writer.TryWrite(entry))
            Interlocked.Increment(ref _dropped);
    }

    public void RecordCritical(FlightEvent entry)
    {
        if (Interlocked.Exchange(ref _terminal, 1) != 0)
            return;
        SealQueue();
        _ = Task.Run(() =>
        {
            try
            {
                lock (_diskGate)
                {
                    while (_queue.Reader.TryRead(out _))
                        Interlocked.Increment(ref _dropped);
                    if (_directoryLease != null)
                        TryWrite(entry, durable: true, warn: false);
                }
            }
            finally
            {
                _terminalFinished.TrySetResult();
            }
        });

        // Bound the fatal thread's wait even if the filesystem or writer is stalled.
        _terminalFinished.Task.Wait(TimeSpan.FromMilliseconds(500));
    }

    public async Task<bool> StopAsync(bool graceful)
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0)
            return false;

        SealQueue();
        try
        {
            return await Task.Run(() => FinishShutdownAsync(graceful)).WaitAsync(TimeSpan.FromSeconds(3));
        }
        catch (TimeoutException)
        {
            // The background writer retains ownership until outstanding I/O returns.
            return false;
        }
    }

    public async ValueTask DisposeAsync() => await StopAsync(graceful: false);

    private void SealQueue()
    {
        Volatile.Write(ref _accepting, 0);
        _queue.Writer.TryComplete();
    }

    private async Task<bool> FinishShutdownAsync(bool graceful)
    {
        if (_pump != null)
            await _pump;
        if (Volatile.Read(ref _terminal) != 0)
            await _terminalFinished.Task;

        lock (_diskGate)
        {
            if (_directoryLease == null)
                return false;
            var written = graceful && Volatile.Read(ref _terminal) == 0 &&
                TryWrite(NewEvent(FlightEventKind.GracefulShutdown), durable: true);
            ReleaseLease();
            return written;
        }
    }

    private async Task ConsumeAsync()
    {
        await foreach (var entry in _queue.Reader.ReadAllAsync())
        {
            lock (_diskGate)
            {
                if (Volatile.Read(ref _terminal) == 0)
                    TryWrite(entry, durable: false);
                else
                    Interlocked.Increment(ref _dropped);
            }
        }
    }

    private bool TryWrite(FlightEvent entry, bool durable, bool warn = true)
    {
        try
        {
            Write(entry, durable);
            if (entry.Event is FlightEventKind.BackupVerified or FlightEventKind.BackupFailed)
                SaveBackupEvidence();
            return true;
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _dropped);
            if (warn)
                WarnOnce(ex);
            return false;
        }
    }

    private void Write(FlightEvent entry, bool durable)
    {
        var dropped = Interlocked.Exchange(ref _dropped, 0);
        try
        {
            if (dropped > 0)
                entry = entry with { DroppedEvents = dropped };
            var bytes = JsonSerializer.SerializeToUtf8Bytes(entry, Json);
            if (bytes.Length + 1 > _segmentBytes)
                throw new InvalidDataException("Flight recorder event exceeds the segment limit.");

            var path = Segment(0);
            if (File.Exists(path) && new FileInfo(path).Length + bytes.Length + 2 > _segmentBytes)
            {
                for (var index = _segments - 1; index > 0; index--)
                {
                    var previousPath = Segment(index - 1);
                    if (File.Exists(previousPath))
                        File.Move(previousPath, Segment(index), overwrite: true);
                }
            }

            using var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
            if (stream.Length > 0)
            {
                stream.Seek(-1, SeekOrigin.End);
                if (stream.ReadByte() != '\n')
                    stream.WriteByte((byte)'\n');
            }
            stream.Write(bytes);
            stream.WriteByte((byte)'\n');
            stream.Flush(flushToDisk: durable);
        }
        catch
        {
            Interlocked.Add(ref _dropped, dropped);
            throw;
        }
    }

    private PreviousInstanceDetails? ReadPreviousInstance()
    {
        FlightEvent? latest = null;
        FlightEventKind? lifecycle = null;
        DateTimeOffset? lastSuccess = null;
        var incomplete = false;
        var incompleteTail = false;

        for (var index = MaxSegments - 1; index >= 0; index--)
        {
            var path = Segment(index);
            if (!File.Exists(path))
                continue;
            try
            {
                if (new FileInfo(path).Length > MaxSegmentBytes)
                {
                    incompleteTail = incomplete = true;
                    continue;
                }
                foreach (var line in File.ReadLines(path))
                {
                    FlightEvent? entry;
                    try
                    {
                        entry = JsonSerializer.Deserialize<FlightEvent>(line, Json);
                    }
                    catch (JsonException)
                    {
                        incompleteTail = incomplete = true;
                        continue;
                    }
                    if (entry == null || entry.Instance == null || entry.Instance.InstanceId == Guid.Empty ||
                        !Enum.IsDefined(entry.Event))
                    {
                        incompleteTail = incomplete = true;
                        continue;
                    }

                    if (entry.Event is FlightEventKind.BackupVerified or FlightEventKind.BackupFailed)
                        UpdateBackupEvidence(entry);
                    if (entry.Event == FlightEventKind.SqliteMaintenance && entry.Maintenance != null)
                        LastRecordedMaintenance = entry.Maintenance;
                    if (latest?.Instance.InstanceId != entry.Instance.InstanceId)
                    {
                        lifecycle = null;
                        lastSuccess = null;
                    }
                    latest = entry;
                    incompleteTail = false;
                    incomplete |= entry.DroppedEvents > 0;
                    if (entry.Event is FlightEventKind.Startup or FlightEventKind.GracefulShutdown
                        or FlightEventKind.StartupFailed or FlightEventKind.FatalManagedException)
                        lifecycle = entry.Event;
                    if (entry.Collection?.LastSuccessUtc is { } success && !(lastSuccess >= success))
                        lastSuccess = success;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                incompleteTail = incomplete = true;
            }
        }

        if (latest == null)
            return null;

        var assessment = incompleteTail ? "EvidenceIncomplete"
            : lifecycle == FlightEventKind.GracefulShutdown ? "Graceful"
            : lifecycle is FlightEventKind.FatalManagedException or FlightEventKind.StartupFailed ? "FailureRecorded"
            : "NoGracefulShutdownRecorded";
        return new(latest.Instance.InstanceId, latest.Instance.StartupUtc, assessment, latest.Event,
            latest.TimestampUtc, lifecycle, lastSuccess, incomplete);
    }

    private void PruneOldSegments()
    {
        for (var index = 0; index < MaxSegments; index++)
        {
            var info = new FileInfo(Segment(index));
            if (info.Exists && (index >= _segments || info.Length > _segmentBytes))
                info.Delete();
        }
    }

    private string Segment(int index) => Path.Combine(_directory, $"events.{index}.ndjson");
    private string BackupPath => Path.Combine(_directory, "backup-evidence.json");

    private void LoadBackupEvidence()
    {
        try
        {
            var file = new FileInfo(BackupPath);
            if (file.Exists && file.Length <= 2048)
                _backup = JsonSerializer.Deserialize<BackupEvidence>(File.ReadAllBytes(file.FullName), Json) ?? new();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            WarnOnce(ex);
        }
    }

    private void UpdateBackupEvidence(FlightEvent entry)
    {
        lock (_backupGate)
        {
            var previous = _backup;
            var verified = entry.Event == FlightEventKind.BackupVerified;
            if (verified && !(previous.LastVerifiedUtc >= entry.TimestampUtc))
                previous = previous with { LastVerifiedUtc = entry.TimestampUtc };
            if (!(previous.LastAttemptUtc > entry.TimestampUtc))
                previous = previous with
                {
                    LastAttemptUtc = entry.TimestampUtc,
                    LastAttemptStatus = verified ? "Verified" : "Failed",
                    LastError = entry.Error
                };
            Volatile.Write(ref _backup, previous);
        }
    }

    private void SaveBackupEvidence()
    {
        var temporary = BackupPath + ".tmp";
        File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(Backup, Json));
        File.Move(temporary, BackupPath, overwrite: true);
    }

    private void ReleaseLease()
    {
        try
        {
            _directoryLease?.Dispose();
        }
        catch (Exception ex)
        {
            WarnOnce(ex);
        }
        finally
        {
            _directoryLease = null;
        }
    }

    private void WarnOnce(Exception error)
    {
        if (Interlocked.Exchange(ref _warned, 1) != 0)
            return;
        try
        {
            logger.LogWarning(new EventId(1090, "FlightRecorderUnavailable"),
                "Flight recorder encountered a storage or configuration error ({ExceptionType}).", error.GetType().Name);
        }
        catch (Exception)
        {
            // Diagnostics never participate in application success or failure.
        }
    }
}
