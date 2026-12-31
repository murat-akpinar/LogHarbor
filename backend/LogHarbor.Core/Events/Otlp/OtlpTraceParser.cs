using System.Text;
using Google.Protobuf;
using OpenTelemetry.Proto.Collector.Trace.V1;
using OpenTelemetry.Proto.Common.V1;
using System.Text.Json.Nodes;
using LogHarbor.Core.Storage;
using OtlpSpan = OpenTelemetry.Proto.Trace.V1.Span;
using SpanKind = OpenTelemetry.Proto.Trace.V1.Span.Types.SpanKind;
using StatusCode = OpenTelemetry.Proto.Trace.V1.Status.Types.StatusCode;

namespace LogHarbor.Core.Events.Otlp;

/// <summary>The mapped spans plus what was dropped; feeds the OTLP partial_success response.</summary>
public sealed record OtlpTraceParseResult(
    IReadOnlyList<Span> Spans, long RejectedSpans, string? ErrorMessage);

/// <summary>Maps OTLP spans to Span rows (docs/ingestion-otlp.md). A span with no usable
/// trace/span id, or larger than MaxEventBytes, is rejected rather than stored.</summary>
public static class OtlpTraceParser
{
    internal const string ServiceNameKey = "service.name";

    public static OtlpTraceParseResult Parse(
        ExportTraceServiceRequest request, DateTimeOffset serverTime, int maxSpanBytes)
    {
        var spans = new List<Span>();
        long invalid = 0;
        long overBudget = 0;
        var budget = new ResourceCopyBudget();
        var ingestedAt = ClefParser.FormatTimestamp(serverTime);

        foreach (var resourceSpans in request.ResourceSpans)
        {
            var service = ResolveService(resourceSpans.Resource?.Attributes);
            // the only part of the resource a span row keeps
            var serviceBytes = service is null ? 0 : Encoding.UTF8.GetByteCount(service);
            foreach (var scopeSpans in resourceSpans.ScopeSpans)
            {
                foreach (var span in scopeSpans.Spans)
                {
                    var traceId = TraceIds.FromTraceBytes(span.TraceId);
                    var spanId = TraceIds.FromSpanBytes(span.SpanId);
                    if (traceId is null || spanId is null
                        || (long)span.CalculateSize() + serviceBytes > maxSpanBytes)
                    {
                        invalid++;
                        continue;
                    }
                    if (!budget.TrySpend(ResourceCopyBudget.RowOverhead + serviceBytes))
                    {
                        overBudget++;
                        continue;
                    }
                    spans.Add(MapSpan(span, traceId, spanId, service, serverTime, ingestedAt));
                }
            }
        }

        return new OtlpTraceParseResult(spans, invalid + overBudget,
            DescribeRejections(invalid, overBudget, maxSpanBytes));
    }

    private static string? DescribeRejections(long invalid, long overBudget, int maxSpanBytes)
    {
        var reasons = new List<string>();
        if (invalid > 0)
        {
            reasons.Add($"{invalid} span(s) rejected (missing id or exceeded MaxEventBytes {maxSpanBytes}, service.name included).");
        }
        if (overBudget > 0)
        {
            reasons.Add($"{overBudget} span(s) dropped: rows and their copies of service.name passed " +
                $"{ResourceCopyBudget.MaxSize} bytes; send smaller batches.");
        }
        return reasons.Count > 0 ? string.Join(" ", reasons) : null;
    }

    private static Span MapSpan(
        OtlpSpan span, string traceId, string spanId, string? service,
        DateTimeOffset serverTime, string ingestedAt)
    {
        var attributes = new JsonObject();
        foreach (var attribute in span.Attributes)
        {
            attributes[attribute.Key] = OtlpValues.ToJsonNode(attribute.Value);
        }

        var duration = span.EndTimeUnixNano > span.StartTimeUnixNano
            ? (span.EndTimeUnixNano - span.StartTimeUnixNano) / 1_000_000.0
            : 0;

        return new Span(
            Id: 0,
            TraceId: traceId,
            SpanId: spanId,
            ParentSpanId: TraceIds.FromSpanBytes(span.ParentSpanId),
            Name: span.Name,
            Kind: MapKind(span.Kind),
            Service: service,
            StartTimestamp: ClefParser.FormatTimestamp(ResolveStart(span.StartTimeUnixNano, serverTime)),
            DurationMs: duration,
            StatusCode: MapStatus(span.Status?.Code),
            StatusMessage: string.IsNullOrEmpty(span.Status?.Message) ? null : span.Status!.Message,
            Attributes: attributes.Count > 0 ? attributes.ToJsonString() : null,
            IngestedAt: ingestedAt);
    }

    private static string MapKind(SpanKind kind) => kind switch
    {
        SpanKind.Internal => "internal",
        SpanKind.Server => "server",
        SpanKind.Client => "client",
        SpanKind.Producer => "producer",
        SpanKind.Consumer => "consumer",
        _ => "unspecified",
    };

    private static string MapStatus(StatusCode? code) => code switch
    {
        StatusCode.Ok => "ok",
        StatusCode.Error => "error",
        _ => "unset",
    };

    private static string? ResolveService(IEnumerable<KeyValue>? attributes)
    {
        if (attributes is null)
        {
            return null;
        }
        foreach (var attribute in attributes)
        {
            if (attribute.Key == ServiceNameKey
                && attribute.Value.ValueCase == AnyValue.ValueOneofCase.StringValue)
            {
                return attribute.Value.StringValue;
            }
        }
        return null;
    }

    /// <summary>Empty start clock falls back to the server clock; far-future clocks are clamped
    /// exactly like log timestamps.</summary>
    private static DateTimeOffset ResolveStart(ulong startNanos, DateTimeOffset serverTime)
    {
        if (startNanos == 0)
        {
            return serverTime;
        }
        var parsed = DateTimeOffset.UnixEpoch.AddTicks((long)(startNanos / 100));
        return ClefParser.ClampFuture(parsed, serverTime);
    }

}
