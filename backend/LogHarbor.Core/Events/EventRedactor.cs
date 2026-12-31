using System.Text.Json;
using System.Text.Json.Nodes;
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
public static class EventRedactor
{
    /// <summary>What a redacted value reads as, in storage and on screen.</summary>
    public const string Placeholder = "[redacted]";

    /// <summary>
    /// Below this a value is not scrubbed out of a pre-rendered message.
    /// A two-character secret cannot be told from ordinary text by substring search, and
    /// blanking every "42" in a sentence damages the line to hide something already visible.
    /// Templated messages do not go through that path at all — they are re-rendered from the
    /// redacted properties, which is exact.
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
            : source with { Properties = json, Message = Rewrite(source, json!, removed) };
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
        var service = source.Service;
        if (service is not null && Matches(OtlpTraceParser.ServiceNameKey, deniedNames))
        {
            removed.Add(service);
            service = Placeholder;
        }
        return source with
        {
            Attributes = json,
            Service = service,
            Name = Scrub(source.Name, removed),
            StatusMessage = source.StatusMessage is null ? null : Scrub(source.StatusMessage, removed),
        };
    }

    /// <summary>The JSON bag with matching values replaced, and what they held added to
    /// <paramref name="removed"/>. Returned as it came when nothing matched.</summary>
    private static string? RedactBag(string? bag, IReadOnlyList<string> deniedNames, List<string> removed)
    {
        if (deniedNames.Count == 0 || bag is null)
        {
            return bag;
        }

        JsonNode? properties;
        try
        {
            properties = JsonNode.Parse(bag);
        }
        catch (JsonException)
        {
            // stored properties are written by our own parsers, so this cannot normally happen;
            // an unreadable bag must not cost the event
            return bag;
        }
        if (properties is null)
        {
            return bag;
        }

        Walk(properties, deniedNames, removed);
        return removed.Count == 0 ? bag : properties.ToJsonString();
    }

    /// <summary>
    /// The message, with what the properties no longer hold taken out of it too.
    ///
    /// A rendered message is the properties spelled into a sentence — redacting the bag and
    /// leaving "Signed in with hunter2" on the row would hide the secret from the property tree
    /// and from nowhere else. A templated event is re-rendered from the redacted bag, which is
    /// exactly what the sender would have produced; only an event that arrived pre-rendered
    /// (CLEF @m with no @mt) has to be edited as text.
    /// </summary>
    private static string Rewrite(Event source, string redactedJson, IReadOnlyList<string> removed)
    {
        var scrubbed = Scrub(source.Message, removed);
        if (scrubbed != source.Message && source.MessageTemplate is not null)
        {
            using var document = JsonDocument.Parse(redactedJson);
            return MessageTemplateRenderer.Render(source.MessageTemplate, document.RootElement);
        }
        return scrubbed;
    }

    private static string Scrub(string text, IReadOnlyList<string> removed)
    {
        // longest first: a value that starts another one must not leave the longer one's tail behind
        var values = removed.Where(value => value.Length >= MinimumScrubLength)
            .Distinct()
            .OrderByDescending(value => value.Length)
            .Select(Regex.Escape)
            .ToList();
        // one pass over the original text: replacing value by value also rewrote the placeholders
        // already written ("red" is in "[redacted]"), and enough such values exhausted memory.
        // An instance, not the static Regex.Replace, whose cache would keep the secrets alive.
        return values.Count == 0
            ? text
            : new Regex(string.Join('|', values), RegexOptions.CultureInvariant).Replace(text, Placeholder);
    }

    /// <summary>Replaces matching values in place, deepest first, collecting what they held.</summary>
    private static void Walk(JsonNode node, IReadOnlyList<string> deniedNames, List<string> removed)
    {
        switch (node)
        {
            case JsonObject json:
                // the keys are copied out first: replacing a value assigns into the object being
                // enumerated, which invalidates the enumerator
                foreach (var name in json.Select(pair => pair.Key).ToList())
                {
                    var value = json[name];
                    if (Matches(name, deniedNames))
                    {
                        if (value is not null && !IsPlaceholder(value))
                        {
                            Collect(value, removed);
                        }
                        json[name] = Placeholder;
                    }
                    else if (value is not null)
                    {
                        Walk(value, deniedNames, removed);
                    }
                }
                break;
            case JsonArray array:
                // an array element has no name of its own, so only the objects inside it can match
                foreach (var element in array)
                {
                    if (element is not null)
                    {
                        Walk(element, deniedNames, removed);
                    }
                }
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

    private static bool IsPlaceholder(JsonNode node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) && text == Placeholder;

    /// <summary>Adds what a redacted value could read as in a text: the whole of it, and each
    /// scalar inside it, since a header captured as ["Bearer abc"] is quoted without its brackets.</summary>
    private static void Collect(JsonNode node, List<string> removed)
    {
        removed.Add(Text(node));
        if (node is not JsonValue)
        {
            // JsonElement, because enumerating a JsonObject throws when a key is repeated
            using var document = JsonDocument.Parse(node.ToJsonString());
            CollectScalars(document.RootElement, removed);
        }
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

    /// <summary>What the value would have read as in a rendered message.</summary>
    private static string Text(JsonNode node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : node.ToJsonString();
}
