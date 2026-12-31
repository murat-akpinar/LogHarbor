using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LogHarbor.Core.Events;

/// <summary>Parses one CLEF JSON line into an Event, applying the normalization
/// rules from docs/data-model.md (fixed UTC timestamp format, future clamp, level aliases).</summary>
public static class ClefParser
{
    public const string TimestampFormat = "yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'";

    private static readonly TimeSpan FutureTolerance = TimeSpan.FromMinutes(5);

    public static bool TryParse(string line, DateTimeOffset serverTime, out Event? parsed, out string? error)
    {
        parsed = null;

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(line);
        }
        catch (JsonException)
        {
            error = "invalid JSON";
            return false;
        }

        using (document)
        {
            try
            {
                return TryRead(document.RootElement, serverTime, out parsed, out error);
            }
            // half a surrogate pair is legal JSON and throws when the string holding it is read
            catch (InvalidOperationException)
            {
                error = UnreadableText;
                return false;
            }
        }
    }

    /// <summary>Names the problem and not the value, which has not passed redaction.</summary>
    internal const string UnreadableText = "a string holds half of a surrogate pair";

    private static bool TryRead(JsonElement root, DateTimeOffset serverTime, out Event? parsed, out string? error)
    {
        parsed = null;
        if (root.ValueKind != JsonValueKind.Object)
        {
            error = "event must be a JSON object";
            return false;
        }

        if (!root.TryGetProperty("@t", out var timestampElement)
            || timestampElement.ValueKind != JsonValueKind.String
            || !DateTimeOffset.TryParse(timestampElement.GetString(), CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal, out var timestamp))
        {
            error = "missing or unparseable @t";
            return false;
        }

        timestamp = ClampFuture(timestamp, serverTime);

        var messageTemplate = GetString(root, "@mt");
        var message = GetString(root, "@m")
            ?? (messageTemplate is null ? "" : MessageTemplateRenderer.Render(messageTemplate, root));

        var properties = ReadProperties(root);
        parsed = new Event(
            Id: 0,
            Timestamp: FormatTimestamp(timestamp),
            Level: Levels.FromAlias(GetString(root, "@l")),
            Message: message,
            MessageTemplate: messageTemplate,
            Properties: properties.Json,
            Exception: GetString(root, "@x"),
            IngestedAt: FormatTimestamp(serverTime),
            TraceId: TraceIds.NormalizeTrace(GetString(root, "@tr")),
            SpanId: TraceIds.NormalizeSpan(GetString(root, "@sp")),
            Overridden: properties.OverriddenJson);
        error = null;
        return true;
    }

    public static string FormatTimestamp(DateTimeOffset value) =>
        value.ToUniversalTime().ToString(TimestampFormat, CultureInfo.InvariantCulture);

    /// <summary>A client with a broken clock must not create rows that never age into the archive.</summary>
    public static DateTimeOffset ClampFuture(DateTimeOffset value, DateTimeOffset serverTime) =>
        value > serverTime + FutureTolerance ? serverTime : value;

    private static string? GetString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static PropertyBag ReadProperties(JsonElement root)
    {
        var properties = new PropertyBag();
        foreach (var property in root.EnumerateObject())
        {
            if (!property.Name.StartsWith('@'))
            {
                properties.Set(property.Name, JsonNode.Parse(property.Value.GetRawText()));
            }
        }
        return properties;
    }
}
