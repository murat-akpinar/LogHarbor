using LogHarbor.Core.Events;
using Microsoft.Data.Sqlite;

namespace LogHarbor.Core.Storage;

public sealed class SqliteSpanStore : ISpanStore
{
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
            name.Value = Clean(span.Name, MaxNameLength);
            kind.Value = span.Kind;
            service.Value = (object?)CleanOrNull(span.Service, MaxNameLength) ?? DBNull.Value;
            start.Value = span.StartTimestamp;
            duration.Value = span.DurationMs;
            statusCode.Value = span.StatusCode;
            statusMessage.Value = (object?)CleanOrNull(span.StatusMessage, MaxStatusMessageLength) ?? DBNull.Value;
            attributes.Value = (object?)span.Attributes ?? DBNull.Value;
            ingestedAt.Value = span.IngestedAt;
            project.Value = (object?)CleanOrNull(span.Project, MaxNameLength) ?? DBNull.Value;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    // Every page that lists spans reads these, and a sender may fill each up to MaxEventBytes. Cut
    // and cleaned here rather than in the parser: redaction runs in between and has to see secrets
    // as they were sent.
    private const int MaxNameLength = 1000;
    private const int MaxStatusMessageLength = 2000;

    // A line break or tab parts two words, and dropping it like the rest would join them. Cut first:
    // this runs once per span with the write lock held, on names one resource gives to all of them.
    private static string Clean(string text, int maxLength) =>
        DisplayName.Clean(Cut(text, maxLength * 2).ReplaceLineEndings(" ").Replace('\t', ' '), maxLength);

    private static string? CleanOrNull(string? text, int maxLength) =>
        text is not null && Clean(text, maxLength) is { Length: > 0 } clean ? clean : null;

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

    // each span may carry MaxEventBytes of attributes, so the span limit alone allows over 1 GB
    private const int MaxTraceAttributeBytes = 16 * 1024 * 1024;

    // Sizes are added up before any attribute is read: sorting the rows themselves would carry all
    // of them along. Smallest first, so that a few bloated spans cannot take the room of the rest.
    // Text is cut to what Clean looks at, for rows stored before it was cut on the way in.
    private static readonly string TraceQuery =
        "WITH picked AS (SELECT id, COALESCE(octet_length(attributes), 0) AS size FROM spans " +
        "WHERE trace_id = @traceId ORDER BY start_timestamp, id LIMIT @limit), " +
        "sized AS (SELECT id, size, SUM(size) OVER (ORDER BY size, id) <= @maxBytes AS fits FROM picked) " +
        $"SELECT s.id, s.trace_id, s.span_id, s.parent_span_id, substr(s.name, 1, {MaxNameLength * 2}), s.kind, " +
        $"substr(s.service, 1, {MaxNameLength * 2}), s.start_timestamp, s.duration_ms, s.status_code, " +
        $"substr(s.status_message, 1, {MaxStatusMessageLength * 2}), CASE WHEN p.fits THEN s.attributes END, " +
        $"s.ingested_at, substr(s.project, 1, {MaxNameLength * 2}), p.size > 0 AND NOT p.fits " +
        "FROM sized p JOIN spans s ON s.id = p.id ORDER BY s.start_timestamp, s.id;";

    public async Task<TraceSpanPage> GetTraceAsync(
        string traceId, CancellationToken cancellationToken = default)
    {
        using var connection = _db.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = TraceQuery;
        command.Parameters.AddWithValue("@traceId", traceId);
        // the extra row tells whether there are more
        command.Parameters.AddWithValue("@limit", MaxTraceSpans + 1);
        command.Parameters.AddWithValue("@maxBytes", MaxTraceAttributeBytes);

        var spans = new List<Span>();
        using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            // cleaned again: rows from before names were cleaned on the way in stay for RetentionDays
            spans.Add(new Span(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                Clean(reader.GetString(4), MaxNameLength),
                reader.GetString(5),
                CleanOrNull(reader.IsDBNull(6) ? null : reader.GetString(6), MaxNameLength),
                reader.GetString(7),
                reader.GetDouble(8),
                reader.GetString(9),
                CleanOrNull(reader.IsDBNull(10) ? null : reader.GetString(10), MaxStatusMessageLength),
                reader.IsDBNull(11) ? null : reader.GetString(11),
                reader.GetString(12),
                CleanOrNull(reader.IsDBNull(13) ? null : reader.GetString(13), MaxNameLength),
                AttributesOmitted: reader.GetBoolean(14)));
        }
        return new TraceSpanPage(spans.Take(MaxTraceSpans).ToList(), spans.Count > MaxTraceSpans);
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

    private const string InWindow = "s.start_timestamp >= @from AND s.start_timestamp < @to";

    // The window's own spans come first and always fit. What the same traces have elsewhere is
    // limited apart from them: a sender that reuses one trace id brings its whole history along,
    // and under one shared limit that history pushed everybody else's requests out.
    private static string TrafficQuery(string own) =>
        $"SELECT {TrafficColumns} FROM spans s WHERE {own} " +
        "UNION ALL " +
        $"SELECT * FROM (SELECT {TrafficColumns} " +
        $"FROM (SELECT DISTINCT s.trace_id FROM spans s WHERE {own}) t " +
        "CROSS JOIN spans s ON s.trace_id = t.trace_id " +
        $"WHERE NOT ({own}) LIMIT @maxSpans);";

