using System.Globalization;
using System.Text;

namespace LogHarbor.Core.Events;

/// <summary>A sender's name made safe to show: control and direction characters can reorder the
/// text around them, and nothing else limits the length. Same rule as displayName in
/// frontend/src/lib/serviceMap.ts.</summary>
public static class DisplayName
{
    public const int MaxLength = 100;

    public static string Clean(string name, int maxLength = MaxLength)
    {
        var clean = new StringBuilder();
        foreach (var rune in name.EnumerateRunes())
        {
            if (clean.Length + rune.Utf16SequenceLength > maxLength)
            {
                break;
            }
            if (Rune.GetUnicodeCategory(rune) is not (UnicodeCategory.Control or UnicodeCategory.Format
                or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator))
            {
                clean.Append(rune);
            }
        }
        return clean.ToString();
    }
}
