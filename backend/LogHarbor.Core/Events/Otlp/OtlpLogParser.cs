using Google.Protobuf;
using OpenTelemetry.Proto.Collector.Logs.V1;
using OpenTelemetry.Proto.Common.V1;
using OpenTelemetry.Proto.Logs.V1;

namespace LogHarbor.Core.Events.Otlp;

/// <summary>The mapped batch plus what was dropped; feeds the OTLP partial_success response.</summary>
public sealed record OtlpParseResult(
    IReadOnlyList<Event> Events, long RejectedLogRecords, string? ErrorMessage);

/// <summary>Maps OTLP LogRecords to Events (docs/ingestion-otlp.md MAPPING).</summary>
public static class OtlpLogParser
{
    // Serilog.Sinks.OpenTelemetry carries the message template in these attributes; the text
    // becomes the message_template column (Analysis grouping), the hash adds nothing on top
    private const string TemplateAttribute = "message_template.text";
    private const string TemplateHashAttribute = "message_template.hash.md5";

    // What everything else calls the same thing. The OTel log bridges built on a structured
    // logging API — .NET's ILogger, Python's logging, Java's Log4j2 — put the unformatted
    // template under "{OriginalFormat}", which is the convention the OTel spec itself names.
    // Only Serilog's own sink uses message_template.text, so reading that one alone meant
    // every other OTel sender silently lost its template: the Analysis page grouped their
    // errors by rendered message, which is to say not at all, since the ids are in it.
    // Found by running the /send page's own OpenTelemetry snippet (2026-07-31) rather than
    // by reading anything. message_template.text still wins when both are present.
    private const string OriginalFormatAttribute = "{OriginalFormat}";

    // OTel semantic conventions for exceptions on log records
    private const string ExceptionTypeAttribute = "exception.type";
    private const string ExceptionMessageAttribute = "exception.message";
    private const string ExceptionStacktraceAttribute = "exception.stacktrace";

    public static OtlpParseResult Parse(
        ExportLogsServiceRequest request, DateTimeOffset serverTime, int maxEventBytes)
    {
        var events = new List<Event>();
        var drops = new DropCounts();
        var copies = new ResourceCopyBudget();
        var rows = new ResourceCopyBudget();
        var ingestedAt = ClefParser.FormatTimestamp(serverTime);

        foreach (var resourceLogs in request.ResourceLogs)
        {
            var resource = ResourceCopy.Of(resourceLogs.Resource?.Attributes ?? [], maxEventBytes);
            foreach (var record in resourceLogs.ScopeLogs.SelectMany(scope => scope.LogRecords))
            {
                if ((long)record.CalculateSize() + resource.WireBytes > maxEventBytes)
                {
                    drops.Oversized++;
                    continue;
                }
                // Past the limit the log is still worth keeping: a partial success is never
                // retried, so dropping it would lose it for good over repeated attributes.
                var whole = copies.TrySpend(resource.Size);
                if (!rows.TrySpend(ResourceCopyBudget.RowOverhead + (whole ? 0 : resource.ServiceSize)))
                {
                    drops.OverBudget++;
                    continue;
                }
                drops.Trimmed += whole ? 0 : 1;
                var item = MapRecord(
                    record, whole ? resource.Attributes : resource.Service, serverTime, ingestedAt);
                events.Add(whole ? item : item with { Withheld = resource.Withheld });
            }
        }

        return new OtlpParseResult(
            events, drops.Oversized + drops.OverBudget, drops.Describe(maxEventBytes));
    }

    /// <summary>A resource and what each record's copy of it costs, measured once per resource.</summary>
    private sealed record ResourceCopy(
        IReadOnlyList<KeyValue> Attributes, long WireBytes, long Size,
        IReadOnlyList<KeyValue> Service, long ServiceSize)
    {
        private string? _withheld;

        /// <summary>The attributes for redaction to look for in a record stored without them.</summary>
        public string Withheld => _withheld ??= Describe(ToBag(Attributes));

        private static string Describe(PropertyBag bag) => $"[{bag.Json ?? "null"},{bag.OverriddenJson ?? "null"}]";

        private static PropertyBag ToBag(IReadOnlyList<KeyValue> attributes)
        {
            var bag = new PropertyBag();
            foreach (var attribute in attributes)
            {
                bag.Set(attribute.Key, OtlpValues.ToJsonNode(attribute.Value));
            }
            return bag;
        }

        public static ResourceCopy Of(IReadOnlyList<KeyValue> attributes, int maxEventBytes)
        {
            var wireBytes = WireSize(attributes);
            if (wireBytes > maxEventBytes)
            {
                // every record is over the limit, so what a copy costs is never asked
                return new ResourceCopy(attributes, wireBytes, wireBytes, [], 0);
            }
            var service = attributes.Where(a => a.Key == OtlpTraceParser.ServiceNameKey).ToList();
            return new ResourceCopy(attributes, wireBytes, CopySize(attributes), service, CopySize(service));
        }

        // Tag and length prefix included: an empty attribute is two bytes, not zero, and millions
        // of them would otherwise pass every limit while each record still walks them all
        private static long WireSize(IEnumerable<KeyValue> attributes) =>
            attributes.Sum(a => (long)TagSize + CodedOutputStream.ComputeMessageSize(a));

        private const int TagSize = 1;

        // JSON escaping can store one byte as six characters, and empty values cost work per
        // record without adding to the JSON, so the larger of the two sizes counts
        private static long CopySize(IReadOnlyList<KeyValue> attributes)
        {
            var bag = ToBag(attributes);
            return Math.Max(WireSize(attributes),
                (long)(bag.Json?.Length ?? 0) + (bag.OverriddenJson?.Length ?? 0));
        }
    }

