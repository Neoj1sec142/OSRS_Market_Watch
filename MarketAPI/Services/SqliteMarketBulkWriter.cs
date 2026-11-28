
using MarketAPI.Models;
using Microsoft.Data.Sqlite;

namespace MarketAPI.Services;

public sealed class SqliteMarketBulkWriter
{
    public async Task<int> InsertSnapshotsAsync(
        SqliteTransaction transaction,
        IReadOnlyCollection<MarketPriceSnapshot> snapshots,
        CancellationToken ct = default)
    {
        if (snapshots.Count == 0)
            return 0;

        await using var command = transaction.Connection!.CreateCommand();
        command.Transaction = transaction;

        command.CommandText = """
            INSERT INTO MarketPriceSnapshots
            (
                MarketItemId,
                CollectionBatchId,
                InstantBuyPrice,
                InstantSellPrice,
                InstantBuyTimeUtc,
                InstantSellTimeUtc,
                CollectedAtUtc
            )
            SELECT
                $item,
                $batch,
                $buy,
                $sell,
                $buyTime,
                $sellTime,
                $collected
            WHERE NOT EXISTS
            (
                SELECT 1
                FROM
                (
                    SELECT
                        InstantBuyPrice,
                        InstantSellPrice,
                        InstantBuyTimeUtc,
                        InstantSellTimeUtc
                    FROM MarketPriceSnapshots
                    WHERE MarketItemId = $item
                    ORDER BY CollectedAtUtc DESC, Id DESC
                    LIMIT 1
                ) AS previous
                WHERE
                    previous.InstantBuyPrice IS $buy
                    AND previous.InstantSellPrice IS $sell
                    AND previous.InstantBuyTimeUtc IS $buyTime
                    AND previous.InstantSellTimeUtc IS $sellTime
            )
            ON CONFLICT(CollectionBatchId, MarketItemId)
            DO NOTHING;
            """;

        var item = command.Parameters.Add("$item", SqliteType.Integer);
        var batch = command.Parameters.Add("$batch", SqliteType.Integer);
        var buy = command.Parameters.Add("$buy", SqliteType.Integer);
        var sell = command.Parameters.Add("$sell", SqliteType.Integer);
        var buyTime = command.Parameters.Add("$buyTime", SqliteType.Text);
        var sellTime = command.Parameters.Add("$sellTime", SqliteType.Text);
        var collected = command.Parameters.Add(
            "$collected", SqliteType.Text);

        await command.PrepareAsync(ct);

        int inserted = 0;

        foreach (var row in snapshots)
        {
            ct.ThrowIfCancellationRequested();

            item.Value = row.MarketItemId;
            batch.Value = row.CollectionBatchId;

            buy.Value = DbValue(row.InstantBuyPrice);
            sell.Value = DbValue(row.InstantSellPrice);

            buyTime.Value = DateValue(row.InstantBuyTimeUtc);
            sellTime.Value = DateValue(row.InstantSellTimeUtc);
            collected.Value = DateValue(row.CollectedAtUtc);

            inserted += await command.ExecuteNonQueryAsync(ct);
        }

        return inserted;
    }

    public async Task<int> UpsertAggregatesAsync(
        SqliteTransaction transaction,
        IReadOnlyCollection<MarketPriceAggregate> aggregates,
        CancellationToken ct = default)
    {
        if (aggregates.Count == 0)
            return 0;

        await using var command = transaction.Connection!.CreateCommand();
        command.Transaction = transaction;

        command.CommandText = """
            INSERT INTO MarketPriceAggregates
            (
                MarketItemId,
                Interval,
                BucketStartUtc,
                AverageInstantBuyPrice,
                AverageInstantSellPrice,
                InstantBuyVolume,
                InstantSellVolume,
                CollectedAtUtc
            )
            VALUES
            (
                $item,
                $interval,
                $bucket,
                $buy,
                $sell,
                $buyVolume,
                $sellVolume,
                $collected
            )
            ON CONFLICT(
                MarketItemId,
                Interval,
                BucketStartUtc
            )
            DO UPDATE SET
                AverageInstantBuyPrice =
                    excluded.AverageInstantBuyPrice,
                AverageInstantSellPrice =
                    excluded.AverageInstantSellPrice,
                InstantBuyVolume =
                    excluded.InstantBuyVolume,
                InstantSellVolume =
                    excluded.InstantSellVolume,
                CollectedAtUtc =
                    excluded.CollectedAtUtc
            WHERE excluded.CollectedAtUtc >
                  MarketPriceAggregates.CollectedAtUtc;
            """;

        var item = command.Parameters.Add("$item", SqliteType.Integer);
        var interval = command.Parameters.Add(
            "$interval", SqliteType.Integer);
        var bucket = command.Parameters.Add(
            "$bucket", SqliteType.Text);

        var buy = command.Parameters.Add("$buy", SqliteType.Text);
        var sell = command.Parameters.Add("$sell", SqliteType.Text);

        var buyVolume = command.Parameters.Add(
            "$buyVolume", SqliteType.Integer);
        var sellVolume = command.Parameters.Add(
            "$sellVolume", SqliteType.Integer);

        var collected = command.Parameters.Add(
            "$collected", SqliteType.Text);

        await command.PrepareAsync(ct);

        int affected = 0;

        foreach (var row in aggregates)
        {
            ct.ThrowIfCancellationRequested();

            item.Value = row.MarketItemId;
            interval.Value = (int)row.Interval;

            bucket.Value = DateValue(row.BucketStartUtc);

            buy.Value = DbValue(row.AverageInstantBuyPrice);
            sell.Value = DbValue(row.AverageInstantSellPrice);

            buyVolume.Value = row.InstantBuyVolume;
            sellVolume.Value = row.InstantSellVolume;

            collected.Value = DateValue(row.CollectedAtUtc);

            affected += await command.ExecuteNonQueryAsync(ct);
        }

        return affected;
    }

    private static object DbValue(object? value)
        => value ?? DBNull.Value;

    private static object DateValue(DateTime? value)
        => value.HasValue
            ? value.Value.ToUniversalTime()
                .ToString("yyyy-MM-dd HH:mm:ss.fffffff",
                    System.Globalization.CultureInfo.InvariantCulture)
            : DBNull.Value;
}
