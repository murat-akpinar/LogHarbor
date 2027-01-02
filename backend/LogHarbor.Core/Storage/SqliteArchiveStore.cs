using System.Globalization;
using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using LogHarbor.Core.Events;

namespace LogHarbor.Core.Storage;

public sealed class SqliteArchiveStore : IArchiveStore
{
    private const string SegmentColumns =
        "day, file_path, event_count, size_bytes, uncompressed_bytes, status, hydrated_at, last_accessed_at";

    private const string EventColumns = EventRow.Columns;

    /// <summary>The rows of exactly one day. By prefix ('~' sorts after every character a timestamp has),
    /// not up to the next day: an impossible date such as 2026-05-32 sorts in between, and 9999-12-31 has
    /// no next day. Shared, so that archiving deletes the rows it has read and no others.</summary>
    private const string OfDay = "timestamp >= @day AND timestamp < @day || '~'";

    private readonly LogHarborDb _db;
    private readonly ShortTransactions _steps;

    public SqliteArchiveStore(LogHarborDb db, TimeProvider? time = null)
    {
        _db = db;
        _steps = new ShortTransactions(db, time);
    }

    public async Task<IReadOnlyList<ArchiveSegment>> ListAsync(CancellationToken cancellationToken = default)
    {
        using var connection = _db.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {SegmentColumns} FROM archive_segments ORDER BY day DESC;";
        return await ReadSegmentsAsync(command, cancellationToken);
    }

    public async Task<IReadOnlyList<ArchiveSegment>> ListRangeAsync(
        string? fromDay, string? toDay, CancellationToken cancellationToken = default)
    {
        using var connection = _db.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            $"SELECT {SegmentColumns} FROM archive_segments " +
            "WHERE (@fromDay IS NULL OR day >= @fromDay) AND (@toDay IS NULL OR day <= @toDay) " +
            "ORDER BY day;";
        command.Parameters.AddWithValue("@fromDay", (object?)fromDay ?? DBNull.Value);
        command.Parameters.AddWithValue("@toDay", (object?)toDay ?? DBNull.Value);
        return await ReadSegmentsAsync(command, cancellationToken);
    }

    public async Task<ArchiveSegment?> FindAsync(string day, CancellationToken cancellationToken = default)
    {
        using var connection = _db.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {SegmentColumns} FROM archive_segments WHERE day = @day;";
        command.Parameters.AddWithValue("@day", day);

        using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadSegment(reader) : null;
    }