    private sealed class DropCounts
    {
        public long Oversized { get; set; }
        public long OverBudget { get; set; }
        public long Trimmed { get; set; }

        public string? Describe(int maxEventBytes)
        {
            var reasons = new List<string>();
            if (Oversized > 0)
            {
                reasons.Add($"{Oversized} log record(s) exceeded MaxEventBytes ({maxEventBytes}), " +
                    "resource attributes included.");
            }
            if (OverBudget > 0)
            {
                reasons.Add($"{OverBudget} log record(s) were more than one request may store; " +
                    "send smaller batches.");
            }
            if (Trimmed > 0)
            {
                reasons.Add($"{Trimmed} log record(s) stored with service.name as their only resource " +
                    $"attribute: copies of the resource attributes passed {ResourceCopyBudget.MaxSize} " +
                    "bytes; send smaller batches.");
            }
            return reasons.Count > 0 ? string.Join(" ", reasons) : null;
        }
    }

    private static Event MapRecord(
        LogRecord record, IReadOnlyList<KeyValue> resourceAttributes,
        DateTimeOffset serverTime, string ingestedAt)
    {
        var properties = new PropertyBag();
        foreach (var attribute in resourceAttributes)
        {
            properties.Set(attribute.Key, OtlpValues.ToJsonNode(attribute.Value));
        }

        string? messageTemplate = null;
        string? originalFormat = null;
        string? exceptionType = null;
        string? exceptionMessage = null;
        string? exceptionStacktrace = null;
        foreach (var attribute in record.Attributes)
        {
            switch (attribute.Key)
            {
                case TemplateAttribute when IsString(attribute.Value):
                    messageTemplate = attribute.Value.StringValue;
                    break;
                case OriginalFormatAttribute when IsString(attribute.Value):
                    // not applied yet: message_template.text may still arrive later in the
                    // same list and has to win, and either way this is the template rather
                    // than a property, so it never joins the property bag
                    originalFormat = attribute.Value.StringValue;
                    break;
                case TemplateHashAttribute:
                    break; // consumed: useless once the template text is a first-class column
                case ExceptionTypeAttribute when IsString(attribute.Value):
                    exceptionType = attribute.Value.StringValue;
                    break;
                case ExceptionMessageAttribute when IsString(attribute.Value):
                    exceptionMessage = attribute.Value.StringValue;
                    break;
                case ExceptionStacktraceAttribute when IsString(attribute.Value):
                    exceptionStacktrace = attribute.Value.StringValue;
                    break;
                default:
                    // record attributes win over resource attributes on key collision
                    properties.Set(attribute.Key, OtlpValues.ToJsonNode(attribute.Value));
                    break;
            }
        }

        messageTemplate ??= originalFormat;

        var message = record.Body?.ValueCase switch
        {
            AnyValue.ValueOneofCase.StringValue => record.Body.StringValue,
            null or AnyValue.ValueOneofCase.None => messageTemplate ?? "",
            // structured bodies stay searchable as their JSON text
            _ => OtlpValues.ToJsonNode(record.Body)?.ToJsonString() ?? "",
        };

        return new Event(
            Id: 0,
            Timestamp: ClefParser.FormatTimestamp(ResolveTimestamp(record, serverTime)),
            Level: MapSeverity(record.SeverityNumber, record.SeverityText),
            Message: message,
            MessageTemplate: messageTemplate,
            Properties: properties.Json,
            Exception: ComposeException(exceptionType, exceptionMessage, exceptionStacktrace),
            IngestedAt: ingestedAt,
            TraceId: TraceIds.FromTraceBytes(record.TraceId),
            SpanId: TraceIds.FromSpanBytes(record.SpanId),
            Overridden: properties.OverriddenJson);
    }

    private static bool IsString(AnyValue? value) =>
        value?.ValueCase == AnyValue.ValueOneofCase.StringValue;

    /// <summary>1-24 severity blocks map onto the six canonical levels (todo.md Phase 12-B);
    /// 0/unspecified falls back to severity_text through the shared alias map.</summary>
    private static string MapSeverity(SeverityNumber number, string severityText) => (int)number switch
    {
        >= 1 and <= 4 => "Verbose",
        >= 5 and <= 8 => "Debug",
        >= 9 and <= 12 => "Information",
        >= 13 and <= 16 => "Warning",
        >= 17 and <= 20 => "Error",
        >= 21 and <= 24 => "Fatal",
        _ => Levels.FromAlias(severityText),
    };

    /// <summary>OTLP allows both timestamps to be empty: time, then observed time, then server clock.</summary>
    private static DateTimeOffset ResolveTimestamp(LogRecord record, DateTimeOffset serverTime)
    {
        var nanos = record.TimeUnixNano != 0 ? record.TimeUnixNano : record.ObservedTimeUnixNano;
        if (nanos == 0)
        {
            return serverTime;
        }
        // ulong nanos saturate around year 2554, so AddTicks can never overflow;
        // anything far-future lands in the clamp like any other broken clock
        var parsed = DateTimeOffset.UnixEpoch.AddTicks((long)(nanos / 100));
        return ClefParser.ClampFuture(parsed, serverTime);
    }

    private static string? ComposeException(string? type, string? message, string? stacktrace)
    {
        // "{type}: {message}" matches .NET Exception.ToString(), so the Analysis page's
        // first-line-up-to-colon grouping works for OTLP events too
        var firstLine = (type, message) switch
        {
            (not null, not null) => $"{type}: {message}",
            (not null, null) => type,
            (null, not null) => message,
            _ => null,
        };
        if (firstLine is null)
        {
            return stacktrace;
        }
        return stacktrace is null ? firstLine : firstLine + "\n" + stacktrace;
    }
}
