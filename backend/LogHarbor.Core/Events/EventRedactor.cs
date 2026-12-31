using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using LogHarbor.Core.Events.Otlp;
using LogHarbor.Core.Storage;

namespace LogHarbor.Core.Events;

/// <summary>
/// Removes the values of named properties on the way in (docs/redaction.md).
///
/// Off unless an operator names something: whatever an application logs, this server stores
/// verbatim and forever, and dropping data at ingest is irreversible — so the list ships empty
/// and nothing here runs until someone fills it in.
///
/// The value is replaced rather than deleted. An operator reading an event has to be able to
/// tell "this request carried no Authorization header" from "it did, and this server refused to
/// keep it", and a missing key says the first while meaning the second.
/// </summary>
public static partial class EventRedactor
{
    /// <summary>What a redacted value reads as, in storage and on screen.</summary>
    public const string Placeholder = "[redacted]";

    /// <summary>
    /// Below this a value is not scrubbed out of a pre-rendered message.
    /// A two-character secret cannot be told from ordinary text by substring search, and
    /// blanking every "42" in a sentence damages the line to hide something already visible.
    /// A template token needs no search: it is rendered again from the redacted properties.
    /// </summary>
    private const int MinimumScrubLength = 3;

    /// <summary>
    /// The event as it should be stored: every property whose name matches one of
    /// <paramref name="deniedNames"/> holds <see cref="Placeholder"/>, nested objects and
    /// arrays included, and the message no longer spells out what the properties no longer say.
    /// Returns the event unchanged when the list is empty or nothing matched.
    /// </summary>
    /// <param name="deniedNames">
    /// Fragments, not exact names, matched case-insensitively: "token" covers AccessToken,
    /// refresh_token and X-Csrf-Token, which is what makes a short list worth keeping.
    /// </param>
    public static Event Apply(Event source, IReadOnlyList<string> deniedNames)
    {
        var removed = new List<string>();
        var json = RedactBag(source.Properties, deniedNames, removed);
        return removed.Count == 0
            ? source
            : Rewrite(source, json!, removed);
    }

    /// <summary>
    /// The span as it should be stored. Its name and status message are free text with no
    /// template to render again, so what the attributes held is scrubbed out of them as out of
    /// a pre-rendered message. The service column is the resource's service.name, which a log
    /// keeps as a property, so the list reaches it under that name.
    /// </summary>
    public static Span Apply(Span source, IReadOnlyList<string> deniedNames)
    {
        var removed = new List<string>();
        var json = RedactBag(source.Attributes, deniedNames, removed);
        var service = RedactNamed(OtlpTraceParser.ServiceNameKey, source.Service, deniedNames, removed);
        var project = RedactNamed(OtlpTraceParser.ServiceNamespaceKey, source.Project, deniedNames, removed);
        return source with
        {
            Attributes = json,
            Service = service,
            Project = project,
            Name = Scrub(source.Name, removed),
            StatusMessage = source.StatusMessage is null ? null : Scrub(source.StatusMessage, removed),
        };
    }

    private static string? RedactNamed(
        string name, string? value, IReadOnlyList<string> deniedNames, List<string> removed)
    {
        if (value is null || !Matches(name, deniedNames))
        {
            return value;
        }
        removed.Add(value);
        return Placeholder;
    }

