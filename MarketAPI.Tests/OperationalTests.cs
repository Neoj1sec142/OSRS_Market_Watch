using System.Net;
using System.Diagnostics;
using System.Text.Json;
using MarketAPI.Controllers;
using MarketAPI.Data;
using MarketAPI.Diagnostics;
using MarketAPI.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MarketAPI.Tests;

public sealed class OperationalTests : IAsyncLifetime
{
    private readonly IngestionFixture _fixture = new();
    private IngestionHost Host => _fixture.Host;
    private FlightRecorder Recorder => Host.Services.GetRequiredService<FlightRecorder>();
    private OperationalMonitor Monitor => Host.Services.GetRequiredService<OperationalMonitor>();
    private string RecorderDirectory => Path.Combine(Path.GetDirectoryName(_fixture.DatabasePath)!, "logs", "flight-recorder");

    public Task InitializeAsync() => _fixture.InitializeAsync();
    public Task DisposeAsync() => _fixture.DisposeAsync();

    [Fact]
    public async Task CollectorHealthTracksSuccessFailureRetryAndFreshness()
    {
        Host.Configuration["MarketCollector:Enabled"] = "true";
        Host.Configuration["MarketCollector:DegradedAfterMinutes"] = "3";
        Host.Configuration["MarketCollector:UnhealthyAfterMinutes"] = "6";
        Assert.Equal("Initializing", Monitor.GetCollectorHealth().State);
        Assert.Equal("Unknown", Monitor.GetCollectorHealth().Status);

        var result = await Host.IngestAsync();
        var healthy = Monitor.GetCollectorHealth();
        Assert.Equal("Healthy", healthy.Status);
        Assert.Equal(new DateTimeOffset(result.CompletedAtUtc), healthy.LastSuccessUtc);

        Host.Configuration[IngestionHost.FaultKey] = "true";
        for (var i = 1; i <= 3; i++)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => Host.IngestAsync());
            var failed = Monitor.GetCollectorHealth();
            Assert.Equal(i, failed.ConsecutiveFailures);
            Assert.Equal(healthy.LastSuccessUtc, failed.LastSuccessUtc);
            Assert.Equal("Unexpected", failed.LastErrorCategory);
            Assert.Equal(i == 3 ? "Unhealthy" : "Degraded", failed.Status);
        }
        Host.Configuration[IngestionHost.FaultKey] = "false";
        await Host.IngestAsync();
        Assert.Equal(0, Monitor.GetCollectorHealth().ConsecutiveFailures);
        Assert.Equal("Healthy", Monitor.GetCollectorHealth().Status);
        Host.Clock.Advance(TimeSpan.FromMinutes(4));
        Assert.Equal("Degraded", Monitor.GetCollectorHealth().Status);
        Host.Clock.Advance(TimeSpan.FromMinutes(3));
        Assert.Equal("Unhealthy", Monitor.GetCollectorHealth().Status);
    }

    [Fact]
    public async Task RestartVerifiesCommittedCollectionAndDisabledCollectorIsExplicit()
    {
        var initial = await Host.IngestAsync();
        Assert.Equal("Disabled", Monitor.GetCollectorHealth().Status);
        await using var restart = new IngestionHost(_fixture.DatabasePath);
        restart.Configuration["MarketCollector:Enabled"] = "true";
        var freshMonitor = restart.Services.GetRequiredService<OperationalMonitor>();
        Assert.Equal("Unknown", freshMonitor.GetCollectorHealth().Status);
        Assert.Null(freshMonitor.GetCollectorHealth().LastSuccessUtc);
        await freshMonitor.VerifyPriorCollectionAsync(
            restart.Services.GetRequiredService<IDbContextFactory<MarketDbContext>>());
        Assert.Equal("Healthy", freshMonitor.GetCollectorHealth().Status);
        Assert.Equal(new DateTimeOffset(initial.CompletedAtUtc), freshMonitor.GetCollectorHealth().LastSuccessUtc);
    }

    [Theory]
    [InlineData(11, 779, "SqliteCorruption")]
    [InlineData(26, 26, "SqliteCorruption")]
    [InlineData(5, 517, "SqliteBusyOrLocked")]
    [InlineData(6, 262, "SqliteBusyOrLocked")]
    [InlineData(10, 1546, "SqliteIo")]
    [InlineData(13, 13, "SqliteFull")]
    [InlineData(19, 2067, "SqliteConstraint")]
    public void ClassifierPreservesWrappedSqliteCodes(int primary, int extended, string category)
    {
        var error = DiagnosticError.Classify(
            new DbUpdateException("outer", new SqliteException("inner", primary, extended)));
        Assert.Equal(category, error.Category);
        Assert.Equal(primary, error.SqliteCode);
        Assert.Equal(extended, error.SqliteExtendedCode);
    }

    [Fact]
    public void ClassifierDistinguishesTimeoutFailureAndCancellation()
    {
        var timeout = new TaskCanceledException("HTTP timeout", new TimeoutException());
        Assert.Equal("ExternalTimeout", DiagnosticError.Classify(timeout).Category);
        Assert.Equal("Cancellation", DiagnosticError.Classify(timeout, new CancellationToken(true)).Category);
        Assert.Equal("ExternalUnavailable", DiagnosticError.Classify(new HttpRequestException()).Category);
        Assert.Equal("Unexpected", DiagnosticError.Classify(new InvalidOperationException()).Category);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnwritableRecorderCannotInterruptCollection(bool failAfterStartup)
    {
        if (failAfterStartup)
        {
            await Recorder.StartAsync();
            var active = Path.Combine(RecorderDirectory, "events.0.ndjson");
            File.Move(active, active + ".fixture");
            Directory.CreateDirectory(active);
        }
        else
        {
            var blocked = Path.Combine(Path.GetDirectoryName(_fixture.DatabasePath)!, "file-not-directory");
            await File.WriteAllTextAsync(blocked, "fixture");
            Host.Configuration["FlightRecorder:Directory"] = blocked;
            await Recorder.StartAsync();
        }
        var result = await Host.IngestAsync();
        Assert.Equal(1, result.SnapshotsInserted);
        Assert.Equal(2, result.AggregatesAffected);
        Assert.NotNull(Monitor.GetCollectorHealth().LastSuccessUtc);
        Assert.False(await Recorder.StopAsync(graceful: true));
    }

    [Fact]
    public async Task GracefulRestartAndTornRecordAreReconciled()
    {
        await Recorder.StartAsync();
        await Host.IngestAsync();
        await Recorder.StopAsync(graceful: true);

        await using var secondHost = new IngestionHost(_fixture.DatabasePath);
        var second = secondHost.Services.GetRequiredService<FlightRecorder>();
        await second.StartAsync();
        Assert.NotNull(second.Previous);
        Assert.Equal(Recorder.Instance.InstanceId, second.Previous.InstanceId);
        Assert.Equal("Graceful", second.Previous.Assessment);
        Assert.Equal(FlightEventKind.GracefulShutdown, second.Previous.LastLifecycleEvent);
        Assert.NotNull(second.Previous.LastSuccessUtc);
        await second.StopAsync(graceful: false);
        await File.AppendAllTextAsync(Path.Combine(RecorderDirectory, "events.0.ndjson"), "{\"event\":");

        await using var thirdHost = new IngestionHost(_fixture.DatabasePath);
        var third = thirdHost.Services.GetRequiredService<FlightRecorder>();
        await third.StartAsync();
        Assert.NotNull(third.Previous);
        Assert.Equal(second.Instance.InstanceId, third.Previous.InstanceId);
        Assert.Equal("EvidenceIncomplete", third.Previous.Assessment);
        await third.StopAsync(graceful: true);

        await using var fourthHost = new IngestionHost(_fixture.DatabasePath);
        var fourth = fourthHost.Services.GetRequiredService<FlightRecorder>();
        await fourth.StartAsync();
        Assert.Equal(third.Instance.InstanceId, fourth.Previous!.InstanceId);
        Assert.Equal("Graceful", fourth.Previous.Assessment);
    }

    [Fact]
    public async Task RotationBoundsFilesAndRecordedErrorsExcludeSecrets()
    {
        Host.Configuration["FlightRecorder:MaxFileBytes"] = "2048";
        Host.Configuration["FlightRecorder:FileCount"] = "3";
        await Recorder.StartAsync();
        for (var i = 0; i < 90; i++)
            Recorder.Record(Recorder.NewEvent(FlightEventKind.CollectionStarted));

        const string secret = "Password=flight-recorder-secret";
        await using (var db = Host.CreateContext())
            await db.Database.ExecuteSqlRawAsync("""
                CREATE TRIGGER simulated_sqlite_error BEFORE INSERT ON MarketPriceAggregates
                BEGIN
                    SELECT RAISE(ABORT, 'Password=flight-recorder-secret');
                END;
                """);
        var original = await Assert.ThrowsAsync<SqliteException>(() => Host.IngestAsync());
        Assert.Contains(secret, original.Message);
        await Recorder.StopAsync(graceful: true);

        var segments = Directory.GetFiles(RecorderDirectory, "events.*.ndjson");
        Assert.Equal(3, segments.Length);
        foreach (var path in segments)
            Assert.InRange(new FileInfo(path).Length, 1, 2048);
        var contents = string.Join("\n", segments.Select(File.ReadAllText));
        Assert.DoesNotContain(secret, contents);
        Assert.DoesNotContain(_fixture.DatabasePath, contents);
        var failure = ReadEvents().Single(e => e.GetProperty("event").GetString() == "CollectionFailed");
        Assert.Equal("UpsertAggregates", failure.GetProperty("operation").GetString());
        Assert.Equal(1811, failure.GetProperty("error").GetProperty("sqliteExtendedCode").GetInt32());
        Assert.True(failure.GetProperty("collection").GetProperty("batchId").GetInt64() > 0);
        Assert.Equal(Recorder.Instance.InstanceId, failure.GetProperty("instance").GetProperty("instanceId").GetGuid());
    }

    [Fact]
    public async Task HealthReturnsMinimalPublicDataAndRestrictsDetailedDiagnostics()
    {
        Host.Configuration["MarketCollector:Enabled"] = "true";
        var controller = ActivatorUtilities.CreateInstance<HealthController>(Host.Services);
        var context = new DefaultHttpContext();
        controller.ControllerContext = new ControllerContext { HttpContext = context };
        context.Request.Host = new HostString("127.0.0.1");
        context.Connection.LocalIpAddress = IPAddress.Loopback;
        context.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.10");
        Assert.IsType<OkObjectResult>(controller.Live());
        var ready = Assert.IsType<ObjectResult>(await controller.Get(default));
        Assert.Equal(200, ready.StatusCode);
        Assert.DoesNotContain("collector", JsonSerializer.Serialize(ready.Value));
        Assert.DoesNotContain("storage", JsonSerializer.Serialize(ready.Value));
        Assert.IsType<NotFoundResult>(await controller.Details(default));

        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        Assert.IsType<NotFoundResult>(await controller.Details(default));
        Host.Configuration["OperationalHealth:EnableLocalDetails"] = "true";
        context.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.10");
        Assert.IsType<NotFoundResult>(await controller.Details(default));
        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        context.Request.Headers["X-Forwarded-For"] = "192.0.2.10";
        Assert.IsType<NotFoundResult>(await controller.Details(default));
        context.Request.Headers.Clear();
        context.Request.Host = new HostString("untrusted.invalid");
        Assert.IsType<NotFoundResult>(await controller.Details(default));
        context.Request.Host = new HostString("localhost");
        Assert.Equal(503, Assert.IsType<ObjectResult>(await controller.Details(default)).StatusCode);
        await Host.IngestAsync();
        var details = Assert.IsType<ObjectResult>(await controller.Details(default));
        Assert.Equal(200, details.StatusCode);
        var detailsJson = JsonSerializer.Serialize(details.Value);
        Assert.Contains("storage", detailsJson);
        Assert.DoesNotContain(Path.GetFileName(_fixture.DatabasePath), detailsJson);

        var missing = _fixture.DatabasePath + ".missing";
        await using var unavailable = new IngestionHost(missing);
        var disconnected = ActivatorUtilities.CreateInstance<HealthController>(unavailable.Services);
        Assert.Equal(503, Assert.IsType<ObjectResult>(await disconnected.Get(default)).StatusCode);
        Assert.False(File.Exists(missing));
        Assert.IsType<OkObjectResult>(disconnected.Live());
    }

    [Fact]
    public async Task FatalRecordStaysLastAndSuppressesGracefulMarker()
    {
        Host.Configuration["FlightRecorder:MaxFileBytes"] = "2048";
        Host.Configuration["FlightRecorder:FileCount"] = "2";
        await Recorder.StartAsync();
        for (var i = 0; i < 180; i++)
            Recorder.Record(Recorder.NewEvent(FlightEventKind.CollectionStarted));
        Recorder.RecordCritical(Recorder.NewEvent(FlightEventKind.FatalManagedException));
        Recorder.Record(Recorder.NewEvent(FlightEventKind.CollectionSucceeded));
        Assert.False(await Recorder.StopAsync(graceful: true));

        await using var nextHost = new IngestionHost(_fixture.DatabasePath);
        var next = nextHost.Services.GetRequiredService<FlightRecorder>();
        await next.StartAsync();
        Assert.Equal(FlightEventKind.FatalManagedException, next.Previous!.LastEvent);
        Assert.Equal("FailureRecorded", next.Previous.Assessment);
    }

    [Theory]
    [InlineData(false, "StartupFailed", "InitializeSqlite")]
    [InlineData(true, "FatalManagedException", "BackgroundService")]
    public async Task HostPersistsFailedStartupOrWorkerFaultBeforeExit(bool workerFault, string eventName, string operation)
    {
        var root = Path.GetDirectoryName(_fixture.DatabasePath)!;
        var path = _fixture.DatabasePath;
        if (!workerFault)
        {
            path = Path.Combine(root, "malformed-fixture.db");
            await File.WriteAllBytesAsync(path, Enumerable.Repeat((byte)0xA5, 4096).ToArray());
        }

        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            WorkingDirectory = root,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        start.Environment.Clear();
        foreach (var key in new[] { "PATH", "SystemRoot", "WINDIR", "HOME", "USERPROFILE", "TEMP", "TMP", "TMPDIR", "DOTNET_ROOT" })
        {
            if (Environment.GetEnvironmentVariable(key) is { } value)
                start.Environment[key] = value;
        }
        start.Environment["DOTNET_ENVIRONMENT"] = "Development";
        start.Environment["ASPNETCORE_URLS"] = "http://127.0.0.1:0";
        start.Environment["ConnectionStrings__MarketDb"] = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Pooling = false
        }.ToString();
        start.Environment["MarketCollector__Enabled"] = workerFault ? "true" : "false";
        start.Environment["MarketCollector__IntervalMinutes"] = workerFault ? "invalid" : "5";
        start.Environment["MarketCollector__RunImmediately"] = "false";
        start.Environment["FlightRecorder__Directory"] = RecorderDirectory;
        start.ArgumentList.Add(typeof(HealthController).Assembly.Location);

        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill();
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
        Assert.NotEqual(0, process.ExitCode);
        var events = ReadEvents().ToArray();
        var terminal = events.Last();
        Assert.True(terminal.GetProperty("event").GetString() == eventName, (await stdout) + (await stderr));
        Assert.Equal(operation, terminal.GetProperty("operation").GetString());
        if (!workerFault)
            Assert.Equal("SqliteCorruption", terminal.GetProperty("error").GetProperty("category").GetString());
        Assert.DoesNotContain(events, e => e.GetProperty("event").GetString() == "GracefulShutdown");
    }

    [Fact]
    public async Task BackupEvidenceRequiresVerificationAndSurvivesRotationAndRestart()
    {
        Host.Configuration["FlightRecorder:MaxFileBytes"] = "2048";
        Host.Configuration["FlightRecorder:FileCount"] = "2";
        await Recorder.StartAsync();
        Assert.Null(Recorder.Backup.LastVerifiedUtc);
        await Host.IngestAsync();
        await using var scope = Host.Services.CreateAsyncScope();
        var backup = scope.ServiceProvider.GetRequiredService<MarketArchiveBackupService>();
        var copied = await backup.CreateWorkingBackupAsync();
        Assert.True(copied.ForeignKeysValid);
        var verified = Recorder.Backup.LastVerifiedUtc;
        Assert.NotNull(verified);

        var blocked = _fixture.DatabasePath + ".blocked-content-root";
        await File.WriteAllTextAsync(blocked, "fixture");
        Host.Environment.ContentRootPath = blocked;
        await Assert.ThrowsAnyAsync<IOException>(() => backup.CreateWorkingBackupAsync());
        for (var i = 0; i < 70; i++)
            Recorder.Record(Recorder.NewEvent(FlightEventKind.CollectionStarted));
        await Recorder.StopAsync(graceful: true);
        Assert.DoesNotContain(ReadEvents(), e => e.GetProperty("event").GetString() == "BackupVerified");

        await using var nextHost = new IngestionHost(_fixture.DatabasePath);
        var next = nextHost.Services.GetRequiredService<FlightRecorder>();
        await next.StartAsync();
        Assert.Equal(verified, next.Backup.LastVerifiedUtc);
        Assert.Equal("Failed", next.Backup.LastAttemptStatus);
        Assert.Equal("Io", next.Backup.LastError!.Category);
    }

    private IEnumerable<JsonElement> ReadEvents() =>
        Directory.GetFiles(RecorderDirectory, "events.*.ndjson").SelectMany(File.ReadLines)
            .Select(line => JsonSerializer.Deserialize<JsonElement>(line));
}
