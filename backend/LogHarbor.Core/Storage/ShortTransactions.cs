using Microsoft.Data.Sqlite;

namespace LogHarbor.Core.Storage;

/// <summary>
/// Large deletes, inserts and vacuums in steps, each its own transaction, with a pause after each. SQLite has one
/// writer: on a real disk a day of 500,000 events deleted at once held it for 28 s, and an ingestion
/// request fails after 30. What is done stays done when a step fails or the server stops, so callers
/// must be able to start again where it ended.
/// </summary>
internal sealed class ShortTransactions(LogHarborDb db, TimeProvider? time)
{
    // measured with 500,000 events on NVMe: with 4000, one write in a hundred waited 0.4 s instead of 0.1
    // ponytail: a fixed count, so a day of very large events holds the lock longer; go by time if that shows
    public const int RowsPerStep = 1000;
    private const int PagesPerStep = 1000;

    /// <summary>A waiting writer is not queued, it looks again every so often. Without a pause the next
    /// step took the lock first, over and over: waits of 2.4 s on a fast disk.</summary>
    private static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(50);

    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>Lets other writers in. For steps that are written elsewhere, after each of them.</summary>
    public Task PauseAsync(CancellationToken cancellationToken) => Task.Delay(Pause, _time, cancellationToken);

    /// <summary>Deletes the rows of <paramref name="table"/> that match; returns how many. The table needs an
    /// id column. Both texts go into the statement as they are: constants only, values are parameters.</summary>
    public async Task<long> DeleteAsync(
        string table, string where, CancellationToken cancellationToken, params (string Name, object Value)[] parameters)
    {
        using var connection = db.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = $"DELETE FROM {table} WHERE id IN (SELECT id FROM {table} WHERE {where} LIMIT @rows);";
        command.Parameters.AddWithValue("@rows", RowsPerStep);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        long total = 0;
        while (true)
        {
            var deleted = await command.ExecuteNonQueryAsync(cancellationToken);
            total += deleted;
            if (deleted < RowsPerStep)
            {
                return total;
            }
            await PauseAsync(cancellationToken);
        }
    }

    /// <summary>Gives every free page back to the disk.</summary>
    public async Task VacuumAsync(CancellationToken cancellationToken)
    {
        using var connection = db.OpenConnection();
        using var vacuum = connection.CreateCommand();
        vacuum.CommandText = $"PRAGMA incremental_vacuum({PagesPerStep});";
        using var count = connection.CreateCommand();
        count.CommandText = "PRAGMA freelist_count;";

        var free = (long)(await count.ExecuteScalarAsync(cancellationToken))!;
        while (free > 0)
        {
            await vacuum.ExecuteNonQueryAsync(cancellationToken);
            var left = (long)(await count.ExecuteScalarAsync(cancellationToken))!;
            // a database made without auto_vacuum never gets smaller
            if (left == 0 || left >= free)
            {
                return;
            }
            free = left;
            await PauseAsync(cancellationToken);
        }
    }
}
