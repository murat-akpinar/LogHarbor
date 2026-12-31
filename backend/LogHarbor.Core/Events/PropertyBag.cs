using System.Text.Json.Nodes;

namespace LogHarbor.Core.Events;

/// <summary>
/// Collects an event's properties, keeping the last of a repeated name.
///
/// The earlier values are not stored, but the sender may have written one into the message, so
/// redaction has to know them: they travel beside the bag until it has run.
/// </summary>
internal sealed class PropertyBag
{
    private readonly JsonObject _kept = new();
    private JsonArray? _overridden;

    public void Set(string name, JsonNode? value)
    {
        _kept.TryGetPropertyValue(name, out var earlier);
        _kept[name] = value;
        if (earlier is not null)
        {
            (_overridden ??= []).Add(new JsonObject { [name] = earlier });
        }
    }

    /// <summary>The JSON object to store, or null when there are no properties.</summary>
    public string? Json => _kept.Count > 0 ? _kept.ToJsonString() : null;

    /// <summary>The values a later one replaced, each as an object with its name; null when none.</summary>
    public string? OverriddenJson => _overridden?.ToJsonString();
}
