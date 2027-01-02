using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using LogHarbor.Core.Events;
using LogHarbor.Core.Storage;
using LogHarbor.Core.Telemetry;
using Microsoft.Data.Sqlite;

namespace LogHarbor.Core.Archiving;

/// <summary>What one retention pass removed. Kept apart because segments and event rows are
/// different units — summing them produces a number that means nothing. FileError is the last reason
/// an expired segment's file could not be deleted; that segment stays listed for the next pass.
/// FilesMissing counts the removed segments whose file was not there to delete.</summary>
public sealed record RetentionResult(
    int Segments, long Rows, int FilesMissing = 0, Exception? FileError = null)
{
    public bool RemovedAnything => Segments > 0 || Rows > 0;
}

/// <summary>What one size-cap pass removed, and where the file ended up. DaysDropped counts
/// whole UTC days, because that is the unit the cap deletes in. ArchiveError is the last reason a
/// day that was due could not be compressed first; the cap carries on without it. FailedDays holds
/// every day that was tried and failed, with its own reason, also those dropped since; it is empty
/// when archiving failed before it reached a day. UnreadableDays are the days that are not real dates:
/// the cap never drops them, so it names them once it has to drop days.</summary>
public sealed record SizeCapResult(
    int DaysDropped, long Rows, long Spans, long DatabaseSizeBytes,
    int DaysArchived = 0, Exception? ArchiveError = null,
    IReadOnlyDictionary<string, Exception>? FailedDays = null,
    IReadOnlyList<string>? UnreadableDays = null)
{
    public bool RemovedAnything => DaysDropped > 0;
}

/// <summary>Some due days could not be archived. Created holds the ones that were; a day in neither
/// list was not tried, because the folder or the disk failed first. An exception rather than a field
/// of the result, so no caller can take a partial pass for a complete one.</summary>
public sealed class ArchiveDaysFailedException(
    IReadOnlyList<ArchiveSegment> created, IReadOnlyDictionary<string, Exception> failedDays)
    : Exception(Describe(failedDays), failedDays.Values.Last())
{
    public IReadOnlyList<ArchiveSegment> Created { get; } = created;

    public IReadOnlyDictionary<string, Exception> FailedDays { get; } = failedDays;

    /// <summary>"2026-05-01: reason; 2026-05-02: reason", for one log line; the first ten.</summary>
    public static string Describe(IReadOnlyDictionary<string, Exception> failedDays) =>
        LoggedDays.Join("; ", failedDays.Select(failed => $"{failed.Key}: {failed.Value.Message}"));
}

/// <summary>Days for one log line. They are text from the database, and a damaged or hand-edited row can
/// hold anything, in any number.</summary>
public static class LoggedDays
{
    private const int MaxNamed = 10;

    /// <summary>Room for a day with the reason it failed, which may hold a path.</summary>
    private const int MaxEntryLength = 500;

    public static string Join(string separator, IEnumerable<string> days)
    {
        var all = days.ToList();
        var named = string.Join(separator, all.Take(MaxNamed).Select(day => DisplayName.Clean(day, MaxEntryLength)));
        return all.Count > MaxNamed ? $"{named}{separator}and {all.Count - MaxNamed} more" : named;
    }
}

/// <summary>
/// Tiered-storage jobs (docs/archiving.md): compress old days to disk, hydrate them back
/// on demand, evict stale cache rows, and apply retention. File paths are always built
/// server-side from the archive directory.
/// </summary>
public sealed class Archiver
{
    private static readonly JsonSerializerOptions LineOptions = new(JsonSerializerDefaults.Web);

    /// <summary>SQLITE_FULL: the database or its disk has no room left.</summary>
    private const int SqliteFull = 13;

    private readonly IArchiveStore _store;
    private readonly ISpanStore _spans;
    private readonly ISettingsStore _settings;

    public string ArchiveDirectory { get; }

    public Archiver(IArchiveStore store, ISpanStore spans, ISettingsStore settings, string archiveDirectory)
    {
        _store = store;
        _spans = spans;
        _settings = settings;
        ArchiveDirectory = Path.GetFullPath(archiveDirectory);
    }

