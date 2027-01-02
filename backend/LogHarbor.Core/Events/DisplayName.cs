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
            if (!IsControlOrDirection(rune))
            {
                clean.Append(rune);
            }
        }
        return clean.ToString();
    }

    /// <summary>The name with every character a reader cannot see, or takes for an ordinary space,
    /// written out (U+200B as \u200b, like spellOutName in frontend/src/lib/visibleText.ts).
    /// Equal to the name when it has none.</summary>
    public static string SpellOutUnseen(string name)
    {
        var spelled = new StringBuilder();
        foreach (var rune in name.EnumerateRunes())
        {
            if (!IsControlOrDirection(rune) && !IsBlank(rune))
            {
                spelled.Append(rune);
                continue;
            }
            foreach (var unit in rune.ToString())
            {
                spelled.Append(CultureInfo.InvariantCulture, $"\\u{(int)unit:x4}");
            }
        }
        return spelled.ToString();
    }

    private static bool IsControlOrDirection(Rune rune) => Rune.GetUnicodeCategory(rune)
        is UnicodeCategory.Control or UnicodeCategory.Format
        or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator;

    /// <summary>Spaces other than the ordinary one, and what Unicode files under letters, marks,
    /// symbols or unassigned although it draws nothing (Default_Ignorable_Code_Point, which .NET
    /// does not expose, and the blank Braille pattern).</summary>
    private static bool IsBlank(Rune rune) =>
        (rune.Value != ' ' && Rune.GetUnicodeCategory(rune) == UnicodeCategory.SpaceSeparator)
        || rune.Value is 0x034F // combining grapheme joiner
            or 0x115F or 0x1160 or 0x3164 or 0xFFA0 // Hangul fillers
            or 0x17B4 or 0x17B5 // Khmer inherent vowels
            or (>= 0x180B and <= 0x180F) // Mongolian variation selectors
            or 0x2065
            or 0x2800 // blank Braille pattern
            or (>= 0xFE00 and <= 0xFE0F) // variation selectors
            or (>= 0xFFF0 and <= 0xFFF8)
            or (>= 0xE0000 and <= 0xE0FFF); // tags and more variation selectors
}
