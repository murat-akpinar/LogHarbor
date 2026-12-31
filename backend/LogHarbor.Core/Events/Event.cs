using System.Text.Json.Serialization;

namespace LogHarbor.Core.Events;

/// <summary>One structured log entry (docs/data-model.md). Timestamps are UTC ISO-8601 strings.
/// TraceId/SpanId are lowercase W3C hex; trailing defaults keep pre-trace call sites valid.</summary>
/// <param name="Overridden">What repeated properties held before their last value, for redaction
/// to look for in the message (PropertyBag). Never stored and never sent.</param>
/// <param name="Withheld">For the same purpose, the resource attributes an OTLP record was stored
/// without; one string shared by every such record of the resource.</param>
public sealed record Event(
    long Id,
    string Timestamp,
    string Level,
    string Message,
    string? MessageTemplate,
    string? Properties,
    string? Exception,
    string IngestedAt,
    string? TraceId = null,
    string? SpanId = null,
    [property: JsonIgnore] string? Overridden = null,
    [property: JsonIgnore] string? Withheld = null);
