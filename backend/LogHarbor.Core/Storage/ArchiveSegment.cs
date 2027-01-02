using LogHarbor.Core.Events;

namespace LogHarbor.Core.Storage;

public static class SegmentStatus
{
    public const string Cold = "cold";
    public const string Hydrating = "hydrating";
    public const string Hydrated = "hydrated";
}

/// <summary>One compressed daily chunk of archived events (docs/archiving.md).</summary>
public sealed record ArchiveSegment(
    string Day,
    string FilePath,
    long EventCount,
    long SizeBytes,
    long UncompressedBytes,
    string Status,
    string? HydratedAt,
    string? LastAccessedAt);

public interface IArchiveStore
{
    /// <summary>All segments, newest day first.</summary>
    Task<IReadOnlyList<ArchiveSegment>> ListAsync(CancellationToken cancellationToken = default);

    /// <summary>Segments whose day falls inside [fromDay, toDay]; null bounds are open. Ordered by day.</summary>
    Task<IReadOnlyList<ArchiveSegment>> ListRangeAsync(
        string? fromDay, string? toDay, CancellationToken cancellationToken = default);

    Task<ArchiveSegment?> FindAsync(string day, CancellationToken cancellationToken = default);

    /// <summary>Distinct UTC days in the hot events table strictly before cutoffDay that have no segment yet.</summary>
    Task<IReadOnlyList<string>> GetArchivableDaysAsync(
        string cutoffDay, CancellationToken cancellationToken = default);

    /// <summary>Hot rows of one UTC day, id ascending, as they were when the first one was read. One at a
    /// time, because a day can be larger than the memory. The read transaction lasts until the enumerator
    /// is disposed: it does not hold up writers, but the WAL grows by what they write meanwhile. Reading the
    /// first row throws <see cref="FormatException"/> when the day is not a real date.</summary>
    IAsyncEnumerable<Event> ReadDayAsync(string day, CancellationToken cancellationToken = default);

    /// <summary>
    /// Records the segment, then deletes its hot rows in short transactions. Only rows with
    /// id &lt;= maxId are deleted so events that arrive mid-archive are never lost.
    /// Throws <see cref="ArchiveVerificationException"/> and changes nothing when the number of
    /// those rows differs from the segment's event count. Any other failure can also come after the
    /// segment was recorded: then its file is the only copy of the rows already deleted, and
    /// <see cref="FinishDeleteAsync"/> deletes the rest.
    /// </summary>
    Task CommitSegmentAsync(ArchiveSegment segment, long maxId, CancellationToken cancellationToken = default);

    /// <summary>The segments whose hot rows were not all deleted, because something stopped
    /// <see cref="CommitSegmentAsync"/> half-way.</summary>
    Task<IReadOnlyList<ArchiveSegment>> GetUnfinishedDeletesAsync(CancellationToken cancellationToken = default);

    /// <summary>Deletes the hot rows that are in the segment's file and still in the database. The caller
    /// makes sure the file is there.</summary>
    Task FinishDeleteAsync(string day, CancellationToken cancellationToken = default);

    /// <summary>Atomically claims a cold segment for hydration. False when it is not cold, or when its hot
    /// rows are not all deleted yet.</summary>
    Task<bool> TryBeginHydrationAsync(string day, CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes the events of a claimed segment to the cache in short transactions, then marks it hydrated.
    /// Until then no search shows them. The events are read as they are written, so the day does not have
    /// to fit in memory. Rows an earlier attempt left are deleted first.
    /// False when the segment stopped being 'hydrating' meanwhile, or was claimed a second time: it was
    /// evicted or deleted, and this changes nothing more. Throws
    /// <see cref="ArchiveVerificationException"/> when the number of events differs from the segment's event
    /// count. After that or any other failure, <see cref="AbortHydrationAsync"/> removes what was written.
    /// </summary>
    Task<bool> CompleteHydrationAsync(
        string day, IEnumerable<Event> events, string nowUtc, CancellationToken cancellationToken = default);

    /// <summary>Returns a segment that is 'hydrating' to cold and deletes its cache rows in short transactions
    /// (failed or interrupted hydration). A hydrated segment keeps its rows.</summary>
    Task AbortHydrationAsync(string day, CancellationToken cancellationToken = default);

    /// <summary>Returns segments stuck in 'hydrating' to cold and deletes what was written of them; used at
    /// startup after a crash.</summary>
    Task<IReadOnlyList<string>> ResetInterruptedHydrationsAsync(CancellationToken cancellationToken = default);

    /// <summary>Hydrated segments whose last_accessed_at is older than the given UTC timestamp, and those
    /// whose eviction was interrupted.</summary>
    Task<IReadOnlyList<string>> GetEvictableDaysAsync(
        string lastAccessedBefore, CancellationToken cancellationToken = default);

    /// <summary>Marks the segment cold, then deletes its cache rows in short transactions.</summary>
    Task EvictAsync(string day, CancellationToken cancellationToken = default);

    /// <summary>Segments whose day is strictly before cutoffDay (retention candidates).</summary>
    Task<IReadOnlyList<ArchiveSegment>> GetSegmentsBeforeAsync(
        string cutoffDay, CancellationToken cancellationToken = default);

    /// <summary>Removes the segment row and any cache rows; the caller deletes the file.</summary>
    Task DeleteSegmentAsync(string day, CancellationToken cancellationToken = default);

    /// <summary>Retention for disabled archiving: deletes hot events older than the UTC timestamp.</summary>
    Task<long> DeleteHotEventsBeforeAsync(string cutoffTimestamp, CancellationToken cancellationToken = default);

    /// <summary>The earliest UTC day with rows in the database (hot events or spans), or null when there
    /// is none. The size cap walks forward from here, dropping whole days oldest-first; an archived day
    /// is a file outside the database and does not count, nor does a day that is not a real date.</summary>
    Task<string?> GetOldestDataDayAsync(CancellationToken cancellationToken = default);

    /// <summary>The days in the database that are not real dates, as a hand-edited or damaged row has them.</summary>
    Task<IReadOnlyList<string>> GetUnreadableDataDaysAsync(CancellationToken cancellationToken = default);

    /// <summary>Deletes the hot events of exactly this day; returns the count removed.</summary>
    Task<long> DeleteHotEventsOfDayAsync(string day, CancellationToken cancellationToken = default);

    /// <summary>Reclaims free pages after archive/evict/retention deletions.</summary>
    Task IncrementalVacuumAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Folds the WAL back into the database file and reclaims freed pages, so the file length
    /// on disk reflects the deletes that just happened. The size cap runs it after every day it
    /// drops: until the freed pages are reclaimed the database measures as large as before, and
    /// the cap would drop another day. Measured — a 24 MB database under an 8 MB cap lost all
    /// three of its days instead of one.
    /// </summary>
    Task CompactAsync(CancellationToken cancellationToken = default);
}

/// <summary>A segment failed verification; the archive step was rolled back and hot rows kept.</summary>
public sealed class ArchiveVerificationException : Exception
{
    public ArchiveVerificationException(string message) : base(message)
    {
    }
}
