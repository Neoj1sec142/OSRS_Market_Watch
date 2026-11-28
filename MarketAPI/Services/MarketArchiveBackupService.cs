using System.Security.Cryptography;
using System.Text.Json;
using MarketAPI.Data;
using MarketAPI.Diagnostics;
using MarketAPI.Enums;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace MarketAPI.Services;

public sealed record BackupCollectionWatermark(long BatchId, DateTimeOffset CompletedUtc);

public sealed record ArchiveWorkingBackupResult(
    string FilePath, long FileSizeBytes, string Sha256, long ItemCount, long SnapshotCount,
    long AggregateCount, long BatchCount, string IntegrityResult, bool ForeignKeysValid,
    DateTimeOffset CreatedUtc, DateTimeOffset VerifiedUtc, BackupCollectionWatermark? CollectionWatermark,
    string ManifestPath);

public sealed class MarketArchiveBackupService(
    IDbContextFactory<MarketDbContext> factory, IWebHostEnvironment environment,
    DatabaseWriteCoordinator coordinator, OperationalMonitor diagnostics)
{
    public async Task<ArchiveWorkingBackupResult> CreateWorkingBackupAsync(CancellationToken ct = default)
    {
        if (!environment.IsDevelopment())
            throw new InvalidOperationException("Working backup prototype is development-only.");

        ArchiveWorkingBackupResult result;
        try
        {
            result = await CreateBackupAsync(ct);
        }
        catch (Exception ex)
        {
            diagnostics.RecordFailure(FlightEventKind.BackupFailed, "VerifyDevelopmentWorkingBackup", ex, ct);
            throw;
        }

        diagnostics.BackupVerified();
        return result;
    }

    private async Task<ArchiveWorkingBackupResult> CreateBackupAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await using var db = await factory.CreateDbContextAsync(ct);
        var configured = db.Database.GetConnectionString()
            ?? throw new InvalidOperationException("MarketDb connection string is missing.");
        var source = new SqliteConnectionStringBuilder(configured) { Mode = SqliteOpenMode.ReadOnly, Pooling = false };
        if (string.IsNullOrWhiteSpace(source.DataSource) || source.DataSource == ":memory:" ||
            source.DataSource.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("A file-backed SQLite source is required.");
        source.DataSource = Path.GetFullPath(source.DataSource);
        if (!File.Exists(source.DataSource))
            throw new FileNotFoundException("Source SQLite database does not exist.", source.DataSource);

        var directory = Path.GetFullPath(Path.Combine(environment.ContentRootPath, "artifacts", "archive-work"));
        if (string.Equals(Path.GetDirectoryName(source.DataSource), directory,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new InvalidOperationException("Backup storage must be separate from the source directory.");
        Directory.CreateDirectory(directory);

        var createdUtc = DateTimeOffset.UtcNow;
        var stem = Path.Combine(directory, $"working_{createdUtc:yyyyMMdd_HHmmss}_{Guid.NewGuid():N}");
        var temporary = stem + ".partial.db";
        var published = stem + ".db";
        var manifestPath = published + ".manifest.json";
        var temporaryManifest = manifestPath + ".partial";
        var ownsTemporary = false;
        var ownsTemporaryManifest = false;
        var manifestPublished = false;
        var databasePublished = false;
        try
        {
            using (File.Open(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                ownsTemporary = true;

            var destination = new SqliteConnectionStringBuilder
            {
                DataSource = temporary,
                Mode = SqliteOpenMode.ReadWrite,
                Pooling = false,
                ForeignKeys = true
            };
            await coordinator.ExecuteAsync(token =>
            {
                using var from = new SqliteConnection(source.ToString());
                using var to = new SqliteConnection(destination.ToString());
                from.Open();
                to.Open();
                token.ThrowIfCancellationRequested();
                from.BackupDatabase(to);
                return Task.CompletedTask;
            }, ct);

            ct.ThrowIfCancellationRequested();
            using (var to = new SqliteConnection(destination.ToString()))
            {
                to.Open();

                // The temporary copy must be independently usable without sidecars.
                using var journal = to.CreateCommand();
                journal.CommandText = "PRAGMA journal_mode=DELETE;";
                if (!string.Equals(Convert.ToString(journal.ExecuteScalar()), "delete", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Unable to finalize a standalone SQLite working copy.");
            }

            ct.ThrowIfCancellationRequested();
            destination.Mode = SqliteOpenMode.ReadOnly;
            long itemCount;
            long snapshotCount;
            long aggregateCount;
            long batchCount;
            BackupCollectionWatermark? watermark = null;
            using (var verify = new SqliteConnection(destination.ToString()))
            {
                verify.Open();
                using var integrity = verify.CreateCommand();
                integrity.CommandText = "PRAGMA integrity_check;";
                if (!string.Equals(Convert.ToString(integrity.ExecuteScalar()), "ok", StringComparison.Ordinal))
                    throw new InvalidOperationException("Working backup failed SQLite integrity verification.");

                ct.ThrowIfCancellationRequested();
                using var foreignKeys = verify.CreateCommand();
                foreignKeys.CommandText = "PRAGMA foreign_key_check;";
                using (var violations = foreignKeys.ExecuteReader())
                {
                    if (violations.Read())
                        throw new InvalidOperationException("Working backup contains foreign key violations.");
                }

                ct.ThrowIfCancellationRequested();
                itemCount = Count(verify, "MarketItems");
                snapshotCount = Count(verify, "MarketPriceSnapshots");
                aggregateCount = Count(verify, "MarketPriceAggregates");
                batchCount = Count(verify, "MarketCollectionBatches");
                using var latest = verify.CreateCommand();
                latest.CommandText = """
                    SELECT Id, CompletedAtUtc FROM MarketCollectionBatches
                    WHERE Status = $status AND CompletedAtUtc IS NOT NULL
                    ORDER BY Id DESC LIMIT 1;
                    """;
                latest.Parameters.AddWithValue("$status", (int)CollectionStatus.Completed);
                using var batch = latest.ExecuteReader();
                if (batch.Read())
                    watermark = new(batch.GetInt64(0),
                        new DateTimeOffset(DateTime.SpecifyKind(batch.GetDateTime(1), DateTimeKind.Utc)));
            }

            ct.ThrowIfCancellationRequested();
            string sha256;
            long size;
            using (var file = File.Open(temporary, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
            {
                size = file.Length;
                sha256 = Convert.ToHexString(await SHA256.HashDataAsync(file, ct)).ToLowerInvariant();
                file.Flush(flushToDisk: true);
            }
            var verifiedUtc = DateTimeOffset.UtcNow;
            using (var manifest = File.Open(temporaryManifest, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                ownsTemporaryManifest = true;
                JsonSerializer.Serialize(manifest, new
                {
                    format = "market-working-backup",
                    version = 1,
                    databaseFile = Path.GetFileName(published),
                    createdUtc,
                    verifiedUtc,
                    sha256,
                    fileSizeBytes = size,
                    integrityResult = "ok",
                    foreignKeysValid = true,
                    collectionWatermark = watermark,
                    rowCounts = new { itemCount, snapshotCount, aggregateCount, batchCount }
                }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
                manifest.Flush(flushToDisk: true);
            }

            ct.ThrowIfCancellationRequested();
            // A manifest without its database is incomplete. The database rename
            // publishes the verified pair and never replaces an older backup.
            File.Move(temporaryManifest, manifestPath);
            manifestPublished = true;
            File.Move(temporary, published);
            databasePublished = true;
            return new(published, size, sha256, itemCount, snapshotCount, aggregateCount, batchCount,
                "ok", true, createdUtc, verifiedUtc, watermark, manifestPath);
        }
        catch
        {
            if (ownsTemporaryManifest)
                TryDeleteTemporary(temporaryManifest);
            if (manifestPublished && !databasePublished)
                TryDeleteTemporary(manifestPath);
            if (ownsTemporary)
                TryDeleteTemporary(temporary);
            throw;
        }
    }

    private static long Count(SqliteConnection connection, string table)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM \"{table}\";";
        return Convert.ToInt64(command.ExecuteScalar());
    }

    private static void TryDeleteTemporary(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Preserve the original error and any earlier published backups.
        }
    }
}
