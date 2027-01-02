using LogHarbor.Core.Events;
using LogHarbor.Core.Storage;

namespace LogHarbor.Api.Endpoints;

/// <summary>
/// The one step between parsing a batch and storing it (docs/redaction.md).
///
/// Every wire format goes through here, which is the point: a format added later that writes
/// straight to the store would keep the values an operator has told this server not to keep,
/// and nothing would say so.
/// </summary>
internal static class Redaction
{
    /// <summary>
    /// The batch as it should be stored. Reads the deny-list per batch rather than caching it:
    /// one indexed row from the settings table, against one INSERT per event in the same batch,
    /// and a cache would let a list saved in Settings go on being ignored for as long as it
    /// lived — which is the one failure this feature cannot have.
    /// </summary>
    public static async Task<IReadOnlyList<Event>> ApplyAsync(
        IReadOnlyList<Event> events, ISettingsStore settingsStore, CancellationToken cancellationToken)
    {
        return await ApplyAsync(events, EventRedactor.Apply, settingsStore, cancellationToken);
    }

    /// <summary>The same step for a batch of spans.</summary>
    public static async Task<IReadOnlyList<Span>> ApplyAsync(
        IReadOnlyList<Span> spans, ISettingsStore settingsStore, CancellationToken cancellationToken)
    {
        return await ApplyAsync(spans, EventRedactor.Apply, settingsStore, cancellationToken);
    }

    private static async Task<IReadOnlyList<T>> ApplyAsync<T>(
        IReadOnlyList<T> batch, Func<T, DeniedNames, RedactionBudget?, T> redact,
        ISettingsStore settingsStore, CancellationToken cancellationToken)
    {
        if (batch.Count == 0)
        {
            return batch;
        }
        var settings = await settingsStore.GetRedactionSettingsAsync(cancellationToken);
        if (!settings.Enabled)
        {
            return batch;
        }
        var denied = new DeniedNames(settings.Properties);
        var budget = new RedactionBudget();
        return batch.Select(item => redact(item, denied, budget)).ToList();
    }
}
