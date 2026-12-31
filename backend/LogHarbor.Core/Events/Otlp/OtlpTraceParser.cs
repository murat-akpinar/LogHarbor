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
    internal const string ServiceNamespaceKey = "service.namespace";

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
            // the only parts of the resource a span row keeps
            var origin = new Origin(
                FindText(resourceSpans.Resource?.Attributes, ServiceNameKey),
                FindText(resourceSpans.Resource?.Attributes, ServiceNamespaceKey));
            var originBytes = SizeOf(origin.Service) + SizeOf(origin.Project);
            foreach (var scopeSpans in resourceSpans.ScopeSpans)
            {
                foreach (var span in scopeSpans.Spans)
                {
                    var traceId = TraceIds.FromTraceBytes(span.TraceId);
                    var spanId = TraceIds.FromSpanBytes(span.SpanId);
                    if (traceId is null || spanId is null
                        || (long)span.CalculateSize() + originBytes > maxSpanBytes)
                    {
                        invalid++;
                        continue;
                    }
                    if (!budget.TrySpend(ResourceCopyBudget.RowOverhead + originBytes))
                    {
                        overBudget++;
                        continue;
                    }
                    spans.Add(MapSpan(span, traceId, spanId, origin, serverTime, ingestedAt));
                }
            }
        }

        return new OtlpTraceParseResult(spans, invalid + overBudget,
            DescribeRejections(invalid, overBudget, maxSpanBytes));
    }

    private sealed record Origin(string? Service, string? Project);

    private static int SizeOf(string? text) => text is null ? 0 : Encoding.UTF8.GetByteCount(text);

    private static string? DescribeRejections(long invalid, long overBudget, int maxSpanBytes)
    {
        var reasons = new List<string>();
        if (invalid > 0)
        {
            reasons.Add($"{invalid} span(s) rejected (missing id or exceeded MaxEventBytes {maxSpanBytes}, service.name and service.namespace included).");
        }
        if (overBudget > 0)
        {
            reasons.Add($"{overBudget} span(s) dropped: rows and their copies of service.name and service.namespace passed " +
                $"{ResourceCopyBudget.MaxSize} bytes; send smaller batches.");
        }
        return reasons.Count > 0 ? string.Join(" ", reasons) : null;
    }

    private static Span MapSpan(
        OtlpSpan span, string traceId, string spanId, Origin origin,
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
            Service: origin.Service,
            StartTimestamp: ClefParser.FormatTimestamp(ResolveStart(span.StartTimeUnixNano, serverTime)),
            DurationMs: duration,
            StatusCode: MapStatus(span.Status?.Code),
            StatusMessage: string.IsNullOrEmpty(span.Status?.Message) ? null : span.Status!.Message,
            Attributes: attributes.Count > 0 ? attributes.ToJsonString() : null,
            IngestedAt: ingestedAt,
            Project: origin.Project);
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

    private static string? FindText(IEnumerable<KeyValue>? attributes, string key)
    {
        if (attributes is null)
        {
            return null;
        }
        foreach (var attribute in attributes)
        {
            if (attribute.Key == key
                && attribute.Value?.ValueCase == AnyValue.ValueOneofCase.StringValue)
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
