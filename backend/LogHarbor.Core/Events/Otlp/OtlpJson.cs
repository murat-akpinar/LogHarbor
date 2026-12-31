using System.Text.Json;
using System.Text.Json.Nodes;
using Google.Protobuf;
using OpenTelemetry.Proto.Collector.Logs.V1;
using OpenTelemetry.Proto.Collector.Trace.V1;

namespace LogHarbor.Core.Events.Otlp;

/// <summary>
/// Parses OTLP/JSON payloads. The OTLP spec encodes trace_id/span_id as HEX strings in JSON,
/// deviating from proto3 JSON (base64 for bytes), so those fields are transcoded to base64
/// before Google.Protobuf's JsonParser sees the document.
/// </summary>
public static class OtlpJson
{
    // collectors may send fields from newer proto revisions; ignoring them is forward compatibility
    private static readonly JsonParser Parser =
        new(JsonParser.Settings.Default.WithIgnoreUnknownFields(true));

    private const string UnreadableField = "a field holds a value OTLP cannot read";

    // a repeated key would throw out of the id rewrite below, long after the parse succeeded
    private static readonly JsonDocumentOptions UniqueKeys = new() { AllowDuplicateProperties = false };

    public static bool TryParse(string json, out ExportLogsServiceRequest? request, out string? error) =>
        TryParse(json, RewriteHexIds, out request, out error);

    public static bool TryParseTraces(string json, out ExportTraceServiceRequest? request, out string? error) =>
        TryParse(json, RewriteSpanHexIds, out request, out error);

    private static bool TryParse<T>(
        string json, Action<JsonObject> rewriteIds, out T? request, out string? error)
        where T : class, IMessage, new()
    {
        request = null;
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(json, documentOptions: UniqueKeys);
        }
        // InvalidOperationException: half a surrogate pair in a name compared with the others
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            error = "invalid JSON";
            return false;
        }
        if (root is not JsonObject rootObject)
        {
            error = "payload must be a JSON object";
            return false;
        }

        try
        {
            rewriteIds(rootObject);
        }
        catch (FormatException ex)
        {
            // our own text, which names the field and not its value
            error = ex.Message;
            return false;
        }
        catch (InvalidOperationException)
        {
            // a string holding half a surrogate pair parses, then throws when it is read
            error = UnreadableField;
            return false;
        }

        request = ParseMessage<T>(rootObject);
        error = request is null ? UnreadableField : null;
        return request is not null;
    }

    /// <summary>Null when the payload is not the message. The parser's own text is dropped: it
    /// quotes the value it choked on, and ours is logged, stored and returned without passing
    /// redaction (docs/redaction.md).</summary>
    private static T? ParseMessage<T>(JsonObject root) where T : class, IMessage, new()
    {
        try
        {
            return Parser.Parse<T>(root.ToJsonString());
        }
        // IOException: the base of both InvalidProtocolBufferException and InvalidJsonException
        catch (Exception ex) when (ex is FormatException or IOException or InvalidOperationException)
        {
            return null;
        }
    }

    private static void RewriteSpanHexIds(JsonObject root)
    {
        foreach (var resourceSpans in ArrayOf(root, "resourceSpans", "resource_spans"))
        {
            foreach (var scopeSpans in ArrayOf(resourceSpans, "scopeSpans", "scope_spans"))
            {
                foreach (var span in ArrayOf(scopeSpans, "spans", "spans"))
                {
                    RewriteId(span, "traceId", "trace_id");
                    RewriteId(span, "spanId", "span_id");
                    RewriteId(span, "parentSpanId", "parent_span_id");
                }
            }
        }
    }

    private static void RewriteHexIds(JsonObject root)
    {
        foreach (var resourceLogs in ArrayOf(root, "resourceLogs", "resource_logs"))
        {
            foreach (var scopeLogs in ArrayOf(resourceLogs, "scopeLogs", "scope_logs"))
            {
                foreach (var record in ArrayOf(scopeLogs, "logRecords", "log_records"))
                {
                    RewriteId(record, "traceId", "trace_id");
                    RewriteId(record, "spanId", "span_id");
                }
            }
        }
    }

    // JsonParser accepts both camelCase and original snake_case field names; so must this walk
    private static IEnumerable<JsonObject> ArrayOf(JsonObject parent, string camel, string snake)
    {
        var array = parent[camel] as JsonArray ?? parent[snake] as JsonArray;
        if (array is null)
        {
            yield break;
        }
        foreach (var item in array)
        {
            if (item is JsonObject itemObject)
            {
                yield return itemObject;
            }
        }
    }

    private static void RewriteId(JsonObject record, string camel, string snake)
    {
        var key = record.ContainsKey(camel) ? camel : snake;
        if (record[key] is not JsonValue value || !value.TryGetValue<string>(out var hex))
        {
            return;
        }
        if (hex.Length == 0)
        {
            record.Remove(key);
            return;
        }
        byte[] bytes;
        try
        {
            bytes = Convert.FromHexString(hex);
        }
        catch (FormatException)
        {
            throw new FormatException($"{camel} must be a hex string");
        }
        record[key] = Convert.ToBase64String(bytes);
    }
}