    public async Task<IReadOnlyList<string>> GetArchivableDaysAsync(
        string cutoffDay, CancellationToken cancellationToken = default)
    {
        using var connection = _db.OpenConnection();
        using var command = connection.CreateCommand();
        // a day that already has a segment is never re-archived: late arrivals for such a day
        // stay hot rather than risk merging into a verified file (docs/archiving.md)
        command.CommandText =
            "SELECT DISTINCT substr(timestamp, 1, 10) AS day FROM events " +
            "WHERE timestamp < @cutoffStart " +
            "AND day NOT IN (SELECT day FROM archive_segments) " +
            "ORDER BY day;";
        command.Parameters.AddWithValue("@cutoffStart", DayStart(cutoffDay));

        var days = new List<string>();
        using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            days.Add(reader.GetString(0));
        }
        return days;
    }

    public async IAsyncEnumerable<Event> ReadDayAsync(
        string day, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        // the day also names the segment file, and the text of a damaged row must not get that far
        if (!IsRealDay(day))
        {
            throw new FormatException("This is not a real date. Correct or delete its rows in the database by hand.");
        }

        using var connection = _db.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {EventColumns} FROM events WHERE {OfDay} ORDER BY id;";
        command.Parameters.AddWithValue("@day", day);

        using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            yield return EventRow.Read(reader);
        }
    }

    public async Task CommitSegmentAsync(
        ArchiveSegment segment, long maxId, CancellationToken cancellationToken = default)
    {
        await RecordSegmentAsync(segment, maxId, cancellationToken);
        await FinishDeleteAsync(segment.Day, cancellationToken);
    }

    private async Task RecordSegmentAsync(ArchiveSegment segment, long maxId, CancellationToken cancellationToken)
    {
        using var connection = _db.OpenConnection();
        using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);

        long matched;
        using (var count = connection.CreateCommand())
        {
            count.Transaction = transaction;
            count.CommandText = $"SELECT COUNT(*) FROM events WHERE {OfDay} AND id <= @maxId;";
            count.Parameters.AddWithValue("@day", segment.Day);
            count.Parameters.AddWithValue("@maxId", maxId);
            matched = (long)(await count.ExecuteScalarAsync(cancellationToken))!;
        }

        if (matched != segment.EventCount)
        {
            throw new ArchiveVerificationException(
                $"day {segment.Day}: exported {segment.EventCount} events but matched {matched} hot rows; " +
                "keeping hot data.");
        }

        using (var insert = connection.CreateCommand())
        {
            insert.Transaction = transaction;
            insert.CommandText =
                "INSERT INTO archive_segments " +
                "(day, file_path, event_count, size_bytes, uncompressed_bytes, status, delete_up_to_id) " +
                "VALUES (@day, @filePath, @eventCount, @sizeBytes, @uncompressedBytes, @status, @maxId);";
            insert.Parameters.AddWithValue("@day", segment.Day);
            insert.Parameters.AddWithValue("@filePath", segment.FilePath);
            insert.Parameters.AddWithValue("@eventCount", segment.EventCount);
            insert.Parameters.AddWithValue("@sizeBytes", segment.SizeBytes);
            insert.Parameters.AddWithValue("@uncompressedBytes", segment.UncompressedBytes);
            insert.Parameters.AddWithValue("@status", SegmentStatus.Cold);
            insert.Parameters.AddWithValue("@maxId", maxId);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<ArchiveSegment>> GetUnfinishedDeletesAsync(
        CancellationToken cancellationToken = default)
    {
        using var connection = _db.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            $"SELECT {SegmentColumns} FROM archive_segments WHERE delete_up_to_id IS NOT NULL ORDER BY day;";
        return await ReadSegmentsAsync(command, cancellationToken);
    }

    public async Task FinishDeleteAsync(string day, CancellationToken cancellationToken = default)
    {
        // ids are never given out twice (AUTOINCREMENT), so no event that arrives meanwhile is at or below this
        await _steps.DeleteAsync(
            "events",
            $"{OfDay} AND id <= (SELECT delete_up_to_id FROM archive_segments WHERE day = @day)",
            cancellationToken, ("@day", day));

        using var connection = _db.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE archive_segments SET delete_up_to_id = NULL WHERE day = @day;";
        command.Parameters.AddWithValue("@day", day);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<bool> TryBeginHydrationAsync(string day, CancellationToken cancellationToken = default)
    {
        using var connection = _db.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            // while its rows are still being deleted, the day would be there twice
            "UPDATE archive_segments SET status = @hydrating " +
            "WHERE day = @day AND status = @cold AND delete_up_to_id IS NULL;";
        command.Parameters.AddWithValue("@hydrating", SegmentStatus.Hydrating);
        command.Parameters.AddWithValue("@day", day);
        command.Parameters.AddWithValue("@cold", SegmentStatus.Cold);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task CompleteHydrationAsync(
        string day, IReadOnlyList<Event> events, string nowUtc, CancellationToken cancellationToken = default)
    {
        using var connection = _db.OpenConnection();
        using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);

        using (var clear = connection.CreateCommand())
        {
            clear.Transaction = transaction;
            clear.CommandText = "DELETE FROM events_cache WHERE segment_day = @day;";
            clear.Parameters.AddWithValue("@day", day);
            await clear.ExecuteNonQueryAsync(cancellationToken);
        }

        using (var insert = connection.CreateCommand())
        {
            insert.Transaction = transaction;
            insert.CommandText =
                "INSERT INTO events_cache " +
                "(id, timestamp, level, message, message_template, properties, exception, ingested_at, trace_id, span_id, segment_day) " +
                "VALUES (@id, @timestamp, @level, @message, @messageTemplate, @properties, @exception, @ingestedAt, @traceId, @spanId, @day);";

            var id = insert.Parameters.Add("@id", SqliteType.Integer);
            var timestamp = insert.Parameters.Add("@timestamp", SqliteType.Text);
            var level = insert.Parameters.Add("@level", SqliteType.Text);
            var message = insert.Parameters.Add("@message", SqliteType.Text);
            var messageTemplate = insert.Parameters.Add("@messageTemplate", SqliteType.Text);
            var properties = insert.Parameters.Add("@properties", SqliteType.Text);
            var exception = insert.Parameters.Add("@exception", SqliteType.Text);
            var ingestedAt = insert.Parameters.Add("@ingestedAt", SqliteType.Text);
            var traceId = insert.Parameters.Add("@traceId", SqliteType.Text);
            var spanId = insert.Parameters.Add("@spanId", SqliteType.Text);
            insert.Parameters.AddWithValue("@day", day);

            foreach (var item in events)
            {
                id.Value = item.Id;
                timestamp.Value = item.Timestamp;
                level.Value = item.Level;
                message.Value = item.Message;
                messageTemplate.Value = (object?)item.MessageTemplate ?? DBNull.Value;
                properties.Value = (object?)item.Properties ?? DBNull.Value;
                exception.Value = (object?)item.Exception ?? DBNull.Value;
                ingestedAt.Value = item.IngestedAt;
                traceId.Value = (object?)item.TraceId ?? DBNull.Value;
                spanId.Value = (object?)item.SpanId ?? DBNull.Value;
                await insert.ExecuteNonQueryAsync(cancellationToken);
            }
        }

        using (var mark = connection.CreateCommand())
        {
            mark.Transaction = transaction;
            mark.CommandText =
                "UPDATE archive_segments SET status = @hydrated, hydrated_at = @now, last_accessed_at = @now " +
                "WHERE day = @day;";
            mark.Parameters.AddWithValue("@hydrated", SegmentStatus.Hydrated);
            mark.Parameters.AddWithValue("@now", nowUtc);
            mark.Parameters.AddWithValue("@day", day);
            await mark.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    public Task AbortHydrationAsync(string day, CancellationToken cancellationToken = default) =>
        EvictAsync(day, cancellationToken);

    public async Task<IReadOnlyList<string>> ResetInterruptedHydrationsAsync(
        CancellationToken cancellationToken = default)
    {
        using var connection = _db.OpenConnection();

        var days = new List<string>();
        using (var find = connection.CreateCommand())
        {
            find.CommandText = "SELECT day FROM archive_segments WHERE status = @hydrating;";
            find.Parameters.AddWithValue("@hydrating", SegmentStatus.Hydrating);
            using var reader = await find.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                days.Add(reader.GetString(0));
            }
        }

        foreach (var day in days)
        {
            await EvictAsync(day, cancellationToken);
        }
        return days;
    }

    public async Task<IReadOnlyList<string>> GetEvictableDaysAsync(
        string lastAccessedBefore, CancellationToken cancellationToken = default)
    {
        using var connection = _db.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            // a cold day with rows in the cache is an eviction that was interrupted
            "SELECT day FROM archive_segments s " +
            "WHERE (status = @hydrated AND last_accessed_at < @before) " +
            "OR (status = @cold AND EXISTS (SELECT 1 FROM events_cache WHERE segment_day = s.day)) ORDER BY day;";
        command.Parameters.AddWithValue("@hydrated", SegmentStatus.Hydrated);
        command.Parameters.AddWithValue("@cold", SegmentStatus.Cold);
        command.Parameters.AddWithValue("@before", lastAccessedBefore);

        var days = new List<string>();
        using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            days.Add(reader.GetString(0));
        }
        return days;
    }

    public async Task EvictAsync(string day, CancellationToken cancellationToken = default)
    {
        // cold before the first row goes, so that no search takes what is left for the whole day
        using (var connection = _db.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText =
                "UPDATE archive_segments SET status = @cold, hydrated_at = NULL, last_accessed_at = NULL " +
                "WHERE day = @day;";
            command.Parameters.AddWithValue("@cold", SegmentStatus.Cold);
            command.Parameters.AddWithValue("@day", day);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        // only while it is cold: the day can be extracted again meanwhile, and those rows have to stay
        await _steps.DeleteAsync(
            "events_cache",
            "segment_day = @day AND EXISTS (SELECT 1 FROM archive_segments WHERE day = @day AND status = @cold)",
            cancellationToken, ("@day", day), ("@cold", SegmentStatus.Cold));
    }

    public async Task<IReadOnlyList<ArchiveSegment>> GetSegmentsBeforeAsync(
        string cutoffDay, CancellationToken cancellationToken = default)
    {
        using var connection = _db.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            $"SELECT {SegmentColumns} FROM archive_segments WHERE day < @cutoffDay ORDER BY day;";
        command.Parameters.AddWithValue("@cutoffDay", cutoffDay);
        return await ReadSegmentsAsync(command, cancellationToken);
    }

    public async Task DeleteSegmentAsync(string day, CancellationToken cancellationToken = default)
    {
        await EvictAsync(day, cancellationToken);

        // cache rows once more, for an extraction that got in since: events_cache.segment_day references
        // archive_segments(day)
        using var connection = _db.OpenConnection();
        using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            "DELETE FROM events_cache WHERE segment_day = @day; DELETE FROM archive_segments WHERE day = @day;";
        command.Parameters.AddWithValue("@day", day);
        await command.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public Task<long> DeleteHotEventsBeforeAsync(
        string cutoffTimestamp, CancellationToken cancellationToken = default) =>
        _steps.DeleteAsync("events", "timestamp < @cutoff", cancellationToken, ("@cutoff", cutoffTimestamp));

    public Task<long> DeleteHotEventsOfDayAsync(string day, CancellationToken cancellationToken = default) =>
        _steps.DeleteAsync("events", OfDay, cancellationToken, ("@day", day));

    public async Task<string?> GetOldestDataDayAsync(CancellationToken cancellationToken = default) =>
        (await GetDataDaysAsync(cancellationToken)).FirstOrDefault(IsRealDay);

    public async Task<IReadOnlyList<string>> GetUnreadableDataDaysAsync(
        CancellationToken cancellationToken = default) =>
        (await GetDataDaysAsync(cancellationToken)).Where(day => !IsRealDay(day)).ToList();

    private async Task<IReadOnlyList<string>> GetDataDaysAsync(CancellationToken cancellationToken)
    {
        using var connection = _db.OpenConnection();
        using var command = connection.CreateCommand();
        // spans count because they fill the same file as the events
        command.CommandText =
            "SELECT substr(timestamp, 1, 10) AS day FROM events " +
            "UNION " +
            "SELECT substr(start_timestamp, 1, 10) AS day FROM spans " +
            "ORDER BY day;";
        var days = new List<string>();
        using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            days.Add(reader.GetString(0));
        }
        return days;
    }

    private static bool IsRealDay(string day) =>
        DateOnly.TryParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);

    public Task IncrementalVacuumAsync(CancellationToken cancellationToken = default) =>
        _steps.VacuumAsync(cancellationToken);

    public async Task CompactAsync(CancellationToken cancellationToken = default)
    {
        // checkpoint, reclaim, checkpoint again: incremental_vacuum itself writes to the WAL,
        // so one pass would leave the freed space sitting outside the file it is measured by
        await CheckpointAsync(cancellationToken);
        await _steps.VacuumAsync(cancellationToken);
        await CheckpointAsync(cancellationToken);
    }

    private async Task CheckpointAsync(CancellationToken cancellationToken)
    {
        using var connection = _db.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    internal static string DayStart(string day) => day + "T00:00:00.0000000Z";

    private static async Task<IReadOnlyList<ArchiveSegment>> ReadSegmentsAsync(
        SqliteCommand command, CancellationToken cancellationToken)
    {
        var segments = new List<ArchiveSegment>();
        using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            segments.Add(ReadSegment(reader));
        }
        return segments;
    }

    private static ArchiveSegment ReadSegment(SqliteDataReader reader) => new(
        reader.GetString(0),
        reader.GetString(1),
        reader.GetInt64(2),
        reader.GetInt64(3),
        reader.GetInt64(4),
        reader.GetString(5),
        reader.IsDBNull(6) ? null : reader.GetString(6),
        reader.IsDBNull(7) ? null : reader.GetString(7));
}
