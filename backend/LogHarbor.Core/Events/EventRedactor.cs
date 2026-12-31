using System.Buffers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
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
    /// The event as it should be stored: every property whose name matches one of
    /// <paramref name="deniedNames"/> holds <see cref="Placeholder"/>, nested objects and
    /// arrays included, and the message no longer spells out what the properties no longer say.
    /// Returns the event unchanged when the list is empty or nothing matched.
    /// </summary>
    /// <param name="deniedNames">
    /// Fragments, not exact names, matched case-insensitively: "token" covers AccessToken,
    /// refresh_token and X-Csrf-Token, which is what makes a short list worth keeping.
    /// </param>
    /// <param name="budget">Shared by the events of one request; a new one when omitted.</param>
    public static Event Apply(Event source, IReadOnlyList<string> deniedNames, RedactionBudget? budget = null)
    {
        budget ??= new RedactionBudget();
        var removed = new RemovedValues(budget);
        RedactBag(source.Overridden, deniedNames, removed);
        var json = RedactBag(source.Properties, deniedNames, removed);
        var message = RedactJsonText(source.Message, deniedNames, removed, budget);
        var template = source.MessageTemplate is { } sent && sent != source.Message
            ? RedactJsonText(sent, deniedNames, removed, budget)
            : source.MessageTemplate is null ? null : message;
        var withheld = budget.ValuesIn(source.Withheld, bag => ValuesIn(bag, deniedNames, budget));
        // a text that could not be read is replaced without a value to show for it
        var textsKept = message == source.Message && template == source.MessageTemplate;
        if (!removed.Any && !withheld.Any && textsKept)
        {
            return source;
        }
        var scrubber = new SecretScrubber(removed, withheld, budget);
        // a value left out of the record is in no property, but its token still says where it stands
        var redacted = new Texts(json, message, template,
            name => withheld.Any && Matches(name, deniedNames));
        var stored = Rewrite(source, redacted, scrubber, budget);
        return stored with
        {
            // again: what the template was rendered to can be JSON that has not been read by name
            Message = RedactJsonText(stored.Message, deniedNames, new RemovedValues(budget), budget),
            Overridden = null,
            Withheld = null,
        };
    }

    /// <summary>An event's texts with what matched by name replaced, before the values are
    /// searched for.</summary>
    private sealed record Texts(
        string? Properties, string Message, string? Template, Func<string, bool> IsWithheld);

    private static RemovedValues ValuesIn(string bag, IReadOnlyList<string> deniedNames, RedactionBudget budget)
    {
        var values = new RemovedValues(budget);
        RedactBag(bag, deniedNames, values);
        return values;
    }

    /// <summary>
    /// The span as it should be stored. Its name and status message are free text with no
    /// template to render again, so what the attributes held is scrubbed out of them as out of
    /// a pre-rendered message. The service column is the resource's service.name, which a log
    /// keeps as a property, so the list reaches it under that name.
    /// </summary>
    public static Span Apply(Span source, IReadOnlyList<string> deniedNames, RedactionBudget? budget = null)
    {
        budget ??= new RedactionBudget();
        var removed = new RemovedValues(budget);
        RedactBag(source.Overridden, deniedNames, removed);
        var json = RedactBag(source.Attributes, deniedNames, removed);
        var service = RedactNamed(OtlpTraceParser.ServiceNameKey, source.Service, deniedNames, removed);
        var project = RedactNamed(OtlpTraceParser.ServiceNamespaceKey, source.Project, deniedNames, removed);
        if (!removed.Any)
        {
            return source;
        }
        var scrubber = new SecretScrubber(removed, RemovedValues.None, budget);
        return source with
        {
            Attributes = json,
            Overridden = null,
            Service = service,
            Project = project,
            Name = scrubber.Scrub(source.Name),
            StatusMessage = source.StatusMessage is null ? null : scrubber.Scrub(source.StatusMessage),
        };
    }

    private static string? RedactNamed(
        string name, string? value, IReadOnlyList<string> deniedNames, RemovedValues removed)
    {
        if (value is null || !Matches(name, deniedNames))
        {
            return value;
        }
        removed.Add(value);
        return Placeholder;
    }

    /// <summary>A message that is itself a JSON object or array, as an OTLP body that is one is
    /// stored, has names to match. Any other text comes back as it is.</summary>
    private static string RedactJsonText(
        string text, IReadOnlyList<string> deniedNames, RemovedValues removed, RedactionBudget budget)
    {
        if (!CouldBeJson(text))
        {
            return text;
        }
        var found = new RemovedValues(budget);
        string redacted;
        try
        {
            redacted = RedactBag(text, deniedNames, found)!;
        }
        // a name, or a value to remove, that holds half a surrogate pair (ClefParser.UnreadableText):
        // what else the text holds cannot be told, so it is not kept
        catch (InvalidOperationException)
        {
            redacted = Placeholder;
        }
        removed.Add(found);
        if (redacted.Length - text.Length > budget.Growth)
        {
            return Placeholder;
        }
        budget.SpendGrowth(redacted.Length - text.Length);
        return redacted;
    }

    /// <summary>Whether it is worth parsing: "[INFO] started" and "{Message}" are common, and
    /// finding out that they are not JSON costs an exception.</summary>
    private static bool CouldBeJson(string text)
    {
        var trimmed = text.AsSpan().Trim();
        return trimmed switch
        {
            ['{', .. var inside, '}'] => inside.TrimStart() is [] or ['"', ..],
            ['[', .. var inside, ']'] => inside.TrimStart() is []
                or ['{' or '[' or '"' or '-' or 't' or 'f' or 'n' or (>= '0' and <= '9'), ..],
            _ => false,
        };
    }

    private static bool IsJson(string text)
    {
        if (!CouldBeJson(text))
        {
            return false;
        }
        try
        {
            using var document = JsonDocument.Parse(text, DeepEnough);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>Above the parsers' own 64, since a value too deep to read here would be kept: a
    /// message is only text to them, and PropertyBag wraps what it replaced. As deep as
    /// Utf8JsonWriter goes.</summary>
    private static readonly JsonDocumentOptions DeepEnough = new() { MaxDepth = 1_000 };

    /// <summary>The JSON bag with matching values replaced, and what they held added to
    /// <paramref name="removed"/>. Returned as it came when nothing matched.</summary>
    private static string? RedactBag(string? bag, IReadOnlyList<string> deniedNames, RemovedValues removed)
    {
        if (deniedNames.Count == 0 || bag is null)
        {
            return bag;
        }

        JsonDocument properties;
        try
        {
            properties = JsonDocument.Parse(bag, DeepEnough);
        }
        catch (JsonException)
        {
            // our own parsers write the properties, so only a message gets here: text after all
            return bag;
        }

        using (properties)
        {
            var buffer = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                Copy(properties.RootElement, writer, deniedNames, removed);
            }
            return !removed.Any ? bag : Encoding.UTF8.GetString(buffer.WrittenSpan);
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
    private static Event Rewrite(Event source, Texts redacted, SecretScrubber scrubber, RedactionBudget budget)
    {
        var scrubbed = scrubber.Scrub(redacted.Message);
        if (source.MessageTemplate is null)
        {
            return source with { Properties = redacted.Properties, Message = scrubbed };
        }

        using var before = JsonDocument.Parse(source.Properties ?? NoProperties);
        using var after = JsonDocument.Parse(redacted.Properties ?? NoProperties);
        // an interpolated string sent as a template spells the value out in the template itself
        // of a message replaced whole nobody knows what it held, and the template can hold it too
        var unread = redacted.Message == Placeholder && source.Message != Placeholder;
        var template = unread ? Placeholder : scrubber.Scrub(redacted.Template!,
            before.RootElement.EnumerateObject().Select(property => property.Name).ToHashSet());
        var changed = ChangedNames(before, after);
        string message;
        if (source.Message == source.MessageTemplate)
        {
            // never rendered, so there are no values in it beyond the template's own text
            message = template;
        }
        else if (scrubbed != redacted.Message
            || MessageTemplateRenderer.NamesAny(
                source.MessageTemplate, name => changed.Contains(name) || redacted.IsWithheld(name)))
        {
            var rendered = MessageTemplateRenderer.Render(
                template, after.RootElement, source.Message.Length + budget.Growth);
            budget.SpendGrowth(rendered.Length - source.Message.Length);
            // scrubbed again: a property nobody listed can hold a copy, a URL with the token in it
            message = scrubber.Scrub(rendered);
            // "[redacted]" in place of a bare token is no JSON value, so what was redacted by name
            // and is back now could not be found again
            if (redacted.Message != source.Message && !IsJson(message))
            {
                message = Placeholder;
            }
        }
        else
        {
            message = redacted.Message;
        }
        return source with { Properties = redacted.Properties, Message = message, MessageTemplate = template };
    }

    private const string NoProperties = "{}";

    /// <summary>The properties that hold, or hold something that is, a redacted value. The two
    /// bags list the same names in the same order: one is a copy of the other.</summary>
    private static HashSet<string> ChangedNames(JsonDocument before, JsonDocument after) =>
        before.RootElement.EnumerateObject().Zip(after.RootElement.EnumerateObject())
            .Where(pair => pair.First.Value.GetRawText() != pair.Second.Value.GetRawText())
            .Select(pair => pair.First.Name)
            .ToHashSet();

    /// <summary>Writes the value out again with matching values replaced, collecting what they
    /// held. Copied rather than edited as a JsonNode, which throws on an object that repeats a
    /// key: legal JSON, and every one of the repeats may hold a secret.</summary>
    private static void Copy(
        JsonElement element, Utf8JsonWriter writer, IReadOnlyList<string> deniedNames, RemovedValues removed)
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
                // not WriteTo, which throws on a string in a message that holds half a surrogate pair
                writer.WriteRawValue(JsonMarshal.GetRawUtf8Value(element), skipInputValidation: true);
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
    private static void Collect(JsonElement value, RemovedValues removed)
    {
        var isText = value.ValueKind == JsonValueKind.String;
        if (value.ValueKind == JsonValueKind.Null || (isText && value.ValueEquals(Placeholder)))
        {
            return;
        }
        if (!isText)
        {
            removed.Add(JsonMarshal.GetRawUtf8Value(value));
        }
        CollectScalars(value, removed);
    }

    private static void CollectScalars(JsonElement element, RemovedValues removed)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject().TakeWhile(_ => !removed.IsFull))
                {
                    CollectScalars(property.Value, removed);
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray().TakeWhile(_ => !removed.IsFull))
                {
                    CollectScalars(item, removed);
                }
                break;
            case JsonValueKind.String:
                var written = JsonMarshal.GetRawUtf8Value(element)[1..^1];
                removed.Add(written);
                // a template or a body that is serialized JSON spells the value as it is written
                // there, any other text as it reads
                if (written.Contains((byte)'\\'))
                {
                    removed.Add(element.GetString()!);
                }
                break;
            case JsonValueKind.Number:
                removed.Add(JsonMarshal.GetRawUtf8Value(element));
                break;
        }
    }
}
