using LogHarbor.Core.Events;
using LogHarbor.Core.Query;

namespace LogHarbor.Core.Storage;

/// <summary>From/To are normalized UTC ISO-8601 strings (string order == time order).</summary>
public sealed record EventQuery(QuerySql? Filter, string? From, string? To, long? AfterId, int Count);

/// <summary>ArchivedDays lists cold (non-hydrated) archive days the query range touches.</summary>
public sealed record EventPage(IReadOnlyList<Event> Events, bool HasMore, IReadOnlyList<string> ArchivedDays);

/// <summary>One log of a trace as a timeline draws it. Message and template are cut, and what an
/// event may carry by the hundred kilobytes is left to <see cref="IEventStore.FindAsync"/>.</summary>
public sealed record TraceEvent(
    long Id, string Timestamp, string Level, string Message, string? MessageTemplate, string? Service, string? SpanId);

public sealed record TraceEventPage(IReadOnlyList<TraceEvent> Events, bool HasMore);

public sealed record HistogramBucket(string Start, IReadOnlyDictionary<string, long> Counts);

public sealed record StatsSummary(long Total, IReadOnlyDictionary<string, long> ByLevel);

/// <summary>One time bucket of the latency series. Both figures are null where no event in the
/// bucket carried an Elapsed property, which is not the same as a bucket that was fast.</summary>
public sealed record LatencyBucket(string Start, double? AvgMs, double? P95Ms);

/// <summary>Latency over a range and across it. Sampled counts the events that carried Elapsed,
/// so a caller can tell "nothing is timed here" from "everything was quick".</summary>
public sealed record LatencyOverview(
    double? AvgMs, double? P95Ms, long Sampled, IReadOnlyList<LatencyBucket> Buckets);

/// <summary>One error group: all events sharing a CLEF message template and level.</summary>
public sealed record TopError(string Template, string Level, long Count, string FirstSeen, string LastSeen);

/// <summary>One exception group, keyed by the first line of the exception text up to ':'.</summary>
/// <summary>Location is "path:line" parsed from the latest occurrence's stack trace; null when no frame carries a file.</summary>
public sealed record TopException(
    string Type, long Count, string FirstSeen, string LastSeen, string? Location = null);

public sealed record PropertyValueCount(string Value, long Count);

/// <summary>One operation group whose current-window p95 latency regressed past its own baseline p95.</summary>
public sealed record SlowOperation(string Template, double BaselineP95, double CurrentP95, long Count);

/// <summary>Regressed groups plus why the list may be empty:
/// TimedOperationCount = groups with >= 1 timed sample in [from, to) (a setup check, not gated by minSamples);
/// ComparableOperationCount = groups with >= minSamples samples in BOTH windows (eligible for the ratio test).</summary>
public sealed record SlowOperationsResult(
    IReadOnlyList<SlowOperation> Operations, long TimedOperationCount, long ComparableOperationCount);

/// <summary>Event count for one (day-of-week, hour-of-day) cell, both UTC; DayOfWeek 0 = Sunday.</summary>
public sealed record HeatmapCell(int DayOfWeek, int Hour, long Count);

/// <summary>RED numbers for one service; P95ElapsedMs is null when no event carried Elapsed.</summary>
public sealed record ServiceOverview(string Service, long Total, long ErrorCount, double? P95ElapsedMs);

/// <summary>One operation group; P95ElapsedMs is null when no event carried Elapsed. When the
/// events carried the configured route property the group is a route — Method and Route are
/// filled and Template is the "GET /orders/{id}" label built from them; otherwise the group is a
/// message template and both are null. Grouping by template alone put every request an app makes
/// into one row, which is no answer to "which route is slow": the template is the same string for
/// all of them. Folded says the route holds {id} placeholders this server put there rather than
/// text the events carried, so a filter built from it has to match the pattern, not the literal
/// (RoutePath).</summary>
public sealed record OperationOverview(
    string Template,
    long Total,
    long ErrorCount,
    double? P95ElapsedMs,
    string? Method = null,
    string? Route = null,
    bool Folded = false,
    /// <summary>Event counts per bucket across the requested window, for the row's trend strip.
    /// It rides along with the group it describes because the alternative was one histogram
    /// request per row: fifty rows meant fifty round trips that could not even start until this
    /// query had answered.</summary>
    IReadOnlyList<long>? Trend = null);

/// <summary>Activity for one value of a user-identifying property: totals, Error+Fatal count and last-seen timestamp.</summary>
public sealed record UserActivity(
    string Value,
    long Total,
    long ErrorCount,
    string LastSeen,
    /// <summary>Event counts per bucket, for the row's trend strip. Present only when asked for;
    /// see OperationOverview.Trend for why it travels with the row.</summary>
    IReadOnlyList<long>? Trend = null);

/// <summary>One DB-query group: events sharing a query-text property value.</summary>
public sealed record QueryOverview(
    string Value, string? Connection, long Calls, long ErrorCount,
    double? TotalMs, double? AvgMs, double? P95Ms, string LastSeen);