    /// <summary>
    /// Exports every full UTC day older than CompressAfterDays to a Brotli segment,
    /// verifies it, then deletes the hot rows. Returns the segments created. First finishes the
    /// deletes an earlier run was stopped in.
    /// </summary>
    /// <exception cref="ArchiveDaysFailedException">Thrown at the end when at least one day failed.
    /// A failed day is skipped, but a failing folder or full disk ends the run at that day. Days not
    /// archived keep their rows and are due again in the next run.</exception>
    public async Task<IReadOnlyList<ArchiveSegment>> RunArchiveAsync(
        DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        var started = Stopwatch.GetTimestamp();
        try
        {
            var settings = await _settings.GetMaintenanceSettingsAsync(cancellationToken);
            var created = new List<ArchiveSegment>();
            var failedDays = new SortedDictionary<string, Exception>(StringComparer.Ordinal);

            // one day that always fails would keep every later day out of the archive until retention
            // deletes them uncompressed. False when the later days would fail the same way
            async Task<bool> TryDayAsync(string day, Func<Task> work)
            {
                try
                {
                    await work();
                    return true;
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    failedDays[day] = ex;
                    return !FailsEveryDay(ex);
                }
            }

            // also with archiving switched off since: those rows are in a file already
            var unfinished = await _store.GetUnfinishedDeletesAsync(cancellationToken);
            var goOn = true;
            foreach (var segment in unfinished)
            {
                goOn = goOn && await TryDayAsync(segment.Day, () => FinishDeleteAsync(segment, cancellationToken));
            }

            if (goOn && settings.ArchivingEnabled)
            {
                var cutoffDay = ToDay(now.UtcDateTime.Date.AddDays(-settings.CompressAfterDays));
                foreach (var day in await _store.GetArchivableDaysAsync(cutoffDay, cancellationToken))
                {
                    goOn = await TryDayAsync(day, async () =>
                    {
                        // the day list and the day's rows are read on separate connections, so a retention
                        // pass or a manual delete in between can empty it; skipping beats failing on it
                        if (await ArchiveDayAsync(day, cancellationToken) is { } segment)
                        {
                            created.Add(segment);
                        }
                    });
                    if (!goOn)
                    {
                        break;
                    }
                }
            }

            if (created.Count > 0 || unfinished.Count > 0)
            {
                await _store.IncrementalVacuumAsync(cancellationToken);
            }
            if (failedDays.Count > 0)
            {
                throw new ArchiveDaysFailedException(created, failedDays);
            }
            return created;
        }
        finally
        {
            LogHarborMetrics.ArchiveJobDuration.Record(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
    }

    private async Task FinishDeleteAsync(ArchiveSegment segment, CancellationToken cancellationToken)
    {
        // a power cut is one way to get here, and the rows may be all that it left
        var file = new FileInfo(SegmentPathOf(segment.FilePath));
        if (!file.Exists || file.Length != segment.SizeBytes)
        {
            throw new ArchiveVerificationException(
                $"its archive file {file.FullName} is missing or incomplete, so the events of that day that are " +
                "still in the database were kept. Put the file back to finish.");
        }
        await _store.FinishDeleteAsync(segment.Day, cancellationToken);
    }

    /// <summary>The folder or the disk failed, not the day. Every other day would fail the same way, and
    /// the size cap repeats the run each round: N due days would cost N² day reads when space is
    /// short.</summary>
    private static bool FailsEveryDay(Exception error) =>
        error is IOException or UnauthorizedAccessException or SqliteException { SqliteErrorCode: SqliteFull };

    /// <summary>
    /// Loads a claimed (hydrating) segment's file into events_cache and marks it hydrated.
    /// The caller claims the segment via <see cref="IArchiveStore.TryBeginHydrationAsync"/> first.
    /// False when the day is not being extracted, or no longer: the size ceiling, eviction or retention
    /// took it back, and nothing of it is left to clean up.
    /// </summary>
    public async Task<bool> HydrateAsync(string day, CancellationToken cancellationToken = default)
    {
        if (await _store.FindAsync(day, cancellationToken) is not { Status: SegmentStatus.Hydrating } segment)
        {
            return false;
        }
        var now = ClefParser.FormatTimestamp(DateTimeOffset.UtcNow);
        return await _store.CompleteHydrationAsync(
            day, ReadSegment(SegmentPathOf(segment.FilePath)), now, cancellationToken);
    }

    /// <summary>Evicts hydrated segments not read for HydrationKeepDays. Returns the evicted days.</summary>
    public async Task<IReadOnlyList<string>> RunEvictionAsync(
        DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        var settings = await _settings.GetMaintenanceSettingsAsync(cancellationToken);
        var lastAccessedBefore = ClefParser.FormatTimestamp(now.AddDays(-settings.HydrationKeepDays));

        var days = await _store.GetEvictableDaysAsync(lastAccessedBefore, cancellationToken);
        foreach (var day in days)
        {
            await _store.EvictAsync(day, cancellationToken);
        }

        if (days.Count > 0)
        {
            await _store.IncrementalVacuumAsync(cancellationToken);
        }
        return days;
    }

    /// <summary>
    /// Deletes segments older than RetentionDays (row, cache rows, file) and every hot event
    /// past the same cutoff, so retention means the same thing whether archiving is on or off.
    /// </summary>
    /// <remarks>
    /// The hot delete is not optional. A day that already has a segment is never re-archived
    /// (<see cref="IArchiveStore.GetArchivableDaysAsync"/>), so late arrivals for it stay hot —
    /// and while the hot delete only ran with archiving disabled, those rows could never be
    /// archived and never be deleted. On the test instance that had already stranded 22,226
    /// events, 39% of the table, from a single backfill. It also made retention silently mean
    /// max(RetentionDays, CompressAfterDays) for everything else.
    ///
    /// Runs after <see cref="RunArchiveAsync"/> in the scheduler, so a day about to be archived
    /// still is; this only removes what is already past the retention cutoff.
    /// </remarks>
    public async Task<RetentionResult> RunRetentionAsync(
        DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        var settings = await _settings.GetMaintenanceSettingsAsync(cancellationToken);
        var cutoffDay = ToDay(now.UtcDateTime.Date.AddDays(-settings.RetentionDays));

        var expired = await _store.GetSegmentsBeforeAsync(cutoffDay, cancellationToken);
        var removed = 0;
        var missing = 0;
        Exception? fileError = null;
        foreach (var segment in expired)
        {
            // file first: the row is the only record that the file exists, so a file that cannot be
            // deleted has to keep it or it stays on the disk for good. A crash in between leaves a
            // row without a file, which the next pass removes
            var path = SegmentPathOf(segment.FilePath);
            var found = File.Exists(path);
            try
            {
                File.Delete(path);
            }
            catch (DirectoryNotFoundException)
            {
                // the whole folder is gone (a database restored on its own), and the file with it
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                fileError = ex;
                continue;
            }
            await _store.DeleteSegmentAsync(segment.Day, cancellationToken);
            removed++;
            missing += found ? 0 : 1;
        }

        var rows = await _store.DeleteHotEventsBeforeAsync(
            SqliteArchiveStore.DayStart(cutoffDay), cancellationToken);

        if (removed > 0 || rows > 0)
        {
            await _store.IncrementalVacuumAsync(cancellationToken);
        }
        return new RetentionResult(removed, rows, missing, fileError);
    }

    /// <summary>
    /// Drops whole days from the database, oldest first, until it fits under MaxDatabaseBytes.
    /// </summary>
    /// <remarks>
    /// The emergency brake behind the three time settings. Those describe how long data
    /// SHOULD be kept; this one is about the disk actually running out, which was measured to
    /// take the server down while it still reported itself healthy. It deliberately overrides
    /// RetentionDays: keeping the configured history is worth less than staying able to accept
    /// the next event, and losing the oldest day is a better failure than losing all writes.
    ///
    /// Archived days stay: their files are not in the file being measured, so deleting them lost the
    /// oldest history without freeing a byte of it. RetentionDays is what removes them.
    ///
    /// Extracted days go first and cost nothing: each is a second copy of a file that stays. Any
    /// viewer may extract, so without this, reading old days deleted the archive for good. So do days whose
    /// extraction or eviction is not finished: their rows count in the size as well.
    ///
    /// Days already due for compression are archived before any day is dropped: this runs before the
    /// daily archive job, and used to delete for good what that job was about to keep. When that
    /// fails (a full disk is the likely reason) and the days that could be archived were not
    /// enough, the oldest day is dropped anyway, because the brake has to hold; the next round tries
    /// again with the space that freed. Every round with a failure drops a day or ends the pass, so
    /// a day that always fails cannot keep it going.
    ///
    /// A day that is not a real date (a hand-edited or damaged row) is skipped and reported: how old
    /// it is would be a guess. When only such days are left the pass ends, over the ceiling or not.
    ///
    /// A day goes whole, spans included: they fill the same file, and a cap that could only drop
    /// logs would delete every one of them without getting under a ceiling the spans exceed.
    ///
    /// Runs on the scheduler's hourly tick rather than the daily one — a volume filling up
    /// cannot wait until tomorrow.
    /// </remarks>
    public async Task<SizeCapResult> RunSizeCapAsync(
        DateTimeOffset now, Func<long> databaseSizeBytes, CancellationToken cancellationToken = default)
    {
        var settings = await _settings.GetMaintenanceSettingsAsync(cancellationToken);
        if (!settings.SizeCapEnabled)
        {
            return new SizeCapResult(0, 0, 0, databaseSizeBytes());
        }

        var daysDropped = 0;
        var daysArchived = 0;
        Exception? archiveError = null;
        var failedDays = new SortedDictionary<string, Exception>(StringComparer.Ordinal);
        IReadOnlyList<string>? unreadableDays = null;
        long rowsDeleted = 0;
        long spansDeleted = 0;
        var size = databaseSizeBytes();
        if (size > settings.MaxDatabaseBytes)
        {
            // an extraction that failed leaves free pages, which count in the size: no day has to go for them
            await _store.CompactAsync(cancellationToken);
            size = databaseSizeBytes();
        }
        while (size > settings.MaxDatabaseBytes)
        {
            // checked every round, not once: a day can be asked for while this pass is running
            if (await EvictAllAsync(cancellationToken))
            {
                await _store.CompactAsync(cancellationToken);
                var left = databaseSizeBytes();
                // only when it helped: a day claimed again every round would keep the pass going for ever
                var helped = left < size;
                size = left;
                if (helped)
                {
                    continue;
                }
            }

            var unfinished = (await _store.GetUnfinishedDeletesAsync(cancellationToken)).Count > 0;
            var (archived, error) = await TryArchiveAsync(now, failedDays, cancellationToken);
            daysArchived += archived;
            archiveError = error ?? archiveError;
            if (archived > 0 || unfinished || error is not null)
            {
                // that can take minutes, and a day asked for meanwhile would count as data below
                await EvictAllAsync(cancellationToken);
                // measured after a failure too: the days that did not fail may have been enough
                await _store.CompactAsync(cancellationToken);
                size = databaseSizeBytes();
                if (error is null || size <= settings.MaxDatabaseBytes)
                {
                    continue;
                }
            }

            unreadableDays ??= await _store.GetUnreadableDataDaysAsync(cancellationToken);
            var oldest = await _store.GetOldestDataDayAsync(cancellationToken);
            if (oldest is null)
            {
                break; // nothing left to drop; the file is as small as it gets
            }

            // exactly this day, not everything before the next one: that would take unreadable days along
            rowsDeleted += await _store.DeleteHotEventsOfDayAsync(oldest, cancellationToken);
            spansDeleted += await _spans.DeleteSpansOfDayAsync(oldest, cancellationToken);
            daysDropped++;

            // compact, not just vacuum: the cap is about the disk, and in WAL mode the file
            // does not shrink until the freed pages are checkpointed back into it
            await _store.CompactAsync(cancellationToken);
            var next = databaseSizeBytes();
            if (next >= size && await _store.GetOldestDataDayAsync(cancellationToken) == oldest)
            {
                break; // dropping that day changed nothing and it is still there: stop rather than spin
            }
            size = next;
        }
        return new SizeCapResult(
            daysDropped, rowsDeleted, spansDeleted, size, daysArchived, archiveError, failedDays, unreadableDays);
    }

    /// <summary>Archives what is due and hands a failure back, so the cap can both report it and go on.
    /// Failed days are added to <paramref name="failedDays"/>: a later round no longer sees the ones
    /// dropped in between.</summary>
    private async Task<(int Archived, Exception? Error)> TryArchiveAsync(
        DateTimeOffset now, IDictionary<string, Exception> failedDays, CancellationToken cancellationToken)
    {
        try
        {
            return ((await RunArchiveAsync(now, cancellationToken)).Count, null);
        }
        catch (ArchiveDaysFailedException ex)
        {
            foreach (var (day, error) in ex.FailedDays)
            {
                failedDays[day] = error;
            }
            return (ex.Created.Count, ex.InnerException);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (0, ex);
        }
    }

    /// <summary>Returns every extracted day to cold, however recently it was read, and every day that is being
    /// extracted: that extraction stops at its next step. Finishes evictions that were interrupted.</summary>
    private async Task<bool> EvictAllAsync(CancellationToken cancellationToken)
    {
        var days = (await _store.ListAsync(cancellationToken))
            .Where(segment => segment.Status != SegmentStatus.Cold)
            .Select(segment => segment.Day)
            .Union(await _store.GetEvictableDaysAsync(
                ClefParser.FormatTimestamp(DateTimeOffset.MaxValue), cancellationToken))
            .ToList();
        foreach (var day in days)
        {
            await _store.EvictAsync(day, cancellationToken);
        }
        return days.Count > 0;
    }

    /// <summary>Null when the day turned out to hold no events — no segment row, no file.</summary>
    private async Task<ArchiveSegment?> ArchiveDayAsync(string day, CancellationToken cancellationToken)
    {
        await using var events = _store.ReadDayAsync(day, cancellationToken).GetAsyncEnumerator(cancellationToken);
        // before anything touches the folder: this read also refuses a day that is not a real date, and
        // the day names the file
        if (!await events.MoveNextAsync())
        {
            return null;
        }

        var fileName = $"events-{day}.jsonl.br";
        var finalPath = Path.Combine(ArchiveDirectory, fileName);
        var tempPath = finalPath + ".tmp";

        // with days listed, a missing folder is a volume that is not mounted, and a file written in its
        // place is hidden once the volume is back
        if (!Directory.Exists(ArchiveDirectory) && (await _store.ListAsync(cancellationToken)).Count > 0)
        {
            throw new DirectoryNotFoundException(
                $"The archive folder {ArchiveDirectory} is missing, but the database lists archived days. Mount its " +
                "volume, or create the folder if the archive files are gone for good.");
        }
        Directory.CreateDirectory(ArchiveDirectory);
        // leftovers of an interrupted run: without a segment row the file is not authoritative
        File.Delete(finalPath);

        WrittenSegment written;
        try
        {
            written = await WriteSegmentFileAsync(tempPath, events);
            // ends the read transaction, so the WAL can be folded back while the file is verified
            await events.DisposeAsync();

            var verifiedCount = CountVerifiedEvents(tempPath);
            if (verifiedCount != written.Count)
            {
                throw new ArchiveVerificationException(
                    $"day {day}: wrote {written.Count} events but the segment file has {verifiedCount} lines.");
            }
            File.Move(tempPath, finalPath);
        }
        finally
        {
            File.Delete(tempPath);
        }

        var segment = new ArchiveSegment(
            day, fileName, written.Count, new FileInfo(finalPath).Length, written.UncompressedBytes,
            SegmentStatus.Cold, HydratedAt: null, LastAccessedAt: null);
        try
        {
            await _store.CommitSegmentAsync(segment, written.MaxId, cancellationToken);
        }
        catch
        {
            // not once the segment is recorded: rows deleted since then exist only in this file
            if (await _store.FindAsync(day, CancellationToken.None) is null)
            {
                File.Delete(finalPath);
            }
            throw;
        }
        return segment;
    }

    /// <summary>What went into a segment file, counted from the rows written: the delete goes by it.</summary>
    private readonly record struct WrittenSegment(long Count, long MaxId, long UncompressedBytes);

    /// <summary>Writes the row <paramref name="events"/> is on and every row after it.</summary>
    private static async Task<WrittenSegment> WriteSegmentFileAsync(string path, IAsyncEnumerator<Event> events)
    {
        using var file = File.Create(path);
        var written = new WrittenSegment(0, long.MinValue, 0);
        // closed before the flush below: Brotli writes its last block only when it is disposed
        using (var brotli = new BrotliStream(file, CompressionLevel.Optimal, leaveOpen: true))
        using (var writer = new StreamWriter(brotli, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
        {
            do
            {
                var item = events.Current;
                var line = JsonSerializer.Serialize(item, LineOptions);
                writer.Write(line);
                writer.Write('\n');
                written = new WrittenSegment(
                    written.Count + 1,
                    Math.Max(written.MaxId, item.Id),
                    written.UncompressedBytes + Encoding.UTF8.GetByteCount(line) + 1);
            }
            while (await events.MoveNextAsync());
        }
        // the day's rows are deleted next: after a power cut the delete must not be on the disk alone
        file.Flush(flushToDisk: true);
        return written;
    }

    /// <summary>
    /// Streams a segment file back into events. One reader for both callers: verification used to
    /// count lines without parsing them, so a segment whose JSON was corrupt passed the check and
    /// only failed years later at hydrate time. Now the write path proves the file parses.
    /// </summary>
    private static IEnumerable<Event> ReadSegment(string path)
    {
        using var file = File.OpenRead(path);
        using var brotli = new BrotliStream(file, CompressionMode.Decompress);
        using var reader = new StreamReader(brotli, Encoding.UTF8);

        while (reader.ReadLine() is { } line)
        {
            if (line.Length == 0)
            {
                continue;
            }
            yield return JsonSerializer.Deserialize<Event>(line, LineOptions)
                ?? throw new ArchiveVerificationException($"{Path.GetFileName(path)}: null event line.");
        }
    }

    private static long CountVerifiedEvents(string path) => ReadSegment(path).LongCount();

    /// <summary>file_path is stored as a bare file name; strip any directories as defense in depth.</summary>
    public string SegmentPathOf(string filePath) =>
        Path.Combine(ArchiveDirectory, Path.GetFileName(filePath));

    private static string ToDay(DateTime date) => date.ToString("yyyy-MM-dd");
}
