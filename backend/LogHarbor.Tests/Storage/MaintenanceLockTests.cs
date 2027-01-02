using LogHarbor.Core.Events;
using LogHarbor.Core.Storage;

namespace LogHarbor.Tests.Storage;

/// <summary>SQLite has one writer. A day deleted in one transaction kept ingestion waiting for 28 s on a real
/// disk, and a request gives up after 30, so maintenance has to let other writers in on the way.</summary>
public sealed class MaintenanceLockTests : IDisposable
{
    private const string Day = "2026-05-01";
    private const int Rows = 5000;
    private const string Now = "2026-07-13T12:00:00.0000000Z";

    private readonly string _dbPath =
        Path.Combine(Path.GetTempPath(), $"logharbor-test-{Guid.NewGuid():N}.db");

    private readonly LogHarborDb _db;
    private readonly SqliteEventStore _events;
    private readonly SqliteArchiveStore _store;

    public MaintenanceLockTests()
    {
        _db = new LogHarborDb(_dbPath);
        MigrationRunner.Apply(_db, Path.Combine(AppContext.BaseDirectory, "Migrations"));
        _events = new SqliteEventStore(_db);
        _store = new SqliteArchiveStore(_db);
    }

    public static TheoryData<string> Deletes =>
        ["archive", "retention", "size cap", "old spans", "spans of a day", "evict", "abort", "delete segment"];