    /// <summary>Names are whatever a sender wrote, so what is walked to find a window's is capped.
    /// Past it a name is listed only when its spans are among those read, and can still be chosen.</summary>
    private const int MaxStoredProjects = 1000;

    /// <summary>Stored spellings of one shown name (DisplayName) read together. SQLite refuses an
    /// expression a thousand terms deep, and one is the normal case.</summary>
    private const int MaxSpellings = 100;

    // jumps from one name to the next in ix_spans_project; DISTINCT would read every span
    private static readonly string ProjectsQuery =
        "WITH RECURSIVE named(project) AS (SELECT MIN(project) FROM spans UNION ALL " +
        "SELECT (SELECT MIN(s.project) FROM spans s WHERE s.project > named.project) FROM named " +
        $"WHERE named.project IS NOT NULL LIMIT {MaxStoredProjects}) " +
        $"SELECT n.project, substr(n.project, 1, {MaxReadNameLength}) FROM named n WHERE n.project IS NOT NULL " +
        $"AND EXISTS (SELECT 1 FROM spans s WHERE s.project = n.project AND {InWindow}) " +
        $"UNION ALL SELECT NULL, NULL WHERE EXISTS (SELECT 1 FROM spans s WHERE s.project IS NULL AND {InWindow});";

    public async Task<TrafficSpans> GetTrafficAsync(
        DateTimeOffset from, DateTimeOffset to, int maxSpans, string? project = null,
        CancellationToken cancellationToken = default)
    {
        using var connection = _db.OpenConnection();
        // one snapshot for all reads: spans arriving in between would pass the limit just measured
        using var transaction = connection.BeginTransaction(deferred: true);
        var stored = await ReadProjectsAsync(connection, from, to, cancellationToken);
        var projects = stored.Select(name => name.Shown).Distinct().ToList();
        // the name itself first: both caps keep what sorts first, and whoever holds an ingestion
        // key could fill them with other names until this one was not looked for at all
        string?[] asChosen = project is null ? [] : project.Length == 0 ? [null, ""] : [project];
        var spellings = asChosen
            .Union(stored.Where(name => name.Shown == project).Select(name => name.Stored))
            .Take(MaxSpellings)
            .ToList();

        using var command = connection.CreateCommand();
        var own = InWindow;
        if (project is not null)
        {
            // IS and not =, so that it finds the spans without a project as well
            own += $" AND ({string.Join(" OR ", spellings.Select((_, index) => $"s.project IS @project{index}"))})";
            for (var index = 0; index < spellings.Count; index++)
            {
                command.Parameters.AddWithValue($"@project{index}", (object?)spellings[index] ?? DBNull.Value);
            }
        }
        command.Parameters.AddWithValue("@from", ClefParser.FormatTimestamp(from));
        command.Parameters.AddWithValue("@to", ClefParser.FormatTimestamp(to));
        command.Parameters.AddWithValue("@maxSpans", maxSpans);

        var newestLeftOut = await FindNewestLeftOutAsync(command, own, cancellationToken);
        var start = newestLeftOut?.AddTicks(1) ?? from;
        command.Parameters["@from"].Value = ClefParser.FormatTimestamp(start);
        command.CommandText = TrafficQuery(own);
        return new TrafficSpans(
            await ReadTrafficAsync(command, cancellationToken), start, newestLeftOut is not null, projects);
    }

    private static async Task<List<TrafficSpan>> ReadTrafficAsync(
        SqliteCommand command, CancellationToken cancellationToken)
    {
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
        return spans;
    }

    /// <summary>The projects with a span in the window, as stored and as shown; none is null and "".</summary>
    private static async Task<List<(string? Stored, string Shown)>> ReadProjectsAsync(
        SqliteConnection connection, DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.CommandText = ProjectsQuery;
        command.Parameters.AddWithValue("@from", ClefParser.FormatTimestamp(from));
        command.Parameters.AddWithValue("@to", ClefParser.FormatTimestamp(to));

        var projects = new List<(string? Stored, string Shown)>();
        using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            projects.Add(reader.IsDBNull(0) ? (null, "") : (reader.GetString(0), DisplayName.Clean(reader.GetString(1))));
        }
        return projects;
    }

    /// <summary>Start of the newest span that does not fit in @maxSpans; null when all of them fit.</summary>
    private static async Task<DateTimeOffset?> FindNewestLeftOutAsync(
        SqliteCommand command, string own, CancellationToken cancellationToken)
    {
        command.CommandText =
            $"SELECT s.start_timestamp FROM spans s WHERE {own} " +
            "ORDER BY s.start_timestamp DESC LIMIT 1 OFFSET @maxSpans;";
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

    public async Task<long> DeleteSpansOfDayAsync(string day, CancellationToken cancellationToken = default)
    {
        using var connection = _db.OpenConnection();
        using var command = connection.CreateCommand();
        // by prefix, for the reasons given at SqliteArchiveStore.OfDay
        command.CommandText =
            "DELETE FROM spans WHERE start_timestamp >= @day AND start_timestamp < @day || '~';";
        command.Parameters.AddWithValue("@day", day);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
