using LogHarbor.Core.Events;
using Microsoft.Data.Sqlite;

namespace LogHarbor.Core.Storage;

public sealed class SqliteSpanStore : ISpanStore
{
    private const string Columns =
        "id, trace_id, span_id, parent_span_id, name, kind, service, " +
        "start_timestamp, duration_ms, status_code, status_message, attributes, ingested_at, project";

    private readonly LogHarborDb _db;

    public SqliteSpanStore(LogHarborDb db) => _db = db;

    public async Task WriteBatchAsync(
        IReadOnlyList<Span> spans, CancellationToken cancellationToken = default)
    {
        if (spans.Count == 0)
        {
            return;
        }

        using var connection = _db.OpenConnection();
        using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        // OTLP is at-least-once: a retried batch must land once, not twice (migration 012)
        command.CommandText =
            "INSERT INTO spans (trace_id, span_id, parent_span_id, name, kind, service, " +
            "start_timestamp, duration_ms, status_code, status_message, attributes, ingested_at, project) " +
            "VALUES (@traceId, @spanId, @parentSpanId, @name, @kind, @service, " +
            "@start, @duration, @statusCode, @statusMessage, @attributes, @ingestedAt, @project) " +
            "ON CONFLICT(trace_id, span_id) DO NOTHING;";

        var traceId = command.Parameters.Add("@traceId", SqliteType.Text);
        var spanId = command.Parameters.Add("@spanId", SqliteType.Text);
        var parentSpanId = command.Parameters.Add("@parentSpanId", SqliteType.Text);
        var name = command.Parameters.Add("@name", SqliteType.Text);
        var kind = command.Parameters.Add("@kind", SqliteType.Text);
        var service = command.Parameters.Add("@service", SqliteType.Text);
        var start = command.Parameters.Add("@start", SqliteType.Text);
        var duration = command.Parameters.Add("@duration", SqliteType.Real);
        var statusCode = command.Parameters.Add("@statusCode", SqliteType.Text);
        var statusMessage = command.Parameters.Add("@statusMessage", SqliteType.Text);
        var attributes = command.Parameters.Add("@attributes", SqliteType.Text);
        var ingestedAt = command.Parameters.Add("@ingestedAt", SqliteType.Text);
        var project = command.Parameters.Add("@project", SqliteType.Text);

        foreach (var span in spans)
        {
            traceId.Value = span.TraceId;
            spanId.Value = span.SpanId;
            parentSpanId.Value = (object?)span.ParentSpanId ?? DBNull.Value;
            name.Value = Cut(span.Name, MaxNameLength);
            kind.Value = span.Kind;
            service.Value = span.Service is null ? DBNull.Value : Cut(span.Service, MaxNameLength);
            start.Value = span.StartTimestamp;
            duration.Value = span.DurationMs;
            statusCode.Value = span.StatusCode;
            statusMessage.Value =
                span.StatusMessage is null ? DBNull.Value : Cut(span.StatusMessage, MaxStatusMessageLength);
            attributes.Value = (object?)span.Attributes ?? DBNull.Value;
            ingestedAt.Value = span.IngestedAt;
            project.Value = span.Project is null ? DBNull.Value : Cut(span.Project, MaxNameLength);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    // Every page that lists spans reads these, and a sender may fill each up to MaxEventBytes. Cut
    // here rather than in the parser: redaction runs in between and has to see secrets whole.
    private const int MaxNameLength = 1000;
    private const int MaxStatusMessageLength = 2000;

    private static string Cut(string text, int maxLength)
    {
        if (text.Length <= maxLength)
        {
            return text;
        }
        // never through the middle of a character
        return text[..(char.IsHighSurrogate(text[maxLength - 1]) ? maxLength - 1 : maxLength)];
    }

    // a correct trace is bounded, but a misconfigured sender reusing one trace id would turn
    // a single page load into the whole spans table
    private const int MaxTraceSpans = 5000;

    public async Task<IReadOnlyList<Span>> GetTraceAsync(
        string traceId, CancellationToken cancellationToken = default)
    {
        using var connection = _db.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            $"SELECT {Columns} FROM spans WHERE trace_id = @traceId " +
            "ORDER BY start_timestamp, id LIMIT @limit;";
        command.Parameters.AddWithValue("@traceId", traceId);
        command.Parameters.AddWithValue("@limit", MaxTraceSpans);

        var spans = new List<Span>();
        using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            spans.Add(new Span(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.GetString(4),
                reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetString(6),
                reader.GetString(7),
                reader.GetDouble(8),
                reader.GetString(9),
                reader.IsDBNull(10) ? null : reader.GetString(10),
                reader.IsDBNull(11) ? null : reader.GetString(11),
                reader.GetString(12),
                reader.IsDBNull(13) ? null : reader.GetString(13)));
        }
        return spans;
    }

    /// <summary>OTel's names for the far end of a call, the most specific first; the same list as
    /// PEER_ATTRIBUTES in frontend/src/lib/serviceMap.ts.</summary>
    private static readonly string[] PeerAttributes =
        ["peer.service", "db.system.name", "db.system", "messaging.system"];

    /// <summary>Attributes can be MaxEventBytes each. Past this a span is not searched for its far
    /// end, and only that stop is lost when nothing there answered.</summary>
    private const int MaxSearchedAttributeBytes = 8192;

    /// <summary>Tens of thousands of names are held at once, and the summary shows 100 characters
    /// of each (DisplayName) after dropping the ones it cannot show.</summary>
    private const int MaxReadNameLength = 200;

    private static readonly string PeerColumn =
        $"CASE WHEN s.kind IN ('client', 'producer') AND octet_length(s.attributes) <= {MaxSearchedAttributeBytes} " +
        "AND json_valid(s.attributes) THEN COALESCE(" +
        string.Join(", ", PeerAttributes.Select(key =>
            $"CASE WHEN json_type(s.attributes, '$.\"{key}\"') = 'text' " +
            $"THEN NULLIF(substr(json_extract(s.attributes, '$.\"{key}\"'), 1, {MaxReadNameLength}), '') END")) +
        ") END";

    private static readonly string TrafficColumns =
        $"s.trace_id, s.span_id, s.parent_span_id, substr(s.name, 1, {MaxReadNameLength}), " +
        $"substr(s.service, 1, {MaxReadNameLength}), {PeerColumn}, s.start_timestamp, s.duration_ms, s.status_code, " +
        $"substr(s.project, 1, {MaxReadNameLength})";

    // The window's own spans come first and always fit. What the same traces have outside it is
    // limited apart from them: a sender that reuses one trace id brings its whole history along,
    // and under one shared limit that history pushed everybody else's requests out.
    private static readonly string TrafficQuery =
        $"SELECT {TrafficColumns} FROM spans s WHERE s.start_timestamp >= @from AND s.start_timestamp < @to " +
        "UNION ALL " +
        $"SELECT * FROM (SELECT {TrafficColumns} " +
        "FROM (SELECT DISTINCT trace_id FROM spans WHERE start_timestamp >= @from AND start_timestamp < @to) t " +
        "CROSS JOIN spans s ON s.trace_id = t.trace_id " +
        "WHERE s.start_timestamp < @from OR s.start_timestamp >= @to LIMIT @maxSpans);";

    public async Task<TrafficSpans> GetTrafficAsync(
        DateTimeOffset from, DateTimeOffset to, int maxSpans, CancellationToken cancellationToken = default)
    {
        using var connection = _db.OpenConnection();
        // one snapshot for both reads: spans arriving in between would pass the limit just measured
        using var transaction = connection.BeginTransaction(deferred: true);
        var newestLeftOut = await FindNewestLeftOutAsync(connection, from, to, maxSpans, cancellationToken);
        var start = newestLeftOut?.AddTicks(1) ?? from;

        using var command = connection.CreateCommand();
        command.CommandText = TrafficQuery;
        command.Parameters.AddWithValue("@from", ClefParser.FormatTimestamp(start));
        command.Parameters.AddWithValue("@to", ClefParser.FormatTimestamp(to));
        command.Parameters.AddWithValue("@maxSpans", maxSpans);

        var spans = new List<TrafficSpan>();
        using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            spans.Add(new TrafficSpan(
                reader.GetString(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.GetString(6),
                reader.GetDouble(7),
                reader.GetString(8) == "error",
                reader.IsDBNull(9) ? null : reader.GetString(9)));
        }
        return new TrafficSpans(spans, start, newestLeftOut is not null);
    }

    /// <summary>Start of the newest span that does not fit in maxSpans; null when all of them fit.</summary>
    private static async Task<DateTimeOffset?> FindNewestLeftOutAsync(
        SqliteConnection connection, DateTimeOffset from, DateTimeOffset to, int maxSpans,
        CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT start_timestamp FROM spans WHERE start_timestamp >= @from AND start_timestamp < @to " +
            "ORDER BY start_timestamp DESC LIMIT 1 OFFSET @maxSpans;";
        command.Parameters.AddWithValue("@from", ClefParser.FormatTimestamp(from));
        command.Parameters.AddWithValue("@to", ClefParser.FormatTimestamp(to));
        command.Parameters.AddWithValue("@maxSpans", maxSpans);
        return await command.ExecuteScalarAsync(cancellationToken) is string text
            && TimestampParsing.TryParseUtc(text, out var start) ? start : null;
    }

    public async Task<long> DeleteSpansOlderThanAsync(
        string cutoffUtc, CancellationToken cancellationToken = default)
    {
        using var connection = _db.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM spans WHERE start_timestamp < @cutoff;";
        command.Parameters.AddWithValue("@cutoff", cutoffUtc);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
