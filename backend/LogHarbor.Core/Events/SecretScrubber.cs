using System.Text;
using System.Text.RegularExpressions;

namespace LogHarbor.Core.Events;

/// <summary>
/// What redaction may spend on one request. The sender picks the secrets, the text they are
/// looked for in and how often a template repeats a value, and one resource is copied into many
/// records, so limits per event do not bound a request.
/// Ordinary requests stay far below both numbers.
/// </summary>
public sealed class RedactionBudget
{
    /// <summary>Characters the texts of one request may gain over what was sent.</summary>
    public const long MaxGrowth = 16L * 1024 * 1024;

    /// <summary>Steps of the search: characters compared, candidates tried, and what it takes to
    /// make the values searchable. Under a second of work.</summary>
    public const long MaxWork = 50_000_000;

    internal long Growth { get; private set; } = MaxGrowth;

    internal long Work { get; set; } = MaxWork;

    private string? _bag;
    private RemovedValues _values = RemovedValues.None;

    /// <summary>What a bag shared by many events holds, read once for a run of events that share
    /// it: reading it for each would cost its size times their number.</summary>
    internal RemovedValues ValuesIn(string? bag, Func<string, RemovedValues> read)
    {
        if (bag is null)
        {
            return RemovedValues.None;
        }
        if (!ReferenceEquals(bag, _bag))
        {
            _values = read(bag);
            _bag = bag;
        }
        return _values;
    }

    internal void SpendGrowth(long characters) => Growth = Math.Max(0, Growth - Math.Max(0, characters));
}

/// <summary>What redaction took out of an event. Once the budget is spent only the fact that
/// something was: its texts are then replaced whole, and nobody asks for the values.</summary>
internal sealed class RemovedValues(RedactionBudget budget)
{
    /// <summary>Keeping a value and making it searchable takes about as long as this many
    /// comparisons, and going through this many of its characters as long as one.</summary>
    private const int CostPerValue = 150;
    private const int CharactersPerStep = 8;

    public static readonly RemovedValues None = new(new RedactionBudget());

    private readonly List<string> _values = [];

    public bool Any { get; private set; }

    /// <summary>The budget is spent, so further values would not be kept.</summary>
    public bool IsFull => budget.Work < 0;

    public IReadOnlyList<string> Values => _values;

    public void Add(string value)
    {
        if (TrySpend(value.Length))
        {
            _values.Add(value);
        }
    }

    public void Add(ReadOnlySpan<byte> utf8Value)
    {
        if (TrySpend(utf8Value.Length))
        {
            _values.Add(Encoding.UTF8.GetString(utf8Value));
        }
    }

    public void Add(RemovedValues other)
    {
        Any |= other.Any;
        _values.AddRange(other._values);
    }

    /// <summary>Takes the cost of these values once more, for one more event that uses them.</summary>
    public bool TryCharge() => _values.TrueForAll(value => TrySpend(value.Length));

    private bool TrySpend(int length)
    {
        Any = true;
        budget.Work -= budget.Work < 0 ? 0 : CostPerValue + length / CharactersPerStep;
        return budget.Work >= 0;
    }
}

/// <summary>
/// Takes the values redaction removed out of an event's texts.
///
/// Not a regex of alternatives: with thousands of values, or a long one that almost matches at
/// every position, one event held a CPU for seconds, and a timeout would make what is stored
/// depend on how busy the machine is. A text that cannot be searched within the budget is
/// replaced whole, since keeping it could keep a secret.
/// </summary>
internal sealed partial class SecretScrubber
{
    /// <summary>
    /// Below this a value is not scrubbed out of a text.
    /// A two-character secret cannot be told from ordinary text by substring search, and
    /// blanking every "42" in a sentence damages the line to hide something already visible.
    /// A template token needs no search: it is rendered again from the redacted properties.
    /// </summary>
    private const int MinimumLength = 3;

    private readonly RedactionBudget _budget;

    /// <summary>The values by their first characters, longest first: a value that starts another
    /// one must not leave the longer one's tail behind.</summary>
    private readonly Dictionary<string, string[]> _byStart = [];

    /// <param name="removed">What this event held.</param>
    /// <param name="shared">What it shares with others, see <see cref="RedactionBudget.ValuesIn"/>.</param>
    public SecretScrubber(RemovedValues removed, RemovedValues shared, RedactionBudget budget)
    {
        _budget = budget;
        if (!shared.TryCharge() || budget.Work < 0)
        {
            return;
        }
        var values = removed.Values.Concat(shared.Values)
            .Where(value => value.Length >= MinimumLength).ToHashSet();
        if (values.Count > 0)
        {
            // matched as well, so that a value such as "red" is not found inside a placeholder
            values.Add(EventRedactor.Placeholder);
        }
        _byStart = values
            .GroupBy(value => value[..MinimumLength])
            .ToDictionary(group => group.Key, group => group.OrderByDescending(value => value.Length).ToArray());
    }

    /// <param name="propertyNames">Given for a template: a value that is part of one of these
    /// names inside a token stays, or the token would no longer name its property.</param>
    public string Scrub(string text, HashSet<string>? propertyNames = null)
    {
        if (_budget.Work < 0)
        {
            return text.Length == 0 ? text : EventRedactor.Placeholder;
        }
        if (_byStart.Count == 0)
        {
            return text;
        }
        var isName = propertyNames is null ? null : MarkNames(text, propertyNames);
        var candidates = _byStart.GetAlternateLookup<ReadOnlySpan<char>>();
        var result = new StringBuilder();
        var copied = 0;
        var position = 0;
        while (position <= text.Length - MinimumLength)
        {
            if (!candidates.TryGetValue(text.AsSpan(position, MinimumLength), out var values))
            {
                position++;
                continue;
            }
            var length = LongestMatch(text.AsSpan(position), values);
            if (_budget.Work < 0 || result.Length - copied > _budget.Growth)
            {
                return EventRedactor.Placeholder;
            }
            if (length == 0)
            {
                position++;
                continue;
            }
            if (isName is null || isName.AsSpan(position, length).Contains(false))
            {
                result.Append(text, copied, position - copied).Append(EventRedactor.Placeholder);
                copied = position + length;
            }
            position += length;
        }
        if (copied == 0)
        {
            return text;
        }
        result.Append(text, copied, text.Length - copied);
        _budget.SpendGrowth(result.Length - text.Length);
        return result.ToString();
    }

    private int LongestMatch(ReadOnlySpan<char> text, string[] values)
    {
        foreach (var value in values)
        {
            var common = text.CommonPrefixLength(value);
            _budget.Work -= 1 + common;
            if (common == value.Length)
            {
                return common;
            }
            if (_budget.Work < 0)
            {
                break;
            }
        }
        return 0;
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
}
