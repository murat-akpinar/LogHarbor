using System.Buffers;
using System.Text;
using System.Text.RegularExpressions;

namespace LogHarbor.Core.Events;

/// <summary>
/// The names redaction looks for, and the one rule by which a property name matches them: as a
/// fragment, by ordinal comparison ignoring case, with every form of the letter i equal and a
/// letter equal whether its mark is part of it or a character after it (Unicode NFC).
///
/// Ordinal comparison keeps i, İ and ı apart, and a browser lowercases İ to i and U+0307, so a
/// name typed in Turkish capitals would match nothing and its values would be stored. A Turkish
/// culture would not do: it tells I from i, and the result would depend on the server.
/// </summary>
public sealed partial class DeniedNames(IReadOnlyList<string> names)
{
    private const char DotAbove = '\u0307';

    private static readonly SearchValues<char> Foldable = SearchValues.Create('İ', 'ı', DotAbove);

    private readonly string[] _asListed = [.. names];
    private readonly string[] _oneI = [.. names.Select(FoldI)];
    private readonly string[] _folded = [.. names.Select(Fold)];

    internal bool IsEmpty => _asListed.Length == 0;

    // the other two as well: composing ş takes the s, or the mark, from a listed name that is only
    // that, and folding i does the same to U+0307
    internal bool Match(string name) =>
        ContainsAny(Fold(name), _folded)
        || (!Ascii.IsValid(name) && (ContainsAny(FoldI(name), _oneI) || ContainsAny(name, _asListed)));

    /// <summary>The name composed, with every form of i as i or I. An ASCII name, as nearly all
    /// are, comes back as it is at the cost of one scan.</summary>
    // lowercased first, since ẖ, ǰ and ΐ have no capital to compose to. Composed before i is folded,
    // since marks in another order hide its dot; and again, since an accent that followed the dot is
    // now next to the i
    private static string Fold(string name) => Ascii.IsValid(name)
        ? name
        : FoldI(Readable(name).ToLowerInvariant().Normalize()).Normalize();

    /// <summary>The name with every form of i as i or I, and nothing else changed: two listed names
    /// equal by this match the same. Two that are equal only when composed do not, since a mark after
    /// the fragment can be part of its last letter.</summary>
    public static string FoldI(string name) => name.AsSpan().ContainsAny(Foldable)
        ? name.Replace('İ', 'i').Replace('ı', 'i')
            .Replace($"i{DotAbove}", "i", StringComparison.Ordinal)
            .Replace($"I{DotAbove}", "I", StringComparison.Ordinal)
        : name;

    /// <summary>The name as Normalize takes it. It throws on half a surrogate pair and on U+FFFE,
    /// and puts marks in order in the square of their number: 1.5 s for 80,000, so a run is cut to
    /// more than any letter has.</summary>
    private static string Readable(string name) =>
        Encoding.Unicode.GetString(Encoding.Unicode.GetBytes(LongRunOfMarks().Replace(name, "$1")))
            .Replace('\uFFFE', '\uFFFD');

    // surrogates too: a mark outside the basic plane is a pair of them to a regex
    [GeneratedRegex(@"([\p{M}\p{Cs}]{60})[\p{M}\p{Cs}]+")]
    private static partial Regex LongRunOfMarks();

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
