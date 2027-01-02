using System.Buffers;

namespace LogHarbor.Core.Events;

/// <summary>
/// The names redaction looks for, and the one rule by which a property name matches them: as a
/// fragment, by ordinal comparison ignoring case, with every form of the letter i equal.
///
/// Ordinal comparison keeps i, İ and ı apart, and a browser lowercases İ to i and U+0307, so a
/// name typed in Turkish capitals would match nothing and its values would be stored. A Turkish
/// culture would not do: it tells I from i, and the result would depend on the server.
/// </summary>
public sealed class DeniedNames(IReadOnlyList<string> names)
{
    private const char DotAbove = '\u0307';

    private static readonly SearchValues<char> Foldable = SearchValues.Create('İ', 'ı', DotAbove);

    private readonly string[] _asListed = [.. names];
    private readonly string[] _folded = [.. names.Select(Fold)];

    internal bool IsEmpty => _asListed.Length == 0;

    internal bool Match(string name)
    {
        var folded = Fold(name);
        // as written too: a listed name that starts with U+0307 would lose the match to folding
        return ContainsAny(folded, _folded)
            || (!ReferenceEquals(folded, name) && ContainsAny(name, _asListed));
    }

    /// <summary>The name with every form of i as i or I. The same string when it has none to
    /// change, so an ordinary name costs one search and no allocation.</summary>
    public static string Fold(string name) => name.AsSpan().ContainsAny(Foldable)
        ? name.Replace('İ', 'i').Replace('ı', 'i')
            .Replace($"i{DotAbove}", "i", StringComparison.Ordinal)
            .Replace($"I{DotAbove}", "I", StringComparison.Ordinal)
        : name;

    private static bool ContainsAny(string name, string[] fragments)
    {
        foreach (var fragment in fragments)
        {
            if (name.Contains(fragment, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }
}