    [Theory]
    [MemberData(nameof(Deletes))]
    public async Task ADelete_LetsAnotherWriterIn_OnTheWay(string path)
    {
        var (table, delete) = await PrepareAsync(path);
        var left = new List<long>();
        var clock = new GapClock(() =>
        {
            left.Add(Count(table));
            WriteRecentEvent();
        });

        await delete(new SqliteArchiveStore(_db, clock), new SqliteSpanStore(_db, clock));

        Assert.True(left.Count >= 2, $"other writers got in {left.Count} time(s) while {Rows} rows were deleted");
        Assert.Equal(left.OrderDescending().Distinct(), left);
        Assert.InRange(left[0], 1, Rows - 1);
        Assert.Equal(0, Count(table));
        Assert.Equal(left.Count, Count("events WHERE message = 'recent'"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AVacuum_LetsAnotherWriterIn_OnTheWay_AndFreesEveryPage(bool compact)
    {
        Execute("CREATE TABLE junk (data BLOB);" +
            "WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 40) " +
            "INSERT INTO junk SELECT zeroblob(1000000) FROM n; DROP TABLE junk;");
        var before = _db.GetDatabaseSizeBytes();
        var free = new List<long>();
        var store = new SqliteArchiveStore(_db, new GapClock(() =>
        {
            free.Add(Count("pragma_freelist_count WHERE freelist_count > 0"));
            WriteRecentEvent();
        }));

        await (compact ? store.CompactAsync() : store.IncrementalVacuumAsync());

        Assert.True(free.Count >= 2, $"other writers got in {free.Count} time(s) while 40 MB were reclaimed");
        Assert.Equal(0, Scalar("SELECT freelist_count FROM pragma_freelist_count;"));
        Assert.True(before - _db.GetDatabaseSizeBytes() > 39_000_000, $"{before} became {_db.GetDatabaseSizeBytes()}");
    }

    /// <summary>An event for the archived day that arrives meanwhile is not in the file. The newest ids go
    /// first here: if SQLite gave one of them out again, the next batch would delete the new event.</summary>
    [Fact]
    public async Task AnEventArrivingBetweenTwoBatches_ForTheDayBeingArchived_IsKept()
    {
        var ids = await _events.WriteBatchAsync(Enumerable.Range(0, Rows)
            .Select(i => MakeEvent($"{Day}T{23 - i / 250:D2}:00:00.0000000Z", "archived")).ToList());
        var late = 0;
        var store = new SqliteArchiveStore(_db, new GapClock(() =>
        {
            late++;
            _events.WriteBatchAsync([MakeEvent($"{Day}T10:00:00.0000000Z", "late")]).GetAwaiter().GetResult();
        }));

        await store.CommitSegmentAsync(MakeSegment(Rows), ids[^1]);

        Assert.True(late >= 2, $"only {late} event(s) arrived between batches");
        Assert.Equal($"late {late}, archived 0",
            $"late {Count("events WHERE message = 'late'")}, archived {Count("events WHERE message = 'archived'")}");
    }

    /// <summary>A day on its way out of the cache is cold, so it can be asked for again meanwhile.</summary>
    [Fact]
    public async Task ADayExtractedAgainWhileItIsEvicted_IsNotEmptied()
    {
        await PrepareAsync("evict");
        var again = false;
        var store = new SqliteArchiveStore(_db, new GapClock(() =>
        {
            if (!again)
            {
                again = true;
                HydrateAsync().GetAwaiter().GetResult();
            }
        }));

        await store.EvictAsync(Day);

        Assert.True(again, "nothing got in between");
        Assert.Equal($"hydrated, {Rows}", $"{(await _store.FindAsync(Day))!.Status}, {Count("events_cache")}");
    }

    [Fact]
    public async Task AnInterruptedEviction_LeavesTheDayCold_AndIsFinishedByTheNextPass()
    {
        await PrepareAsync("evict");
        var store = new SqliteArchiveStore(_db, new GapClock(() => throw new TimeoutException("died here")));

        await Assert.ThrowsAsync<TimeoutException>(() => store.EvictAsync(Day));

        Assert.Equal(SegmentStatus.Cold, (await _store.FindAsync(Day))!.Status);
        Assert.InRange(Count("events_cache"), 1, Rows - 1);
        Assert.Equal([Day], await _store.GetEvictableDaysAsync("2026-07-01T00:00:00.0000000Z"));
        await _store.EvictAsync(Day);
        Assert.Equal(0, Count("events_cache"));
        Assert.Empty(await _store.GetEvictableDaysAsync("2026-07-01T00:00:00.0000000Z"));
    }

    /// <summary>The rows to delete, the table they are in, and the call that deletes them.</summary>
    private async Task<(string Table, Func<SqliteArchiveStore, SqliteSpanStore, Task> Delete)> PrepareAsync(string path)
    {
        const string next = "2026-05-02T00:00:00.0000000Z";
        if (path.Contains("spans"))
        {
            await new SqliteSpanStore(_db).WriteBatchAsync(Enumerable.Range(0, Rows).Select(MakeSpan).ToList());
            return ("spans", (_, spans) => path == "old spans"
                ? spans.DeleteSpansOlderThanAsync(next)
                : spans.DeleteSpansOfDayAsync(Day));
        }

        var ids = await _events.WriteBatchAsync(
            Enumerable.Range(0, Rows).Select(_ => MakeEvent($"{Day}T10:00:00.0000000Z", "old")).ToList());
        const string old = "events WHERE message = 'old'";
        switch (path)
        {
            case "archive": return (old, (store, _) => store.CommitSegmentAsync(MakeSegment(Rows), ids[^1]));
            case "retention": return (old, (store, _) => store.DeleteHotEventsBeforeAsync(next));
            case "size cap": return (old, (store, _) => store.DeleteHotEventsOfDayAsync(Day));
        }

        await _store.CommitSegmentAsync(MakeSegment(Rows), ids[^1]);
        await HydrateAsync();
        switch (path)
        {
            case "evict": return ("events_cache", (store, _) => store.EvictAsync(Day));
            case "delete segment": return ("events_cache", (store, _) => store.DeleteSegmentAsync(Day));
        }
        Execute("UPDATE archive_segments SET status = 'hydrating';");
        return ("events_cache", (store, _) => store.AbortHydrationAsync(Day));
    }

    private async Task HydrateAsync()
    {
        Assert.True(await _store.TryBeginHydrationAsync(Day));
        await _store.CompleteHydrationAsync(Day, Enumerable.Range(1, Rows)
            .Select(id => MakeEvent($"{Day}T10:00:00.0000000Z", "old") with { Id = id }).ToList(), Now);
    }

    private void WriteRecentEvent() =>
        _events.WriteBatchAsync([MakeEvent(Now, "recent")]).GetAwaiter().GetResult();

    private static Event MakeEvent(string timestamp, string message) =>
        new(0, timestamp, "Information", message, null, null, null, timestamp);

    private static Span MakeSpan(int index) =>
        new(0, $"{index:x32}", $"{index:x16}", null, "GET /cart", "server", "shop", $"{Day}T10:00:00.0000000Z", 12,
            "ok", null, null, Now);

    private static ArchiveSegment MakeSegment(long eventCount) =>
        new(Day, $"events-{Day}.jsonl.br", eventCount, 100, 1000, SegmentStatus.Cold, null, null);

    private long Count(string from) => Scalar($"SELECT COUNT(*) FROM {from};");

    private long Scalar(string sql)
    {
        using var connection = _db.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return (long)command.ExecuteScalar()!;
    }

    private void Execute(string sql)
    {
        using var connection = _db.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    public void Dispose()
    {
        _db.ClearPool();
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            File.Delete(_dbPath + suffix);
        }
    }
}
