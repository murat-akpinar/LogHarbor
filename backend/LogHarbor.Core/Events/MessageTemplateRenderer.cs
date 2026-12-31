using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LogHarbor.Core.Events;

/// <summary>Substitutes named tokens in a message template from a JSON object of property
/// values. Shared by the two wire formats, which hold those values in different places:
/// CLEF keeps them on the event root, Seq raw events in a nested "Properties" object.</summary>
internal static partial class MessageTemplateRenderer
{
    /// <summary>How many times its own size an event may render to. A template can name the same
    /// large value thousands of times, so a small event could render to gigabytes; a limit tied
    /// to the event's size also holds for a batch of many small ones.</summary>
    private const int MaxGrowth = 8;

    /// <param name="maxFilled">A further limit on the characters filled in, for a caller that
    /// renders many events; tokens past it are left as they are.</param>
    public static string Render(string template, JsonElement? properties, long maxFilled = long.MaxValue)
    {
        if (properties is not { ValueKind: JsonValueKind.Object } values)
        {
            return template;
        }
        var remaining = Math.Min(maxFilled,
            MaxGrowth * ((long)template.Length + JsonMarshal.GetRawUtf8Value(values).Length));
        Dictionary<string, JsonElement>? byName = null;
        return TemplateToken().Replace(template, match =>
        {
            if (remaining <= 0
                || !(byName ??= ByName(values)).TryGetValue(match.Groups[1].Value, out var value)
                || value.ValueKind == JsonValueKind.Null)
            {
                return match.Value;
            }
            var text = value.ToString();
            remaining -= text.Length;
            return remaining >= 0 ? text : match.Value;
        });
    }

    /// <summary>JsonElement.TryGetProperty walks every property, and the sender picks how many
    /// tokens ask. The last of a repeated name wins, as it does there.</summary>
    private static Dictionary<string, JsonElement> ByName(JsonElement values)
    {
        var byName = new Dictionary<string, JsonElement>();
        foreach (var property in values.EnumerateObject())
        {
            byName[property.Name] = property.Value;
        }
        return byName;
    }

    /// <summary>Whether a token that Render fills has one of the names asked for.</summary>
    public static bool NamesAny(string template, Func<string, bool> isWanted) =>
        TemplateToken().Matches(template).Any(match => isWanted(match.Groups[1].Value));

    // {UserId}, {@Order}, {Elapsed:0.00} etc.; unmatched tokens are left as-is
    [GeneratedRegex(@"\{@?\$?(\w+)(?:[:,][^{}]*)?\}")]
    private static partial Regex TemplateToken();
}