/// <summary>
/// How far behind their own timestamps events arrived: ingested_at minus @t, in seconds, over
/// the range. Every event stores both halves already, so this needs no new instrumentation.
/// </summary>
/// <remarks>
/// What it catches: a client whose clock is wrong, a collector that stalled and dumped its
/// backlog when it recovered, and a backfill landing on days that are already archived — the
/// last of which is what stranded 22,226 rows on the test instance in July 2026, unnoticed for
/// a day because nothing looked at this.
///
/// Negative lag (an event stamped in the future relative to when it arrived) is counted
/// separately as SkewedCount rather than folded into the percentiles, where it would drag them
/// below zero and hide real lateness. Worst* describe the single latest-arriving event, so the
/// UI can point at it.
/// </remarks>
public sealed record IngestionLag(
    long Total,
    long LateCount,
    long SkewedCount,
    double P50Seconds,
    double P95Seconds,
    double MaxSeconds,
    string? WorstTimestamp,
    string? WorstIngestedAt);

public interface IEventStore
{
    /// <summary>Writes all events in a single transaction; all or nothing. Returns the ids assigned, in insertion order.</summary>
    Task<IReadOnlyList<long>> WriteBatchAsync(IReadOnlyList<Event> events, CancellationToken cancellationToken = default);

    /// <summary>Newest first (id DESC), keyset-paged via AfterId.</summary>
    Task<EventPage> QueryAsync(EventQuery query, CancellationToken cancellationToken = default);

    Task<Event?> FindAsync(long id, CancellationToken cancellationToken = default);

