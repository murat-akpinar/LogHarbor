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

    public static string Render(string template, JsonElement? properties)
    {
        if (properties is not { ValueKind: JsonValueKind.Object } values)
        {
            return template;
        }
        var remaining = MaxGrowth * ((long)template.Length + JsonMarshal.GetRawUtf8Value(values).Length);
        return TemplateToken().Replace(template, match =>
        {
            if (remaining <= 0
                || !values.TryGetProperty(match.Groups[1].Value, out var value)
                || value.ValueKind == JsonValueKind.Null)
            {
                return match.Value;
            }
            var text = value.ToString();
            remaining -= text.Length;
            return remaining >= 0 ? text : match.Value;
        });
    }

    /// <summary>Whether a token that Render fills names one of these properties.</summary>
    public static bool NamesAny(string template, HashSet<string> names) =>
        TemplateToken().Matches(template).Any(match => names.Contains(match.Groups[1].Value));

    // {UserId}, {@Order}, {Elapsed:0.00} etc.; unmatched tokens are left as-is
    [GeneratedRegex(@"\{@?\$?(\w+)(?:[:,][^{}]*)?\}")]
    private static partial Regex TemplateToken();
}
