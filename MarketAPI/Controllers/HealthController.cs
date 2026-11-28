using System.Net;
using MarketAPI.Data;
using MarketAPI.Diagnostics;
using MarketAPI.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace MarketAPI.Controllers;

[ApiController]
[Route("api/health")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class HealthController(
    IConfiguration configuration, IDbContextFactory<MarketDbContext> dbFactory,
    OperationalMonitor monitor, FlightRecorder recorder, TimeProvider clock, SqliteMaintenanceService maintenance)
    : ControllerBase
{
    [HttpGet("live")]
    public IActionResult Live() => Ok(new { status = "Healthy" });

    [HttpGet]
    [HttpGet("ready")]
    public async Task<IActionResult> Get(CancellationToken ct)
    {
        var error = await ProbeDatabaseAsync(ct);
        return StatusCode(error == null ? 200 : 503, new
        {
            status = error == null ? "Healthy" : "Unhealthy",
            database = error == null ? "Connected" : "Disconnected",
            timestampUtc = clock.GetUtcNow()
        });
    }

    [HttpGet("details")]
    public async Task<IActionResult> Details(CancellationToken ct)
    {
        var host = Request.Host.Host.Trim('[', ']');
        if (!bool.TryParse(configuration["OperationalHealth:EnableLocalDetails"], out var enabled) || !enabled ||
            !IsLoopback(HttpContext.Connection.RemoteIpAddress) ||
            !IsLoopback(HttpContext.Connection.LocalIpAddress) ||
            !(string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) ||
                IPAddress.TryParse(host, out var hostAddress) && IsLoopback(hostAddress)) ||
            Request.Headers.ContainsKey("Forwarded") || Request.Headers.ContainsKey("X-Forwarded-For") ||
            Request.Headers.ContainsKey("X-Real-IP"))
            return NotFound();

        var error = await ProbeDatabaseAsync(ct);
        var collector = monitor.GetCollectorHealth();
        var now = clock.GetUtcNow();
        var backup = recorder.Backup;
        var backupAge = now - backup.LastVerifiedUtc;
        var storage = await maintenance.GetStorageStatusAsync(ct);
        return StatusCode(error != null || collector.Status is "Unknown" or "Unhealthy" ? 503 : 200, new
        {
            database = new { ready = error == null, error },
            collector,
            storage,
            backup = new
            {
                verifiedBackupRecorded = backup.LastVerifiedUtc != null,
                lastVerifiedUtc = backup.LastVerifiedUtc,
                secondsSinceVerified = backupAge >= TimeSpan.Zero ? backupAge?.TotalSeconds : null,
                lastAttemptUtc = backup.LastAttemptUtc,
                verificationStatus = backup.LastAttemptStatus ?? "Unknown",
                failure = backup.LastError
            },
            timestampUtc = now
        });
    }

    private static bool IsLoopback(IPAddress? address) => address != null &&
        IPAddress.IsLoopback(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address);

    private async Task<DiagnosticError?> ProbeDatabaseAsync(CancellationToken ct)
    {
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var configured = db.Database.GetConnectionString()
                ?? throw new InvalidOperationException("MarketDb connection string missing.");
            var probe = new SqliteConnectionStringBuilder(configured)
            {
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
                DefaultTimeout = 2
            };
            await using var connection = new SqliteConnection(probe.ToString());
            await connection.OpenAsync(ct);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT 1 FROM MarketCollectionBatches LIMIT 1;";
            await command.ExecuteScalarAsync(ct);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            var error = DiagnosticError.Classify(ex, ct);
            monitor.ObserveDatabaseError(error);
            return error;
        }
    }
}