    /// <summary>The newest 1000 logs of a trace, newest first. Searches hot + hydrated data.</summary>
    Task<TraceEventPage> GetTraceEventsAsync(string traceId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Events among <paramref name="ids"/> that match the filter, newest first. Live tail runs each
    /// subscriber's filter through this so matching uses the same SQL semantics as search.
    /// </summary>
    Task<IReadOnlyList<Event>> MatchAsync(
        QuerySql? filter, IReadOnlyList<long> ids, CancellationToken cancellationToken = default);

    /// <summary>Splits [from, to] into equal-width buckets and counts matching events per level in each.</summary>
    Task<IReadOnlyList<HistogramBucket>> GetHistogramAsync(
        QuerySql? filter, DateTimeOffset from, DateTimeOffset to, int buckets, CancellationToken cancellationToken = default);

    /// <summary>Average and p95 of the Elapsed property over [from, to] and per equal-width bucket.</summary>
    Task<LatencyOverview> GetLatencyAsync(
        QuerySql? filter, DateTimeOffset from, DateTimeOffset to, int buckets, CancellationToken cancellationToken = default);

    Task<StatsSummary> GetSummaryAsync(
        QuerySql? filter, string fromUtc, string toUtc, CancellationToken cancellationToken = default);

    /// <summary>Counts by (message_template, level) for the given levels, most frequent first. Searches hot + hydrated data.</summary>
    Task<IReadOnlyList<TopError>> GetTopErrorsAsync(
        QuerySql? filter, string fromUtc, string toUtc, IReadOnlyList<string> levels, int limit,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Operation groups (by message template) whose current-window p95 of the numeric
    /// <paramref name="property"/> is at least <paramref name="factor"/>x the group's baseline p95
    /// (history in [baselineFromUtc, splitUtc)), most-regressed first. Guardrails: a group needs
    /// >= <paramref name="minSamples"/> timed events in each window and a baseline p95 >= <paramref name="floorMs"/>.
    /// </summary>
    Task<SlowOperationsResult> GetSlowOperationsAsync(
        QuerySql? filter, string baselineFromUtc, string splitUtc, string toUtc,
        string property, int minSamples, double floorMs, double factor, int limit,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Just the distinct exception type names in the range — no counts, no first/last seen, no
    /// sample text. The findings scan asks "which types has this server ever recorded", over all
    /// of history, and <see cref="GetTopExceptionsAsync"/> answers that at the cost of a window
    /// function and a join per type whose results it then throws away: 0.46 s against 78% of a
    /// whole one-hour scan, measured on 495k events. Being unlimited also fixes what the limit
    /// cost the caller — a rare old type past the top N read as never seen before.
    /// Searches hot + hydrated data.
    /// </summary>
    Task<IReadOnlyList<string>> GetExceptionTypesAsync(
        QuerySql? filter, string fromUtc, string toUtc, CancellationToken cancellationToken = default);

    /// <summary>Counts by exception type, most frequent first. Searches hot + hydrated data.</summary>
    Task<IReadOnlyList<TopException>> GetTopExceptionsAsync(
        QuerySql? filter, string fromUtc, string toUtc, int limit, CancellationToken cancellationToken = default);

    /// <summary>
    /// Top values of one property with counts, most frequent first. Searches hot + hydrated data.
    /// <paramref name="property"/> must be a bare identifier ([A-Za-z0-9_.]); the API boundary validates it.
    /// </summary>
    Task<IReadOnlyList<PropertyValueCount>> GetPropertyValuesAsync(
        QuerySql? filter, string fromUtc, string toUtc, string property, int limit,
        CancellationToken cancellationToken = default);

    /// <summary>Counts by (day-of-week, hour-of-day) UTC, ordered by day then hour. Searches hot + hydrated data.</summary>
    Task<IReadOnlyList<HeatmapCell>> GetHeatmapAsync(
        QuerySql? filter, string fromUtc, string toUtc, CancellationToken cancellationToken = default);

    /// <summary>
    /// Distribution of ingested_at minus @t over the range, in seconds. Events later than
    /// <paramref name="lateAfterSeconds"/> are counted as late; events stamped ahead of their own
    /// arrival are counted as skewed and left out of the percentiles. Searches hot + hydrated data.
    /// </summary>
    Task<IngestionLag> GetIngestionLagAsync(
        QuerySql? filter, string fromUtc, string toUtc, double lateAfterSeconds,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Per-service totals, Error+Fatal counts and p95 of Elapsed, largest first. Service identity
    /// is the "service.name" property (OTLP resources) falling back to "Service" (CLEF/Seq senders);
    /// events carrying neither are excluded. Searches hot + hydrated data.
    /// </summary>
    Task<IReadOnlyList<ServiceOverview>> GetServiceOverviewAsync(
        QuerySql? filter, string fromUtc, string toUtc, int limit, CancellationToken cancellationToken = default);

    /// <summary>
    /// The newest service-probe reading per (host, service), host then service order: events tagged
    /// Source = <paramref name="source"/> that carry both a "host" and a "service" property. The
    /// property names are fixed by the probe schema (docs/service-status.md), so nothing here is
    /// user-chosen. Deriving up/down from a reading is <see cref="ServiceStatus"/>'s job.
    /// Searches hot + hydrated data.
    /// </summary>
    Task<IReadOnlyList<ServiceStatusReading>> GetServiceStatusAsync(
        QuerySql? filter, string fromUtc, string toUtc, string source, int limit,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Per-operation totals, Error+Fatal counts and p95 of Elapsed, largest first. An event that
    /// carries <paramref name="routeProperty"/> is grouped as a route when it also says what
    /// happened to the request — either a verb in <paramref name="methodProperty"/> or a 4xx/5xx
    /// code in <paramref name="statusProperty"/>, which is how an exception handler logs a failure
    /// it has no verb for. Everything else falls back to its CLEF message_template, so jobs, probes
    /// and remarks about a path ("Slow request {Path}") stay on their own rows. All three property
    /// names must be bare identifiers ([A-Za-z0-9_.]); the API boundary validates them.
    /// Searches hot + hydrated data.
    /// </summary>
    /// <param name="trendBuckets">Columns in each row's trend strip. 0 skips the aggregation.</param>
    Task<IReadOnlyList<OperationOverview>> GetOperationOverviewAsync(
        QuerySql? filter, string fromUtc, string toUtc, string routeProperty, string methodProperty,
        string statusProperty, int limit, int trendBuckets = 0, CancellationToken cancellationToken = default);

    /// <summary>
    /// Per-value activity for one user-identifying <paramref name="property"/> (totals, Error+Fatal
    /// count, last-seen), largest first. Events without the property are excluded. <paramref name="property"/>
    /// must be a bare identifier ([A-Za-z0-9_.]); the API boundary validates it. Searches hot + hydrated data.
    /// </summary>
    /// <param name="trendBuckets">Columns in each row's trend strip. 0 skips the aggregation.</param>
    Task<IReadOnlyList<UserActivity>> GetUserActivityAsync(
        QuerySql? filter, string fromUtc, string toUtc, string property, int limit,
        int trendBuckets = 0, CancellationToken cancellationToken = default);

    /// <summary>
    /// Per-query stats grouped by one query-text <paramref name="property"/> (calls, Error+Fatal
    /// count, total/avg/p95 of <paramref name="durationProperty"/>, connection, last-seen),
    /// most total time first. Events without the property are excluded. All three property names
    /// must be bare identifiers ([A-Za-z0-9_.]); the API boundary validates them. Searches hot +
    /// hydrated data.
    /// </summary>
    Task<IReadOnlyList<QueryOverview>> GetQueryOverviewAsync(
        QuerySql? filter, string fromUtc, string toUtc,
        string property, string durationProperty, string connectionProperty, int limit,
        CancellationToken cancellationToken = default);

    /// <summary>Distinct property names in recent events, prefix-filtered (search-bar autocomplete).</summary>
    Task<IReadOnlyList<string>> SuggestPropertyNamesAsync(
        string prefix, int limit, CancellationToken cancellationToken = default);

    /// <summary>
    /// Distinct values of one property in recent events, prefix-filtered, each written as a literal
    /// of the query language: 42 for a number, '42' for the same digits sent as text.
    /// </summary>
    Task<IReadOnlyList<string>> SuggestPropertyValuesAsync(
        string property, string prefix, int limit, CancellationToken cancellationToken = default);
}