    /// <summary>The JSON bag with matching values replaced, and what they held added to
    /// <paramref name="removed"/>. Returned as it came when nothing matched.</summary>
    private static string? RedactBag(string? bag, IReadOnlyList<string> deniedNames, List<string> removed)
    {
        if (deniedNames.Count == 0 || bag is null)
        {
            return bag;
        }

        JsonDocument properties;
        try
        {
            properties = JsonDocument.Parse(bag);
        }
        catch (JsonException)
        {
            // stored properties are written by our own parsers, so this cannot normally happen;
            // an unreadable bag must not cost the event
            return bag;
        }

        using (properties)
        {
            var buffer = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                Copy(properties.RootElement, writer, deniedNames, removed);
            }
            return removed.Count == 0 ? bag : Encoding.UTF8.GetString(buffer.WrittenSpan);
        }
    }

    /// <summary>
    /// The event with the redacted bag, and with what the bag no longer holds taken out of its
    /// message and template too.
    ///
    /// A rendered message is the properties spelled into a sentence — redacting the bag and
    /// leaving "Signed in with hunter2" on the row would hide the secret from the property tree
    /// and from nowhere else. A templated event is re-rendered from the redacted bag, which is
    /// exactly what the sender would have produced; only an event that arrived pre-rendered
    /// (CLEF @m with no @mt) has to be edited as text.
    ///
    /// Whether the message holds a redacted value is asked of the template too: searching the
    /// message for it misses one too short to search for.
    /// </summary>
    private static Event Rewrite(Event source, string redactedJson, IReadOnlyList<string> removed)
    {
        var scrubbed = Scrub(source.Message, removed);
        if (source.MessageTemplate is null)
        {
            return source with { Properties = redactedJson, Message = scrubbed };
        }

        using var before = JsonDocument.Parse(source.Properties!);
        using var after = JsonDocument.Parse(redactedJson);
        // an interpolated string sent as a template spells the value out in the template itself
        var template = Scrub(source.MessageTemplate, removed,
            before.RootElement.EnumerateObject().Select(property => property.Name).ToHashSet());
        string message;
        if (source.Message == source.MessageTemplate)
        {
            // never rendered, so there are no values in it beyond the template's own text
            message = template;
        }
        else if (scrubbed != source.Message
            || MessageTemplateRenderer.NamesAny(source.MessageTemplate, ChangedNames(before, after)))
        {
            // scrubbed again: a property nobody listed can hold a copy, a URL with the token in it
            message = Scrub(MessageTemplateRenderer.Render(template, after.RootElement), removed);
        }
        else
        {
            message = source.Message;
        }
        return source with { Properties = redactedJson, Message = message, MessageTemplate = template };
    }

    /// <summary>The properties that hold, or hold something that is, a redacted value. The two
    /// bags list the same names in the same order: one is a copy of the other.</summary>
    private static HashSet<string> ChangedNames(JsonDocument before, JsonDocument after) =>
        before.RootElement.EnumerateObject().Zip(after.RootElement.EnumerateObject())
            .Where(pair => pair.First.Value.GetRawText() != pair.Second.Value.GetRawText())
            .Select(pair => pair.First.Name)
            .ToHashSet();

    /// <param name="propertyNames">Given for a template: a value that is part of one of these
    /// names inside a token stays, or the token would no longer name its property.</param>
    private static string Scrub(string text, IReadOnlyList<string> removed, HashSet<string>? propertyNames = null)
    {
        // longest first: a value that starts another one must not leave the longer one's tail behind
        var values = removed.Where(value => value.Length >= MinimumScrubLength)
            .Distinct()
            .OrderByDescending(value => value.Length)
            .Select(Regex.Escape)
            .ToList();
        if (values.Count == 0)
        {
            return text;
        }
        var isName = propertyNames is null ? null : MarkNames(text, propertyNames);
        // one pass over the original text: replacing value by value also rewrote the placeholders
        // already written ("red" is in "[redacted]"), and enough such values exhausted memory.
        // Placeholders a re-rendered message brings along are matched for the same reason.
        // An instance, not the static Regex.Replace, whose cache would keep the secrets alive.
        var pattern = new Regex(
            $"{string.Join('|', values)}|{Regex.Escape(Placeholder)}", RegexOptions.CultureInvariant);
        return pattern.Replace(text, match =>
            isName is not null && !isName.AsSpan(match.Index, match.Length).Contains(false)
                ? match.Value
                : Placeholder);
    }

    /// <summary>Which characters of a template belong to the name of a property. Braces round
    /// anything else, and a token's format part, are the sender's text and can hold a secret.</summary>
    private static bool[] MarkNames(string template, HashSet<string> propertyNames)
    {
        var marks = new bool[template.Length];
        foreach (Match token in TokenName().Matches(template))
        {
            var name = token.Groups[1];
            if (propertyNames.Contains(name.Value))
            {
                marks.AsSpan(name.Index, name.Length).Fill(true);
            }
        }
        return marks;
    }

    // wider than the renderer's tokens: a dotted name is not filled, but is still a name
    [GeneratedRegex(@"\{@?\$?([^{}:,]+)(?=[:,}])")]
    private static partial Regex TokenName();

    /// <summary>Writes the value out again with matching values replaced, collecting what they
    /// held. Copied rather than edited as a JsonNode, which throws on an object that repeats a
    /// key: legal JSON, and every one of the repeats may hold a secret.</summary>
    private static void Copy(
        JsonElement element, Utf8JsonWriter writer, IReadOnlyList<string> deniedNames, List<string> removed)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in element.EnumerateObject())
                {
                    writer.WritePropertyName(property.Name);
                    if (Matches(property.Name, deniedNames))
                    {
                        Collect(property.Value, removed);
                        writer.WriteStringValue(Placeholder);
                    }
                    else
                    {
                        Copy(property.Value, writer, deniedNames, removed);
                    }
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                // an array element has no name of its own, so only the objects inside it can match
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                {
                    Copy(item, writer, deniedNames, removed);
                }
                writer.WriteEndArray();
                break;
            default:
                element.WriteTo(writer);
                break;
        }
    }

    private static bool Matches(string name, IReadOnlyList<string> deniedNames)
    {
        foreach (var denied in deniedNames)
        {
            if (name.Contains(denied, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>Adds what a redacted value could read as in a text: the whole of it, and each
    /// scalar inside it, since a header captured as ["Bearer abc"] is quoted without its brackets.
    /// Null held nothing, and a placeholder is a redaction that already happened.</summary>
    private static void Collect(JsonElement value, List<string> removed)
    {
        var isText = value.ValueKind == JsonValueKind.String;
        if (value.ValueKind == JsonValueKind.Null || (isText && value.ValueEquals(Placeholder)))
        {
            return;
        }
        removed.Add(isText ? value.GetString()! : value.GetRawText());
        CollectScalars(value, removed);
    }

    private static void CollectScalars(JsonElement element, List<string> removed)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    CollectScalars(property.Value, removed);
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    CollectScalars(item, removed);
                }
                break;
            case JsonValueKind.String or JsonValueKind.Number:
                removed.Add(element.ToString());
                break;
        }
    }
}
