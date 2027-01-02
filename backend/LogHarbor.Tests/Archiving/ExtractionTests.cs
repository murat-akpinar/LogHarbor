using System.IO.Compression;
using LogHarbor.Api.Archiving;
using LogHarbor.Core.Archiving;
using LogHarbor.Core.Events;
using LogHarbor.Core.Query;
using LogHarbor.Core.Storage;
using LogHarbor.Tests.Api;
using LogHarbor.Tests.Storage;
using Microsoft.Extensions.Logging;

namespace LogHarbor.Tests.Archiving;

/// <summary>An archived day comes back in many short transactions, so that ingestion gets in between. That
/// leaves room for everything else too: a search, the size ceiling, retention, a shutdown.</summary>
public sealed class ExtractionTests : IDisposable
{
    private const string Day = "2026-05-01";
    private const string NextDay = "2026-05-02";
    private const string HotDay = "2026-07-12";
    private const string TraceId = "0af7651916cd43dd8448eb211c80319c";
    private const int Rows = 2500;
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-07-13T12:00:00Z");

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"logharbor-test-extract-{Guid.NewGuid():N}");
    private readonly LogHarborDb _db;
    private readonly SqliteEventStore _events;
    private readonly SqliteArchiveStore _store;
    private readonly Archiver _archiver;

    public ExtractionTests()
    {
        _db = new LogHarborDb(Path.Combine(_root, "logs.db"));
        MigrationRunner.Apply(_db, Path.Combine(AppContext.BaseDirectory, "Migrations"));
        _events = new SqliteEventStore(_db);
        _store = new SqliteArchiveStore(_db);
        _archiver = MakeArchiver(_store);
    }

    [Fact]
    public async Task AnExtraction_LetsAnotherWriterIn_OnTheWay_AndShowsNothingUntilItIsComplete()
    {
        await ArchiveAsync(Rows);
        await ExtractAsync(NextDay); // so that searches look at extracted rows at all
        var there = new List<long>();
        var seen = new List<int>();

        await ExtractAsync(Day, () =>
        {
            there.Add(CachedRows());
            _events.WriteBatchAsync([MakeEvent($"{HotDay}T10:00:00.0000000Z", "recent")]).GetAwaiter().GetResult();
            seen.Add(SearchAsync(Day).GetAwaiter().GetResult());
        });

        Assert.True(there.Count >= 2, $"other writers got in {there.Count} time(s) while {Rows} rows were written");
        Assert.All(there.Prepend(0).Zip(there), step => Assert.InRange(step.Second - step.First, 0, 1000));
        Assert.All(seen, count => Assert.Equal(0, count));
        Assert.Equal(there.Count, Count("events WHERE message = 'recent'"));
        Assert.Equal($"hydrated, {Rows}", await StateAsync());
        Assert.Equal(Rows, await SearchAsync(Day));
    }

    /// <summary>One event can hold 256 KB, and a thousand of those are one long transaction again.</summary>
    [Fact]
    public async Task AnExtraction_OfLargeEvents_WritesFewerAtATime()
    {
        await ArchiveAsync(40, new string('x', 250_000));
        var there = new List<long>();

        await ExtractAsync(Day, () => there.Add(CachedRows()));

        // 4 MB hold 16 of them, and the one that goes over the limit still belongs to the step
        Assert.True(there.Count >= 2, $"other writers got in {there.Count} time(s) while 10 MB were written");
        Assert.All(there.Prepend(0).Zip(there), step => Assert.InRange(step.Second - step.First, 0, 17));
        Assert.Equal("hydrated, 40", await StateAsync());
    }

    /// <summary>A search takes extracted rows as soon as any day in its range is extracted, so a day that is
    /// only partly there was shown as if it were whole.</summary>
    [Theory]
    [InlineData("half written")]
    [InlineData("half evicted")]
    public async Task ADayThatIsNotWhole_IsInNoResult(string state)
    {
        await ArchiveAsync(Rows);
        await ExtractAsync(Day);
        await ExtractAsync(NextDay);
        var id = Count($"(SELECT MAX(id) AS id FROM events_cache WHERE segment_day = '{Day}')", "id");
        if (state == "half written")
        {
            Execute($"UPDATE archive_segments SET status = 'hydrating' WHERE day = '{Day}';");
        }
        else
        {
            var dying = new SqliteArchiveStore(_db, new GapClock(() => throw new TimeoutException("died here")));
            await Assert.ThrowsAsync<TimeoutException>(() => dying.EvictAsync(Day));
        }
        Assert.InRange(CachedRows(), 1, Rows);

        const string from = $"{Day}T00:00:00.0000000Z", to = $"{HotDay}T00:00:00.0000000Z";
        var found = new Dictionary<string, long>
        {
            ["search"] = (await _events.QueryAsync(new EventQuery(null, null, null, null, 5000))).Events.Count,
            ["text search"] = await SearchAsync("archived"),
            ["by id"] = await _events.FindAsync(id) is null ? 0 : 1,
            ["trace"] = (await _events.GetTraceEventsAsync(TraceId)).Events.Count,
            ["summary"] = (await _events.GetSummaryAsync(null, from, to)).Total,
            ["filtered summary"] = (await _events.GetSummaryAsync(Filter("'archived'"), from, to)).Total,
        };

        // the next day's one event is whole, and it stays; the plain search also has the hot one
        Assert.Equal(["search 2", "text search 1", "by id 0", "trace 1", "summary 1", "filtered summary 1"],
            found.Select(entry => $"{entry.Key} {entry.Value}"));
    }

    [Fact]
    public async Task RetentionDeletingTheDayMeanwhile_StopsTheExtraction()
    {
        await ArchiveAsync(Rows);

        await ExtractAsync(Day, Once(() => _archiver.RunRetentionAsync(Now.AddYears(2)).GetAwaiter().GetResult()));

        Assert.Empty(await _store.ListAsync());
        Assert.Equal(0, CachedRows());
    }

    [Fact]
    public async Task ADayEvictedMeanwhile_StopsTheExtraction_AndStaysCold()
    {
        await ArchiveAsync(Rows);

        await ExtractAsync(Day, Once(() => _store.EvictAsync(Day).GetAwaiter().GetResult()));

        Assert.Equal("cold, 0", await StateAsync());
    }

    /// <summary>The first extraction cannot tell the second claim from its own, but the rows it wrote before
    /// the eviction are gone. The second claim has its own place in the queue and starts over.</summary>
    [Fact]
    public async Task ADayEvictedAndClaimedAgainMeanwhile_IsNotShownWithRowsMissing_AndTheSecondClaimCompletesIt()
    {
        await ArchiveAsync(Rows);

        await ExtractAsync(Day, Once(() =>
        {
            _store.EvictAsync(Day).GetAwaiter().GetResult();
            Assert.True(_store.TryBeginHydrationAsync(Day).GetAwaiter().GetResult());
        }));

        Assert.Equal(SegmentStatus.Hydrating, (await _store.FindAsync(Day))!.Status);

        await _archiver.HydrateAsync(Day);

        Assert.Equal($"hydrated, {Rows}", await StateAsync());
    }

    [Theory]
    [InlineData("short")]
    [InlineData("damaged")]
    public async Task AFileThatIsNotWhole_LeavesNothingBehind_AndTheDayCanBeExtractedOnceItIsBack(string file)
    {
        await ArchiveAsync(Rows);
        var path = _archiver.SegmentPathOf($"events-{Day}.jsonl.br");
        var whole = await File.ReadAllBytesAsync(path);
        await File.WriteAllBytesAsync(path, file == "short" ? WithoutTheLastLine(whole) : whole[..(whole.Length / 2)]);
        Assert.True(await _store.TryBeginHydrationAsync(Day));

        var error = await Record.ExceptionAsync(() => _archiver.HydrateAsync(Day));

        Assert.NotNull(error);
        if (file == "short")
        {
            Assert.Equal($"day {Day}: segment file has {Rows - 1} events, expected {Rows}.", error.Message);
        }
        Assert.Equal(0, await SearchAsync(Day));
        await _store.AbortHydrationAsync(Day);
        Assert.Equal("cold, 0", await StateAsync());

        await File.WriteAllBytesAsync(path, whole);
        await ExtractAsync(Day);
        Assert.Equal($"hydrated, {Rows}", await StateAsync());
    }

    [Fact]
    public async Task AShutdownHalfWay_ShowsNothing_AndTheDayCanBeExtractedAfterTheRestart()
    {
        await ArchiveAsync(Rows);
        using var stopping = new CancellationTokenSource();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => ExtractAsync(Day, stopping.Cancel, stopping.Token));

        Assert.InRange(CachedRows(), 1, Rows - 1);
        Assert.Equal(0, await SearchAsync(Day));
        Assert.Equal([Day], await _store.ResetInterruptedHydrationsAsync());
        Assert.Equal("cold, 0", await StateAsync());
        await ExtractAsync(Day);
        Assert.Equal($"hydrated, {Rows}", await StateAsync());
    }

    /// <summary>An eviction that died leaves rows with a cold day, and that day can be asked for.</summary>
    [Fact]
    public async Task RowsLeftByAnEarlierAttempt_AreClearedInShortSteps_BeforeTheDayIsWritten()
    {
        await ArchiveAsync(Rows);
        await ExtractAsync(Day);
        Execute($"UPDATE archive_segments SET status = 'cold' WHERE day = '{Day}'; " +
            "UPDATE events_cache SET level = 'leftover';");
        var left = new List<long>();

        await ExtractAsync(Day, () => left.Add(Count("events_cache WHERE level = 'leftover'")));

        Assert.Equal([1500, 500], left.Take(2));
        Assert.Equal(0, Count("events_cache WHERE level = 'leftover'"));
        Assert.Equal($"hydrated, {Rows}", await StateAsync());
    }

    [Fact]
    public async Task AbortingAnExtraction_DoesNotEmptyADayThatIsExtracted()
    {
        await ArchiveAsync(Rows);
        await ExtractAsync(Day);

        await _store.AbortHydrationAsync(Day);

        Assert.Equal($"hydrated, {Rows}", await StateAsync());
    }

    /// <summary>A day can be queued twice: evicted while it waits, then asked for again.</summary>
    [Fact]
    public async Task TheWorker_LeavesAQueuedDayAlone_ThatIsExtractedAlready()
    {
        await ArchiveAsync(Rows);
        await ExtractAsync(Day);
        File.Delete(_archiver.SegmentPathOf($"events-{Day}.jsonl.br"));
        Assert.True(await _store.TryBeginHydrationAsync(NextDay));

        var logs = await RunWorkerAsync(_store, until: $"Hydrated archive segment {NextDay}", Day, NextDay);

        Assert.Equal($"hydrated, {Rows}", await StateAsync());
        Assert.DoesNotContain(logs, entry => entry.Level >= LogLevel.Error);
    }

    /// <summary>An error that leaves the worker stops the whole server.</summary>
    [Fact]
    public async Task TheWorker_GoesOn_WhenAFailedDayCannotBeCleanedUpEither()
    {
        await ArchiveAsync(Rows);
        File.Delete(_archiver.SegmentPathOf($"events-{Day}.jsonl.br"));
        Assert.True(await _store.TryBeginHydrationAsync(Day));
        Assert.True(await _store.TryBeginHydrationAsync(NextDay));
        Execute("CREATE TRIGGER broken BEFORE UPDATE ON archive_segments WHEN new.status = 'cold' " +
            "BEGIN SELECT RAISE(ABORT, 'disk I/O error'); END;");

        var logs = await RunWorkerAsync(_store, until: $"Hydrated archive segment {NextDay}", Day, NextDay);

        Assert.Contains(logs, entry => entry.Level == LogLevel.Error && entry.Message.Contains($"of {Day} could not be removed"));
    }

    [Theory]
    [InlineData("size ceiling")]
    [InlineData("retention")]
    public async Task TheWorker_LogsAnExtractionStoppedOnPurpose_AsThat_AndGoesOn(string by)
    {
        await ArchiveAsync(Rows);
        var stop = Once(() => _ = by == "retention"
            ? (object)_archiver.RunRetentionAsync(Now.AddYears(2)).GetAwaiter().GetResult()
            : CapAt(1).RunSizeCapAsync(Now, _db.GetDatabaseSizeBytes).GetAwaiter().GetResult());
        Assert.True(await _store.TryBeginHydrationAsync(Day));

        var logs = await RunWorkerAsync(
            new SqliteArchiveStore(_db, new GapClock(stop)), until: $"Extraction of {Day} stopped", Day);

        Assert.DoesNotContain(logs, entry => entry.Level >= LogLevel.Error);
        Assert.Equal(0, CachedRows());
    }

    /// <summary>What an extraction leaves in the database is a second copy of a file. Counted as data, it
    /// pushed the file over the ceiling, and the oldest hot day was deleted for good.</summary>
    [Theory]
    [InlineData("being written")]
    [InlineData("being removed")]
    [InlineData("free pages only")]
    public async Task SizeCap_RemovesWhatAnExtractionLeft_BeforeItDropsAHotDay(string left)
    {
        await ArchiveAsync(Rows, new string('x', 500));
        await _store.CompactAsync();
        var ceiling = _db.GetDatabaseSizeBytes() + 200_000;
        await ExtractAsync(Day);
        switch (left)
        {
            case "being written": Execute("UPDATE archive_segments SET status = 'hydrating';"); break;
            case "being removed": Execute("UPDATE archive_segments SET status = 'cold';"); break;
            default: await _store.EvictAsync(Day); break;
        }
        Assert.True(_db.GetDatabaseSizeBytes() > ceiling, "the extraction did not take the file over the ceiling");

        var result = await CapAt(ceiling).RunSizeCapAsync(Now, _db.GetDatabaseSizeBytes);

        Assert.Equal("dropped 0, hot 1", $"dropped {result.DaysDropped}, hot {Count("events")}");
        Assert.Equal("cold, 0", await StateAsync());
        Assert.InRange(result.DatabaseSizeBytes, 1, ceiling);
    }

    [Fact]
    public async Task SizeCap_DuringAnExtraction_TakesTheCopy_NotTheHotDay()
    {
        await ArchiveAsync(Rows, new string('x', 500));
        await _store.CompactAsync();
        var ceiling = _db.GetDatabaseSizeBytes() + 200_000;
        SizeCapResult? result = null;

        await ExtractAsync(Day, Once(() =>
            result = CapAt(ceiling).RunSizeCapAsync(Now, _db.GetDatabaseSizeBytes).GetAwaiter().GetResult()));

        Assert.NotNull(result);
        Assert.Equal("dropped 0, hot 1", $"dropped {result.DaysDropped}, hot {Count("events")}");
        Assert.Equal("cold, 0", await StateAsync());
    }

    /// <summary>Archiving a day can take minutes. One extracted meanwhile is measured with the rest when
    /// another day fails to archive, which is when the ceiling starts to drop days.</summary>
    [Fact]
    public async Task SizeCap_TakesTheCopyExtractedWhileItArchived_NotTheHotDay()
    {
        await ArchiveAsync(Rows, new string('x', 500));
        await _store.CompactAsync();
        var ceiling = _db.GetDatabaseSizeBytes() + 200_000;
        await _events.WriteBatchAsync(Enumerable.Range(0, Rows)
            .Select(_ => MakeEvent("2026-07-01T08:00:00.0000000Z", new string('y', 500))).ToList());
        var (store, _) = ArchiverTests.WatchedStore.Wrap(_store, onRead: day =>
        {
            if (day == HotDay)
            {
                ExtractAsync(Day).GetAwaiter().GetResult();
                throw new OutOfMemoryException("the day is too large");
            }
        });

        var result = await MakeArchiver(store, ceiling).RunSizeCapAsync(Now.AddDays(60), _db.GetDatabaseSizeBytes);

        Assert.Equal([HotDay], result.FailedDays!.Keys);
        Assert.Equal("archived 1, dropped 0, hot 1",
            $"archived {result.DaysArchived}, dropped {result.DaysDropped}, hot {Count("events")}");
    }

    /// <summary>Claiming a day is one request, which any viewer can repeat. It must not keep the ceiling from
    /// ever getting to the days it has to drop.</summary>
    [Fact]
    public async Task SizeCap_Ends_WhenADayIsClaimedAgainEveryRound()
    {
        await ArchiveAsync(Rows);
        var measured = 0;

        var result = await CapAt(1).RunSizeCapAsync(Now, () =>
        {
            Assert.True(++measured < 50, "the pass does not end");
            _store.TryBeginHydrationAsync(Day).GetAwaiter().GetResult();
            return _db.GetDatabaseSizeBytes();
        });

        Assert.Equal(1, result.DaysDropped);
        Assert.Equal(0, Count("events"));
    }

    /// <summary>A large day and a small one in the archive, and one event that is hot.</summary>
    private async Task ArchiveAsync(int rows, string text = "")
    {
        await _events.WriteBatchAsync(Enumerable.Range(0, rows)
            .Select(i => MakeEvent($"{Day}T{i % 24:D2}:00:00.0000000Z", $"archived {text}{i}"))
            .Append(MakeEvent($"{NextDay}T08:00:00.0000000Z", "archived too"))
            .Append(MakeEvent($"{HotDay}T08:00:00.0000000Z", "hot") with { TraceId = null })
            .ToList());
        Assert.Equal([Day, NextDay], (await _archiver.RunArchiveAsync(Now)).Select(segment => segment.Day));
    }

    private async Task ExtractAsync(string day, Action? onGap = null, CancellationToken cancellationToken = default)
    {
        Assert.True(await _store.TryBeginHydrationAsync(day));
        var archiver = onGap is null ? _archiver : MakeArchiver(new SqliteArchiveStore(_db, new GapClock(onGap)));
        await archiver.HydrateAsync(day, cancellationToken);
    }

    /// <summary>Queues the days and runs the worker until it has logged <paramref name="until"/>.</summary>
    private async Task<IReadOnlyList<(LogLevel Level, string Message)>> RunWorkerAsync(
        IArchiveStore store, string until, params string[] days)
    {
        using var provider = new CapturingLoggerProvider();
        using var loggers = LoggerFactory.Create(builder => builder.AddProvider(provider));
        // the reset at startup is for days a crash left behind, and these are claimed
        var queue = new HydrationQueue();
        using var worker = new HydrationWorker(
            queue, MakeArchiver(store), WithoutReset.Wrap(store), loggers.CreateLogger<HydrationWorker>());
        foreach (var day in days)
        {
            queue.Enqueue(day);
        }
        await worker.StartAsync(CancellationToken.None);

        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (true)
        {
            lock (provider.Messages)
            {
                if (provider.Messages.Any(message => message.Contains(until)))
                {
                    break;
                }
                Assert.True(DateTime.UtcNow < deadline,
                    $"\"{until}\" was not logged, but: {string.Join(" | ", provider.Messages)}");
            }
            await Task.Delay(20);
        }
        await worker.StopAsync(CancellationToken.None);
        return provider.Entries;
    }

    public class WithoutReset : System.Reflection.DispatchProxy
    {
        private IArchiveStore _inner = null!;

        public static IArchiveStore Wrap(IArchiveStore inner)
        {
            var store = Create<IArchiveStore, WithoutReset>();
            ((WithoutReset)(object)store)._inner = inner;
            return store;
        }

        protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args) =>
            targetMethod!.Name == nameof(IArchiveStore.ResetInterruptedHydrationsAsync)
                ? Task.FromResult<IReadOnlyList<string>>([])
                : targetMethod.Invoke(_inner, args);
    }

    private static Action Once(Action action)
    {
        var done = false;
        return () =>
        {
            if (!done)
            {
                done = true;
                action();
            }
        };
    }

    private Archiver MakeArchiver(IArchiveStore store, long ceiling = 0) => new(
        store, new SqliteSpanStore(_db),
        new SqliteSettingsStore(_db, new ArchiveSettings
        {
            CompressAfterDays = 30,
            HydrationKeepDays = 1,
            RetentionDays = 365,
            MaxDatabaseBytes = ceiling,
        }),
        Path.Combine(_root, "archive"));

    private Archiver CapAt(long ceiling) => MakeArchiver(_store, ceiling);

    private static byte[] WithoutTheLastLine(byte[] segment)
    {
        using var reader = new StreamReader(new BrotliStream(new MemoryStream(segment), CompressionMode.Decompress));
        var lines = reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var shorter = new MemoryStream();
        using (var writer = new StreamWriter(new BrotliStream(shorter, CompressionLevel.Fastest)))
        {
            writer.Write(string.Join('\n', lines[..^1]));
        }
        return shorter.ToArray();
    }

    private static Event MakeEvent(string timestamp, string message) =>
        new(0, timestamp, "Information", message, null, null, null, timestamp, TraceId);

    private static QuerySql Filter(string filter) => SqlTranslator.Translate(QueryParser.Parse(filter));

    /// <summary>A day, or a word the message has to contain.</summary>
    private async Task<int> SearchAsync(string what)
    {
        var query = what == Day
            ? new EventQuery(null, $"{Day}T00:00:00.0000000Z", $"{Day}T23:59:59.9999999Z", null, 5000)
            : new EventQuery(Filter($"'{what}'"), null, null, null, 5000);
        return (await _events.QueryAsync(query)).Events.Count;
    }

    private async Task<string> StateAsync() => $"{(await _store.FindAsync(Day))!.Status}, {CachedRows()}";

    private long CachedRows() => Count($"events_cache WHERE segment_day = '{Day}'");

    private long Count(string from, string what = "COUNT(*)")
    {
        using var connection = _db.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {what} FROM {from};";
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
        Directory.Delete(_root, recursive: true);
    }
}
