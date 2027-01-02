namespace LogHarbor.Core.Storage;

/// <summary>The part of a span the traffic summary reads. Peer is what an outgoing call names as
/// its far end, null for every other span.</summary>
public sealed record TrafficSpan(
    string TraceId, string SpanId, string? ParentSpanId, string Name, string? Service, string? Peer,
    string StartTimestamp, double DurationMs, bool Failed, string? Project = null);

/// <summary>Every trace that touched [From, to), with its spans from outside it. When Truncated,
/// From is later than what was asked for. Projects are all those with a span in the window as asked
/// for, by the name a reader sees; spans without one count as "".</summary>
public sealed record TrafficSpans(IReadOnlyList<TrafficSpan> Spans, DateTimeOffset From, bool Truncated,
    IReadOnlyList<string> Projects);

/// <summary>The first spans of one trace. HasMore says later ones were left out.</summary>
public sealed record TraceSpanPage(IReadOnlyList<Span> Spans, bool HasMore);

public interface ISpanStore
{
    /// <summary>Writes all spans in one transaction; all or nothing.</summary>
    Task WriteBatchAsync(IReadOnlyList<Span> spans, CancellationToken cancellationToken = default);

    /// <summary>The first 5000 spans of a trace, ordered by start_timestamp then id. Past a total size the largest
    /// attributes are left out, and those spans say so (AttributesOmitted).</summary>
    Task<TraceSpanPage> GetTraceAsync(string traceId, CancellationToken cancellationToken = default);

    /// <summary>The traces with a span in [from, to). Past maxSpans spans the window is shortened
    /// from its old end, so what is returned is complete rather than sampled. At most maxSpans more
    /// come from outside the window, enough unless a sender keeps reusing one trace id. With a project
    /// only its own spans count towards the window's limit, and its traces still come whole; "" means
    /// the spans without one.</summary>
    Task<TrafficSpans> GetTrafficAsync(
        DateTimeOffset from, DateTimeOffset to, int maxSpans, string? project = null,
        CancellationToken cancellationToken = default);

    /// <summary>Deletes spans that started before cutoffUtc; returns the count removed.</summary>
    Task<long> DeleteSpansOlderThanAsync(string cutoffUtc, CancellationToken cancellationToken = default);

    /// <summary>Deletes the spans that started on exactly this UTC day; returns the count removed.</summary>
    Task<long> DeleteSpansOfDayAsync(string day, CancellationToken cancellationToken = default);
}
