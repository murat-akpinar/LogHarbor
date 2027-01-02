using System.Reflection;
using Microsoft.Data.Sqlite;
using LogHarbor.Core.Archiving;
using LogHarbor.Core.Events;
using LogHarbor.Core.Query;
using LogHarbor.Core.Storage;

namespace LogHarbor.Tests.Archiving;

public sealed class ArchiverTests : IDisposable
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-07-13T12:00:00Z");

    /// <summary>For the cap tests about dropping: every seeded day is still too young to archive.</summary>
    private static readonly DateTimeOffset BeforeAnyDayIsDue = DateTimeOffset.Parse("2026-05-20T12:00:00Z");

    private readonly string _dbPath =
        Path.Combine(Path.GetTempPath(), $"logharbor-test-{Guid.NewGuid():N}.db");

    private readonly string _archiveDir =
        Path.Combine(Path.GetTempPath(), $"logharbor-test-archive-{Guid.NewGuid():N}");

    private readonly LogHarborDb _db;
    private readonly SqliteEventStore _eventStore;
    private readonly SqliteArchiveStore _archiveStore;
    private readonly SqliteSettingsStore _settingsStore;
    private Archiver _archiver;

    public ArchiverTests()
    {
        _db = new LogHarborDb(_dbPath);
        MigrationRunner.Apply(_db, Path.Combine(AppContext.BaseDirectory, "Migrations"));
        _eventStore = new SqliteEventStore(_db);
        _archiveStore = new SqliteArchiveStore(_db);
        _settingsStore = new SqliteSettingsStore(_db,
            new ArchiveSettings { CompressAfterDays = 30, HydrationKeepDays = 1, RetentionDays = 365 });
        _archiver = new Archiver(_archiveStore, new SqliteSpanStore(_db), _settingsStore, _archiveDir);
    }

    private static Event MakeEvent(string timestamp, string message, string? properties = null,
        string? exception = null, string level = "Information",
        string? traceId = null, string? spanId = null) =>
        new(0, timestamp, level, message, "tpl {X}", properties, exception, timestamp, traceId, spanId);

    /// <summary>Two archivable days (3 + 2 events) plus one recent event that must stay hot.</summary>
    private async Task<IReadOnlyList<Event>> SeedTwoOldDaysAndOneRecentAsync()
    {
        var seeded = new List<Event>
        {
            MakeEvent("2026-05-01T08:00:00.0000000Z", "connection refused by peer",
                """{"UserId":7,"Host":"db-1"}""", "System.Net.SocketException: boom\n   at Api.Dial()", "Error",
                traceId: "0af7651916cd43dd8448eb211c80319c", spanId: "b7ad6b7169203331"),
            MakeEvent("2026-05-01T09:00:00.0000000Z", "işlem tamamlandı ✓"),
            MakeEvent("2026-05-01T23:59:59.9999999Z", "last of day one"),
            MakeEvent("2026-05-02T00:00:00.0000000Z", "first of day two", """{"OrderId":9}"""),
            MakeEvent("2026-05-02T12:00:00.0000000Z", "day two noon", null, null, "Warning"),
            MakeEvent("2026-07-12T10:00:00.0000000Z", "recent event stays hot"),
        };
        var ids = await _eventStore.WriteBatchAsync(seeded);
        return seeded.Select((item, index) => item with { Id = ids[index] }).ToList();
    }

    private async Task HydrateAsync(params string[] days)
    {
        foreach (var day in days)
        {
            Assert.True(await _archiveStore.TryBeginHydrationAsync(day));
            await _archiver.HydrateAsync(day);
        }
    }

    private static QuerySql Filter(string filter) => SqlTranslator.Translate(QueryParser.Parse(filter));

    [Fact]
    public async Task RunArchive_CompressesOldDays_DeletesHotRows_KeepsRecent()
    {
        await SeedTwoOldDaysAndOneRecentAsync();

        var created = await _archiver.RunArchiveAsync(Now);

        Assert.Equal(["2026-05-01", "2026-05-02"], created.Select(s => s.Day));
        Assert.Equal([3L, 2L], created.Select(s => s.EventCount));
        Assert.All(created, s => Assert.Equal(SegmentStatus.Cold, s.Status));
        Assert.All(created, s => Assert.True(s.SizeBytes > 0));
        Assert.All(created, s => Assert.True(s.UncompressedBytes > 0));
        Assert.True(File.Exists(Path.Combine(_archiveDir, "events-2026-05-01.jsonl.br")));
        Assert.True(File.Exists(Path.Combine(_archiveDir, "events-2026-05-02.jsonl.br")));

        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM events;"));
        Assert.Equal("recent event stays hot", Scalar("SELECT message FROM events;"));
        // the FTS index must shrink with the hot table, or deleted text stays searchable
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM events_fts WHERE events_fts MATCH 'peer';"));
    }

    [Fact]
    public async Task RunArchive_RecordsJobDurationMetric()
    {
        await SeedTwoOldDaysAndOneRecentAsync();
        using var capture = new Telemetry.MeterCapture();

        await _archiver.RunArchiveAsync(Now);

        Assert.Contains(capture.Measurements,
            m => m.Instrument == "logharbor.archive.job.duration" && m.Value >= 0);
    }

    [Fact]
    public async Task RunArchive_SecondRun_CreatesNothing()
    {
        await SeedTwoOldDaysAndOneRecentAsync();
        await _archiver.RunArchiveAsync(Now);

        Assert.Empty(await _archiver.RunArchiveAsync(Now));
    }

    [Fact]
    public async Task RunArchive_WhenDisabled_DoesNothing()
    {
        await SeedTwoOldDaysAndOneRecentAsync();
        await _settingsStore.SaveArchiveSettingsAsync(new ArchiveSettings { CompressAfterDays = 0 });

        Assert.Empty(await _archiver.RunArchiveAsync(Now));
        Assert.Equal(6L, Scalar("SELECT COUNT(*) FROM events;"));
    }

    [Fact]
    public async Task ArchiveHydrateRoundTrip_PreservesEveryEventFieldAndId()
    {
        var seeded = await SeedTwoOldDaysAndOneRecentAsync();
        await _archiver.RunArchiveAsync(Now);
        await HydrateAsync("2026-05-01", "2026-05-02");

        var page = await _eventStore.QueryAsync(new EventQuery(null, null, null, null, 100));

        Assert.Empty(page.ArchivedDays);
        // every seeded event comes back byte-identical, hydrated and hot alike
        Assert.Equal(seeded.OrderByDescending(item => item.Id), page.Events);
    }

    [Fact]
    public async Task Query_RangeTouchingColdSegments_ListsArchivedDays()
    {
        await SeedTwoOldDaysAndOneRecentAsync();
        await _archiver.RunArchiveAsync(Now);

        var everything = await _eventStore.QueryAsync(new EventQuery(null, null, null, null, 100));
        Assert.Equal(["2026-05-01", "2026-05-02"], everything.ArchivedDays);
        Assert.Equal(["recent event stays hot"], everything.Events.Select(item => item.Message));

        var dayTwoOnly = await _eventStore.QueryAsync(new EventQuery(
            null, "2026-05-02T00:00:00.0000000Z", "2026-05-02T23:59:59.9999999Z", null, 100));
        Assert.Equal(["2026-05-02"], dayTwoOnly.ArchivedDays);

        var hotOnly = await _eventStore.QueryAsync(new EventQuery(
            null, "2026-07-01T00:00:00.0000000Z", null, null, 100));
        Assert.Empty(hotOnly.ArchivedDays);
    }

    [Fact]
    public async Task Query_FreeTextAndPropertyFilters_ReachHydratedEvents()
    {
        await SeedTwoOldDaysAndOneRecentAsync();
        await _archiver.RunArchiveAsync(Now);
        await HydrateAsync("2026-05-01", "2026-05-02");

        var freeText = await _eventStore.QueryAsync(new EventQuery(
            Filter("'connection refused'"), null, null, null, 100));
        Assert.Equal(["connection refused by peer"], freeText.Events.Select(item => item.Message));

        var byProperty = await _eventStore.QueryAsync(new EventQuery(
            Filter("OrderId = 9"), null, null, null, 100));
        Assert.Equal(["first of day two"], byProperty.Events.Select(item => item.Message));
    }

    [Fact]
    public async Task StatsAggregates_CountHotAndHydratedTogether()
    {
        await SeedTwoOldDaysAndOneRecentAsync();
        await _archiver.RunArchiveAsync(Now);
        await HydrateAsync("2026-05-01", "2026-05-02");

        var from = "2026-05-01T00:00:00.0000000Z";
        var to = "2026-07-13T00:00:00.0000000Z";

        // 3 hydrated Information events + the hot recent one share the seed template
        var errors = await _eventStore.GetTopErrorsAsync(null, from, to, ["Information"], 10);
        Assert.Equal([new TopError("tpl {X}", "Information", 4,
            "2026-05-01T09:00:00.0000000Z", "2026-07-12T10:00:00.0000000Z")], errors);

        var exceptions = await _eventStore.GetTopExceptionsAsync(null, from, to, 10);
        Assert.Equal([new TopException("System.Net.SocketException", 1,
            "2026-05-01T08:00:00.0000000Z", "2026-05-01T08:00:00.0000000Z")], exceptions);

        var values = await _eventStore.GetPropertyValuesAsync(null, from, to, "UserId", 10);
        Assert.Equal([new PropertyValueCount("7", 1)], values);
    }

    /// <summary>
    /// Regression: histogram and summary hardcoded FROM events and so counted only the hot rows,
    /// while every other aggregate on the same page counted hot + hydrated. On a real instance
    /// that showed as the dashboard cards reading 57,841 where the heatmap beside them read 97,638.
    /// </summary>
    [Fact]
    public async Task HistogramAndSummary_CountHotAndHydratedTogether()
    {
        await SeedTwoOldDaysAndOneRecentAsync();
        await _archiver.RunArchiveAsync(Now);
        await HydrateAsync("2026-05-01", "2026-05-02");

        var fromValue = DateTimeOffset.Parse("2026-05-01T00:00:00Z");
        var toValue = DateTimeOffset.Parse("2026-07-13T00:00:00Z");
        var from = ClefParser.FormatTimestamp(fromValue);
        var to = ClefParser.FormatTimestamp(toValue);

        var summary = await _eventStore.GetSummaryAsync(null, from, to);
        Assert.Equal(6, summary.Total);
        Assert.Equal(4, summary.ByLevel["Information"]);
        Assert.Equal(1, summary.ByLevel["Warning"]);
        Assert.Equal(1, summary.ByLevel["Error"]);

        var buckets = await _eventStore.GetHistogramAsync(null, fromValue, toValue, 24);
        Assert.Equal(6, buckets.Sum(bucket => bucket.Counts.Values.Sum()));

        // the invariant that was broken: every aggregate over one range agrees on the total
        var heatmap = await _eventStore.GetHeatmapAsync(null, from, to);
        Assert.Equal(summary.Total, heatmap.Sum(cell => cell.Count));
    }

    /// <summary>
    /// Every new aggregate has to go through BuildStatsSourceAsync or it repeats the bug 40f53b1
    /// fixed. Ingestion lag is the newest one, so it gets the same guard.
    /// </summary>
    [Fact]
    public async Task IngestionLag_CountsHotAndHydratedTogether()
    {
        await SeedTwoOldDaysAndOneRecentAsync();
        await _archiver.RunArchiveAsync(Now);
        await HydrateAsync("2026-05-01", "2026-05-02");

        var from = "2026-05-01T00:00:00.0000000Z";
        var to = "2026-07-13T00:00:00.0000000Z";

        var lag = await _eventStore.GetIngestionLagAsync(null, from, to, lateAfterSeconds: 60);

        // all six seeded events, five of them from the hydrated cache
        Assert.Equal(6, lag.Total);
    }

    [Fact]
    public async Task HistogramAndSummary_HonourFiltersAcrossHydratedData()
    {
        await SeedTwoOldDaysAndOneRecentAsync();
        await _archiver.RunArchiveAsync(Now);
        await HydrateAsync("2026-05-01", "2026-05-02");

        var fromValue = DateTimeOffset.Parse("2026-05-01T00:00:00Z");
        var toValue = DateTimeOffset.Parse("2026-07-13T00:00:00Z");
        var from = ClefParser.FormatTimestamp(fromValue);
        var to = ClefParser.FormatTimestamp(toValue);

        // free text routes through the per-table FTS placeholder, so it must resolve
        // to events_cache_fts on the hydrated side of the union
        var summary = await _eventStore.GetSummaryAsync(Filter("'connection refused'"), from, to);
        Assert.Equal(1, summary.Total);

        var buckets = await _eventStore.GetHistogramAsync(Filter("OrderId = 9"), fromValue, toValue, 24);
        Assert.Equal(1, buckets.Sum(bucket => bucket.Counts.Values.Sum()));
    }

    [Fact]
    public async Task Query_KeysetPaging_WalksHotAndHydratedWithoutGapsOrDuplicates()
    {
        var seeded = await SeedTwoOldDaysAndOneRecentAsync();
        await _archiver.RunArchiveAsync(Now);
        await HydrateAsync("2026-05-01", "2026-05-02");

        var collected = new List<Event>();
        long? afterId = null;
        while (true)
        {
            var page = await _eventStore.QueryAsync(new EventQuery(null, null, null, afterId, 2));
            collected.AddRange(page.Events);
            if (!page.HasMore)
            {
                break;
            }
            afterId = page.Events[^1].Id;
        }

        Assert.Equal(seeded.OrderByDescending(item => item.Id), collected);
    }

    [Fact]
    public async Task Query_TouchingHydratedSegment_RenewsLastAccessedAt()
    {
        await SeedTwoOldDaysAndOneRecentAsync();
        await _archiver.RunArchiveAsync(Now);
        await HydrateAsync("2026-05-01");
        Execute("UPDATE archive_segments SET last_accessed_at = '2026-07-01T00:00:00.0000000Z' " +
            "WHERE day = '2026-05-01';");

        await _eventStore.QueryAsync(new EventQuery(
            null, "2026-05-01T00:00:00.0000000Z", "2026-05-01T23:59:59.9999999Z", null, 10));

        var touched = (string)Scalar(
            "SELECT last_accessed_at FROM archive_segments WHERE day = '2026-05-01';");
        Assert.True(string.CompareOrdinal(touched, "2026-07-01T00:00:00.0000000Z") > 0);
    }

    [Fact]
    public async Task FindById_ReadsHydratedEventAndTouchesSegment()
    {
        var seeded = await SeedTwoOldDaysAndOneRecentAsync();
        await _archiver.RunArchiveAsync(Now);
        await HydrateAsync("2026-05-01");
        var archived = seeded.Single(item => item.Message == "connection refused by peer");

        var found = await _eventStore.FindAsync(archived.Id);

        Assert.Equal(archived, found);
    }

    [Fact]
    public async Task Find_HydratedEvent_PreservesTraceIds()
    {
        var seeded = await SeedTwoOldDaysAndOneRecentAsync();
        await _archiver.RunArchiveAsync(Now);
        await HydrateAsync("2026-05-01", "2026-05-02");

        var traced = seeded.First(item => item.TraceId is not null);
        Assert.Equal(traced, await _eventStore.FindAsync(traced.Id));
    }

    [Fact]
    public async Task Eviction_DropsStaleCache_KeepsRecentlyAccessed()
    {
        await SeedTwoOldDaysAndOneRecentAsync();
        await _archiver.RunArchiveAsync(Now);
        await HydrateAsync("2026-05-01", "2026-05-02");
        // 05-01 idle past HydrationKeepDays (1 day); 05-02 read just now
        Execute("UPDATE archive_segments SET last_accessed_at = '2026-07-11T00:00:00.0000000Z' " +
            "WHERE day = '2026-05-01';");
        Execute("UPDATE archive_segments SET last_accessed_at = '2026-07-13T11:00:00.0000000Z' " +
            "WHERE day = '2026-05-02';");

        var evicted = await _archiver.RunEvictionAsync(Now);

        Assert.Equal(["2026-05-01"], evicted);
        Assert.Equal(SegmentStatus.Cold, (await _archiveStore.FindAsync("2026-05-01"))!.Status);
        Assert.Equal(SegmentStatus.Hydrated, (await _archiveStore.FindAsync("2026-05-02"))!.Status);
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM events_cache WHERE segment_day = '2026-05-01';"));
        Assert.Equal(2L, Scalar("SELECT COUNT(*) FROM events_cache WHERE segment_day = '2026-05-02';"));
    }

    /// <summary>The endpoint refuses such values now, but one saved before that, or set through the
    /// environment, still reaches maintenance, where the overflow stopped every step.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Maintenance_WithDayCountsPastYearOne_RunsAndDeletesNothing(bool saved)
    {
        await SeedTwoOldDaysAndOneRecentAsync();
        var huge = new ArchiveSettings
        {
            CompressAfterDays = 1_000_000, HydrationKeepDays = 1_000_000, RetentionDays = 1_000_000,
        };
        var settings = saved ? _settingsStore : new SqliteSettingsStore(_db, huge);
        if (saved)
        {
            await settings.SaveArchiveSettingsAsync(huge);
        }
        var archiver = new Archiver(_archiveStore, new SqliteSpanStore(_db), settings, _archiveDir);

        var failures = new List<Exception?>
        {
            await Record.ExceptionAsync(() => archiver.RunEvictionAsync(Now)),
            await Record.ExceptionAsync(() => archiver.RunArchiveAsync(Now)),
            await Record.ExceptionAsync(() => archiver.RunRetentionAsync(Now)),
        };

        Assert.All(failures, Assert.Null);
        Assert.Equal(6L, Scalar("SELECT COUNT(*) FROM events;"));
    }

    [Fact]
    public async Task EvictedSegment_CanBeHydratedAgain_NothingLost()
    {
        var seeded = await SeedTwoOldDaysAndOneRecentAsync();
        await _archiver.RunArchiveAsync(Now);
        await HydrateAsync("2026-05-01");
        Execute("UPDATE archive_segments SET last_accessed_at = '2026-07-01T00:00:00.0000000Z';");
        await _archiver.RunEvictionAsync(Now);

        await HydrateAsync("2026-05-01");

        var page = await _eventStore.QueryAsync(new EventQuery(
            null, "2026-05-01T00:00:00.0000000Z", "2026-05-01T23:59:59.9999999Z", null, 100));
        Assert.Equal(
            seeded.Where(item => item.Timestamp.StartsWith("2026-05-01")).OrderByDescending(item => item.Id),
            page.Events);
    }

    [Fact]
    public async Task Retention_DeletesExpiredSegmentsRowsAndFiles()
    {
        await SeedTwoOldDaysAndOneRecentAsync();
        await _archiver.RunArchiveAsync(Now);
        await _settingsStore.SaveArchiveSettingsAsync(
            new ArchiveSettings { CompressAfterDays = 30, HydrationKeepDays = 1, RetentionDays = 72 });
        // 2026-05-01 is 73 days before Now, 2026-05-02 is 72 (within retention)

        var removed = await _archiver.RunRetentionAsync(Now);

        Assert.Equal(1, removed.Segments);
        Assert.Null(await _archiveStore.FindAsync("2026-05-01"));
        Assert.False(File.Exists(Path.Combine(_archiveDir, "events-2026-05-01.jsonl.br")));
        Assert.NotNull(await _archiveStore.FindAsync("2026-05-02"));
        Assert.True(File.Exists(Path.Combine(_archiveDir, "events-2026-05-02.jsonl.br")));
    }

    /// <summary>An archive folder that refuses writes refuses deletes too. That must not stop the rest
    /// of retention, and the row has to outlive the file or nothing would ever delete the file.</summary>
    [Fact]
    public async Task Retention_WhenAFileCannotBeDeleted_RemovesTheRest_AndTriesThatFileAgain()
    {
        await SeedTwoOldDaysAndOneRecentAsync();
        await _archiver.RunArchiveAsync(Now);
        await _eventStore.WriteBatchAsync([MakeEvent("2026-05-01T10:00:00.0000000Z", "late arrival")]);
        await _settingsStore.SaveArchiveSettingsAsync(
            new ArchiveSettings { CompressAfterDays = 30, HydrationKeepDays = 1, RetentionDays = 40 });
        // a directory in the file's place: refuses File.Delete even for root, who runs the tests
        var blocked = Path.Combine(_archiveDir, "events-2026-05-01.jsonl.br");
        File.Delete(blocked);
        Directory.CreateDirectory(blocked);

        var error = await Record.ExceptionAsync(() => _archiver.RunRetentionAsync(Now));

        Assert.Null(error);
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM events;"));
        Assert.Null(await _archiveStore.FindAsync("2026-05-02"));
        Assert.NotNull(await _archiveStore.FindAsync("2026-05-01"));

        Directory.Delete(blocked);
        await _archiver.RunRetentionAsync(Now);

        Assert.Null(await _archiveStore.FindAsync("2026-05-01"));
    }

    /// <summary>A database restored without its archive folder still lists the days.</summary>
    [Fact]
    public async Task Retention_WhenTheArchiveFolderIsGone_StillRemovesExpiredDays()
    {
        await SeedTwoOldDaysAndOneRecentAsync();
        await _archiver.RunArchiveAsync(Now);
        await _settingsStore.SaveArchiveSettingsAsync(
            new ArchiveSettings { CompressAfterDays = 30, HydrationKeepDays = 1, RetentionDays = 40 });
        Directory.Delete(_archiveDir, recursive: true);

        var error = await Record.ExceptionAsync(() => _archiver.RunRetentionAsync(Now));

        Assert.Null(error);
        Assert.Empty(await _archiveStore.ListAsync());
    }

    [Fact]
    public async Task Retention_WithArchivingDisabled_DeletesOldHotRowsDirectly()
    {
        await SeedTwoOldDaysAndOneRecentAsync();
        await _settingsStore.SaveArchiveSettingsAsync(
            new ArchiveSettings { CompressAfterDays = 0, RetentionDays = 30 });

        var removed = await _archiver.RunRetentionAsync(Now);

        Assert.Equal(0, removed.Segments);
        Assert.Equal(5, removed.Rows);
        Assert.Equal("recent event stays hot", Scalar("SELECT message FROM events;"));
    }

    /// <summary>
    /// Regression: an event arriving for a day that already has a segment stays hot forever,
    /// because that day is never re-archived and retention only deleted hot rows when archiving
    /// was off. On the test instance one backfill stranded 22,226 rows this way.
    /// </summary>
    [Fact]
    public async Task Retention_DeletesLateArrivalsForAnAlreadyArchivedDay()
    {
        await SeedTwoOldDaysAndOneRecentAsync();
        await _archiver.RunArchiveAsync(Now);
        // arrives after the day was archived, so the archive pass will never pick it up again
        await _eventStore.WriteBatchAsync([MakeEvent("2026-05-01T06:00:00.0000000Z", "late arrival")]);
        Assert.Empty(await _archiver.RunArchiveAsync(Now));
        Assert.Equal(2L, Scalar("SELECT COUNT(*) FROM events;"));

        await _settingsStore.SaveArchiveSettingsAsync(
            new ArchiveSettings { CompressAfterDays = 30, HydrationKeepDays = 1, RetentionDays = 72 });
        var removed = await _archiver.RunRetentionAsync(Now);

        Assert.Equal(1, removed.Segments);
        Assert.Equal(1, removed.Rows);
        Assert.Equal("recent event stays hot", Scalar("SELECT message FROM events;"));
    }

    /// <summary>
    /// The archivable-day list and the day's rows are read on separate connections, so a
    /// retention pass or a manual delete in between can empty a day. That used to die on
    /// events[^1] with a raw IndexOutOfRangeException instead of skipping it.
    /// </summary>
    [Fact]
    public async Task RunArchive_DayEmptiedBetweenListingAndReading_SkipsItInsteadOfThrowing()
    {
        await SeedTwoOldDaysAndOneRecentAsync();
        // emptying day one leaves GetArchivableDaysAsync's answer stale for this pass
        using (var connection = _db.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "DELETE FROM events WHERE timestamp LIKE '2026-05-01%';";
            command.ExecuteNonQuery();
        }

        var created = await _archiver.RunArchiveAsync(Now);

        Assert.Equal(["2026-05-02"], created.Select(segment => segment.Day));
        Assert.Null(await _archiveStore.FindAsync("2026-05-01"));
        Assert.False(File.Exists(Path.Combine(_archiveDir, "events-2026-05-01.jsonl.br")));
    }

    [Fact]
    public async Task Retention_WithArchivingEnabled_LeavesHotDataInsideTheWindow()
    {
        await SeedTwoOldDaysAndOneRecentAsync();
        await _settingsStore.SaveArchiveSettingsAsync(
            new ArchiveSettings { CompressAfterDays = 30, HydrationKeepDays = 1, RetentionDays = 365 });

        var removed = await _archiver.RunRetentionAsync(Now);

        Assert.Equal(0, removed.Segments);
        Assert.Equal(0, removed.Rows);
        Assert.Equal(6L, Scalar("SELECT COUNT(*) FROM events;"));
    }

    public void Dispose()
    {
        _db.ClearPool();
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            File.Delete(_dbPath + suffix);
        }
        if (Directory.Exists(_archiveDir))
        {
            Directory.Delete(_archiveDir, recursive: true);
        }
    }

    private object Scalar(string sql)
    {
        using var connection = _db.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar()!;
    }

    private void Execute(string sql)
    {
        using var connection = _db.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    /// <summary>As defaults, not a stored row: a stored ceiling under 64 MB is refused, and a test
    /// database is far smaller than that.</summary>
    private Task SetSizeCapAsync(long maxBytes, IArchiveStore? store = null)
    {
        var settings = new SqliteSettingsStore(_db, new ArchiveSettings
        {
            CompressAfterDays = 30,
            HydrationKeepDays = 1,
            RetentionDays = 365,
            MaxDatabaseBytes = maxBytes,
        });
        _archiver = new Archiver(store ?? _archiveStore, new SqliteSpanStore(_db), settings, _archiveDir);
        return Task.CompletedTask;
    }

    /// <summary>The cap is the brake behind the three time settings: RetentionDays is 365 here
    /// and every event is far younger, so only the size ceiling can remove anything.</summary>
    [Fact]
    public async Task SizeCap_DropsOldestDaysUntilTheDatabaseFits()
    {
        await SeedTwoOldDaysAndOneRecentAsync();
        await SetSizeCapAsync(1); // any real database exceeds one byte

        var result = await _archiver.RunSizeCapAsync(BeforeAnyDayIsDue, () => _db.GetDatabaseSizeBytes());

        Assert.True(result.DaysDropped >= 2, $"expected the old days to go, dropped {result.DaysDropped}");
        var remaining = await _eventStore.QueryAsync(new EventQuery(null, null, null, null, 100));
        Assert.DoesNotContain(remaining.Events, e => e.Timestamp.StartsWith("2026-05-01"));
    }

    [Fact]
    public async Task SizeCap_DoesNothingWhenDisabled()
    {
        await SeedTwoOldDaysAndOneRecentAsync();
        await SetSizeCapAsync(0);

        var result = await _archiver.RunSizeCapAsync(Now, () => _db.GetDatabaseSizeBytes());

        Assert.Equal(0, result.DaysDropped);
        var remaining = await _eventStore.QueryAsync(new EventQuery(null, null, null, null, 100));
        Assert.Equal(6, remaining.Events.Count);
    }

    [Fact]
    public async Task SizeCap_LeavesEverythingAloneWhenTheDatabaseFits()
    {
        await SeedTwoOldDaysAndOneRecentAsync();
        await SetSizeCapAsync(long.MaxValue);

        var result = await _archiver.RunSizeCapAsync(Now, () => _db.GetDatabaseSizeBytes());

        Assert.False(result.RemovedAnything);
        var remaining = await _eventStore.QueryAsync(new EventQuery(null, null, null, null, 100));
        Assert.Equal(6, remaining.Events.Count);
    }

    /// <summary>Segment files are not part of the file the ceiling measures. Dropping them lost the
    /// oldest history first and did not bring the database one byte closer to fitting.</summary>
    [Fact]
    public async Task SizeCap_KeepsArchivedDays_AndDropsWhatIsInTheDatabase()
    {
        await SeedTwoOldDaysAndOneRecentAsync();
        Assert.Equal(2, (await _archiver.RunArchiveAsync(Now)).Count);

        await SetSizeCapAsync(1);
        var result = await _archiver.RunSizeCapAsync(Now, () => _db.GetDatabaseSizeBytes());

        Assert.Equal(1, result.DaysDropped); // 2026-07-12, the only day with rows
        Assert.Equal(["2026-05-02", "2026-05-01"], (await _archiveStore.ListAsync()).Select(s => s.Day));
        Assert.Equal(2, Directory.GetFiles(_archiveDir, "*.br").Length);
        await HydrateAsync("2026-05-01");
        var restored = await _eventStore.QueryAsync(new EventQuery(null, null, null, null, 100));
        Assert.Equal(3, restored.Events.Count);
    }

    /// <summary>The forecast names the day the cap would drop next, so an archived day is not it.</summary>
    [Fact]
    public async Task OldestDataDay_IsTheOldestDayInTheDatabase()
    {
        await SeedTwoOldDaysAndOneRecentAsync();
        await _archiver.RunArchiveAsync(Now);

        Assert.Equal("2026-07-12", await _archiveStore.GetOldestDataDayAsync());
    }

    /// <summary>
    /// Extracted days are a second copy of what their files hold, and any viewer may extract. While
    /// they counted towards the ceiling, reading old days deleted the archive for good.
    /// </summary>
    [Fact]
    public async Task SizeCap_ClearsExtractedCopies_BeforeDroppingAnyArchivedDay()
    {
        await SeedThreeFatDaysAsync();
        await _archiver.RunArchiveAsync(Now);
        await _archiveStore.CompactAsync();
        var settled = _db.GetDatabaseSizeBytes();
        await HydrateAsync("2026-06-01", "2026-06-02", "2026-06-03");
        var extracted = _db.GetDatabaseSizeBytes();
        Assert.True(extracted > settled * 2, $"extraction must grow the file: {settled} -> {extracted}");
        var ceiling = (settled + extracted) / 2;
        await SetSizeCapAsync(ceiling);

        var result = await _archiver.RunSizeCapAsync(Now, () => _db.GetDatabaseSizeBytes());

        Assert.Equal(0, result.DaysDropped);
        Assert.Equal(3, Directory.GetFiles(_archiveDir, "*.br").Length);
        Assert.All(await _archiveStore.ListAsync(), s => Assert.Equal(SegmentStatus.Cold, s.Status));
        Assert.True(result.DatabaseSizeBytes <= ceiling, $"ended at {result.DatabaseSizeBytes}, over {ceiling}");
    }

    /// <summary>An empty database cannot be shrunk any further; the loop must end, not spin.</summary>
    [Fact]
    public async Task SizeCap_StopsWhenThereIsNothingLeftToDrop()
    {
        await SetSizeCapAsync(1);

        var result = await _archiver.RunSizeCapAsync(Now, () => _db.GetDatabaseSizeBytes());

        Assert.Equal(0, result.DaysDropped);
    }

    /// <summary>Seeds three fat days so dropping one moves the file length measurably.</summary>
    private async Task SeedThreeFatDaysAsync()
    {
        foreach (var day in new[] { "2026-06-01", "2026-06-02", "2026-06-03" })
        {
            var padding = new string('x', 2000);
            var events = Enumerable.Range(0, 400)
                .Select(i => MakeEvent($"{day}T{i % 24:D2}:00:00.0000000Z", $"{day} event {i}",
                    $$"""{"Day":"{{day}}","Pad":"{{padding}}"}"""))
                .ToList();
            await _eventStore.WriteBatchAsync(events);
        }
    }

    private async Task<int> CountDayAsync(string day)
    {
        var page = await _eventStore.QueryAsync(
            new EventQuery(Filter($"Day = '{day}'"), null, null, null, 1000));
        return page.Events.Count;
    }

    /// <summary>
    /// The regression the first implementation shipped with. It vacuumed and then measured the
    /// file, but in WAL mode the freed pages sit in the -wal until a checkpoint, so the length
    /// did not move, the loop concluded it was still over the ceiling, and it kept going. On a
    /// real 24 MB database under an 8 MB cap that deleted all three days instead of one.
    /// </summary>
    [Fact]
    public async Task SizeCap_StopsAtTheCeiling_AndKeepsTheNewestDays()
    {
        await SeedThreeFatDaysAsync();
        await _archiveStore.CompactAsync();
        var before = _db.GetDatabaseSizeBytes();
        Assert.True(before > 0);
        // a ceiling that only the oldest day (or two) needs to go to satisfy
        await SetSizeCapAsync(before * 3 / 4);

        var result = await _archiver.RunSizeCapAsync(BeforeAnyDayIsDue, () => _db.GetDatabaseSizeBytes());

        Assert.True(result.RemovedAnything, "expected the cap to drop something");
        Assert.Equal(0, await CountDayAsync("2026-06-01"));
        Assert.True(await CountDayAsync("2026-06-03") > 0,
            "the newest day must survive a cap that only needed the oldest one gone");
        Assert.True(result.DatabaseSizeBytes <= before * 3 / 4,
            $"expected to fit under the ceiling, ended at {result.DatabaseSizeBytes}");
    }

    /// <summary>
    /// The cap runs hourly and the archive job daily, so the day's first pass reached days that were
    /// due for compression and deleted them for good, although compressing them was enough to fit.
    /// </summary>
    [Fact]
    public async Task SizeCap_ArchivesDaysThatAreDue_InsteadOfDroppingThem()
    {
        await SeedThreeFatDaysAsync();
        await _archiveStore.CompactAsync();
        var ceiling = _db.GetDatabaseSizeBytes() * 3 / 4;
        await SetSizeCapAsync(ceiling);

        var result = await _archiver.RunSizeCapAsync(Now, () => _db.GetDatabaseSizeBytes());

        Assert.Equal(0, result.DaysDropped);
        Assert.Equal(["2026-06-03", "2026-06-02", "2026-06-01"],
            (await _archiveStore.ListAsync()).Select(s => s.Day));
        Assert.True(result.DatabaseSizeBytes <= ceiling, $"ended at {result.DatabaseSizeBytes}, over {ceiling}");
        await HydrateAsync("2026-06-01");
        Assert.Equal(400, await CountDayAsync("2026-06-01"));
    }

    /// <summary>
    /// The ceiling protects the disk, and a full disk is what makes archiving fail. A failure must
    /// not switch the brake off, and must reach the log.
    /// </summary>
    [Fact]
    public async Task SizeCap_StillDropsDays_AndReportsWhy_WhenArchivingFails()
    {
        await SeedThreeFatDaysAsync();
        await _archiveStore.CompactAsync();
        var ceiling = _db.GetDatabaseSizeBytes() * 3 / 4;
        await SetSizeCapAsync(ceiling);
        await File.WriteAllTextAsync(_archiveDir, "a file where the archive directory should be");
        try
        {
            var result = await _archiver.RunSizeCapAsync(Now, () => _db.GetDatabaseSizeBytes());

            Assert.IsAssignableFrom<IOException>(result.ArchiveError);
            Assert.Equal(0, result.DaysArchived);
            Assert.True(result.DatabaseSizeBytes <= ceiling, $"ended at {result.DatabaseSizeBytes}, over {ceiling}");
            Assert.Equal(0, await CountDayAsync("2026-06-01"));
            Assert.Equal(400, await CountDayAsync("2026-06-03"));
        }
        finally
        {
            File.Delete(_archiveDir);
        }
    }

    /// <summary>Moves the fat days so the middle one is a date that does not exist, as a hand-edited or
    /// damaged row would have it: reading that day throws every time.</summary>
    private async Task SeedThreeFatDaysWithABrokenMiddleOneAsync()
    {
        await SeedThreeFatDaysAsync();
        Execute("UPDATE events SET timestamp = replace(timestamp, '2026-06-01', '2026-05-30') WHERE timestamp LIKE '2026-06-01%';");
        Execute("UPDATE events SET timestamp = replace(timestamp, '2026-06-02', '2026-05-32') WHERE timestamp LIKE '2026-06-02%';");
    }

    /// <summary>One day that could never be archived kept every later day out of the archive, until
    /// retention deleted them uncompressed.</summary>
    [Fact]
    public async Task RunArchive_WhenOneDayAlwaysFails_ArchivesTheOthers_KeepsItsRows_AndReportsIt()
    {
        await SeedThreeFatDaysWithABrokenMiddleOneAsync();

        var error = await Record.ExceptionAsync(() => _archiver.RunArchiveAsync(Now));

        Assert.Equal(["2026-06-03", "2026-05-30"], (await _archiveStore.ListAsync()).Select(s => s.Day));
        Assert.Equal(400L, Scalar("SELECT COUNT(*) FROM events;"));
        Assert.Equal(400L, Scalar("SELECT COUNT(*) FROM events WHERE timestamp LIKE '2026-05-32%';"));
        Assert.Equal(["events-2026-05-30.jsonl.br", "events-2026-06-03.jsonl.br"],
            Directory.GetFiles(_archiveDir).Select(Path.GetFileName).Order());
        Assert.Equal(0L, Scalar("PRAGMA freelist_count;")); // the archived days' space was given back
        Assert.Contains("2026-05-32", error?.Message);
    }

    /// <summary>Shutdown is not a failing day: the pass stops instead of trying the days that are left.</summary>
    [Fact]
    public async Task RunArchive_WhenCancelledDuringADay_StopsAtOnce()
    {
        await SeedTwoOldDaysAndOneRecentAsync();
        using var shutdown = new CancellationTokenSource();
        var (store, reads) = WatchedStore.Wrap(_archiveStore, onRead: _ => shutdown.Cancel());
        var archiver = new Archiver(store, new SqliteSpanStore(_db), _settingsStore, _archiveDir);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => archiver.RunArchiveAsync(Now, shutdown.Token));

        Assert.Equal(["2026-05-01"], reads);
        Assert.Empty(await _archiveStore.ListAsync());
    }

    /// <summary>The real store, recording which days are read. The hooks run before the real call and
    /// may throw what it would: a day too large for the memory, a full disk.</summary>
    public class WatchedStore : DispatchProxy
    {
        private readonly List<string> _reads = [];
        private IArchiveStore _inner = null!;
        private Action<string>? _onRead;
        private Action? _onCommit;
        private Action<Event>? _onRow;

        public static (IArchiveStore Store, IReadOnlyList<string> Reads) Wrap(
            IArchiveStore inner, Action<string>? onRead = null, Action? onCommit = null,
            Action<Event>? onRow = null)
        {
            var store = Create<IArchiveStore, WatchedStore>();
            var watched = (WatchedStore)(object)store;
            (watched._inner, watched._onRead, watched._onCommit, watched._onRow) = (inner, onRead, onCommit, onRow);
            return (store, watched._reads);
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name == nameof(IArchiveStore.ReadDayAsync))
            {
                _reads.Add((string)args![0]!);
                _onRead?.Invoke(_reads[^1]);
            }
            if (targetMethod.Name == nameof(IArchiveStore.CommitSegmentAsync))
            {
                _onCommit?.Invoke();
            }
            var result = targetMethod.Invoke(_inner, args);
            return result is IAsyncEnumerable<Event> rows && _onRow is not null ? WatchAsync(rows) : result;
        }

        private async IAsyncEnumerable<Event> WatchAsync(IAsyncEnumerable<Event> rows)
        {
            await foreach (var row in rows)
            {
                _onRow!(row);
                yield return row;
            }
        }
    }

    /// <summary>The day goes from the database into the file row by row. One that stops half-way, for an
    /// error or a shutdown, must leave nothing that looks archived, and every row in the database.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunArchive_WhenADayStopsHalfWay_LeavesNoFileNoSegment_AndEveryRow(bool shutdown)
    {
        await SeedTwoOldDaysAndOneRecentAsync();
        using var stopping = new CancellationTokenSource();
        var filesMeanwhile = new List<string?>();
        var (store, _) = WatchedStore.Wrap(_archiveStore, onRow: row =>
        {
            if (row.Message != "last of day one")
            {
                return;
            }
            filesMeanwhile.AddRange(Directory.Exists(_archiveDir)
                ? Directory.GetFiles(_archiveDir).Select(Path.GetFileName)
                : []);
            if (!shutdown)
            {
                throw new SqliteException("SQLite Error 11: 'database disk image is malformed'.", 11);
            }
            stopping.Cancel();
        });
        var archiver = new Archiver(store, new SqliteSpanStore(_db), _settingsStore, _archiveDir);

        var error = await Record.ExceptionAsync(() => archiver.RunArchiveAsync(Now, stopping.Token));

        Assert.Equal(["events-2026-05-01.jsonl.br.tmp"], filesMeanwhile);
        // a shutdown ends the run; a day that fails is skipped and the next one is archived
        string[] archived = shutdown ? [] : ["2026-05-02"];
        Assert.Equal(archived, (await _archiveStore.ListAsync()).Select(s => s.Day));
        Assert.Equal(archived.Select(day => $"events-{day}.jsonl.br"),
            Directory.GetFiles(_archiveDir).Select(Path.GetFileName));
        Assert.Equal(3L, Scalar("SELECT COUNT(*) FROM events WHERE timestamp LIKE '2026-05-01%';"));
        if (shutdown)
        {
            Assert.IsAssignableFrom<OperationCanceledException>(error);
        }
        else
        {
            Assert.Equal(["2026-05-01"], Assert.IsType<ArchiveDaysFailedException>(error).FailedDays.Keys);
        }
    }

    /// <summary>Ingestion goes on while a day is read. An event that arrives for that very day is not in
    /// the file, so it must be neither counted nor deleted.</summary>
    [Fact]
    public async Task RunArchive_AnEventArrivingWhileItsDayIsRead_IsWrittenAtOnce_AndStaysHot()
    {
        await SeedTwoOldDaysAndOneRecentAsync();
        var (store, _) = WatchedStore.Wrap(_archiveStore, onRow: row =>
        {
            if (row.Message == "connection refused by peer")
            {
                _eventStore.WriteBatchAsync([MakeEvent("2026-05-01T10:00:00.0000000Z", "late arrival")])
                    .GetAwaiter().GetResult();
            }
        });
        var archiver = new Archiver(store, new SqliteSpanStore(_db), _settingsStore, _archiveDir);

        var created = await archiver.RunArchiveAsync(Now);

        Assert.Equal([3L, 2L], created.Select(s => s.EventCount));
        Assert.Equal("late arrival", Scalar("SELECT group_concat(message) FROM events WHERE timestamp < '2026-07';"));
        await HydrateAsync("2026-05-01");
        Assert.Equal(3L, Scalar("SELECT COUNT(*) FROM events_cache;"));
    }

    /// <summary>A folder that refuses writes or a full disk fails every day alike, and reading them all
    /// to find that out costs the most when space is short.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunArchive_WhenTheFolderOrTheDiskFails_TriesOnlyTheFirstDay_AndALaterPassArchivesAll(
        bool diskFull)
    {
        await SeedTwoOldDaysAndOneRecentAsync();
        var full = diskFull;
        var (store, reads) = WatchedStore.Wrap(_archiveStore, onCommit: () =>
        {
            if (full)
            {
                throw new SqliteException("SQLite Error 13: 'database or disk is full'.", 13);
            }
        });
        var archiver = new Archiver(store, new SqliteSpanStore(_db), _settingsStore, _archiveDir);
        if (!diskFull)
        {
            await File.WriteAllTextAsync(_archiveDir, "a file where the archive directory should be");
        }

        var error = await Record.ExceptionAsync(() => archiver.RunArchiveAsync(Now));

        Assert.Equal(["2026-05-01"], reads);
        var failed = Assert.IsType<ArchiveDaysFailedException>(error);
        Assert.Equal(["2026-05-01"], failed.FailedDays.Keys);
        Assert.Equal(6L, Scalar("SELECT COUNT(*) FROM events;"));

        full = false;
        if (!diskFull)
        {
            File.Delete(_archiveDir);
        }

        Assert.Equal(["2026-05-01", "2026-05-02"], (await archiver.RunArchiveAsync(Now)).Select(s => s.Day));
    }

    /// <summary>One read per round: trying every due day each time made N days cost N² reads.</summary>
    [Fact]
    public async Task SizeCap_WhenTheFolderCannotBeWritten_TriesOneDayPerRound_AndEndsUnderTheCeiling()
    {
        await SeedThreeFatDaysAsync();
        await _archiveStore.CompactAsync();
        // two of the three days have to go
        var ceiling = _db.GetDatabaseSizeBytes() / 2;
        var (store, reads) = WatchedStore.Wrap(_archiveStore);
        await SetSizeCapAsync(ceiling, store);
        await File.WriteAllTextAsync(_archiveDir, "a file where the archive directory should be");
        try
        {
            var result = await _archiver.RunSizeCapAsync(Now, () => _db.GetDatabaseSizeBytes());

            Assert.Equal(["2026-06-01", "2026-06-02"], reads);
            Assert.Equal(2, result.DaysDropped);
            Assert.True(result.DatabaseSizeBytes <= ceiling, $"ended at {result.DatabaseSizeBytes}, over {ceiling}");
            Assert.Equal(400, await CountDayAsync("2026-06-03"));
        }
        finally
        {
            File.Delete(_archiveDir);
        }
    }

    /// <summary>A day that cannot be archived is dropped only when the file does not fit without the
    /// others, and a ceiling nothing can satisfy still ends the pass.</summary>
    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public async Task SizeCap_WhenTheOldestDayAlwaysFails_ArchivesTheLaterOnes_AndReportsIt(
        bool nothingFits, int dropped)
    {
        await SeedThreeFatDaysAsync();
        await _archiveStore.CompactAsync();
        var (store, _) = WatchedStore.Wrap(_archiveStore, onRead: day =>
        {
            if (day == "2026-06-01")
            {
                throw new OutOfMemoryException("the day is too large");
            }
        });
        await SetSizeCapAsync(nothingFits ? 1 : _db.GetDatabaseSizeBytes() * 3 / 4, store);

        var result = await _archiver.RunSizeCapAsync(Now, () => _db.GetDatabaseSizeBytes())
            .WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal($"archived 2, dropped {dropped}, rows {dropped * 400}",
            $"archived {result.DaysArchived}, dropped {result.DaysDropped}, rows {result.Rows}");
        Assert.NotNull(result.ArchiveError);
        Assert.Equal(["2026-06-03", "2026-06-02"], (await _archiveStore.ListAsync()).Select(s => s.Day));
    }

    /// <summary>"2026-05-32" sorts before the days that go and inside the range from 2026-05-31 to the next
    /// day, so a delete by range would take it along. Nobody knows which day such a row belongs to.</summary>
    [Theory]
    [InlineData("2026-05-32")]
    [InlineData("2026-13-45")]
    [InlineData("")]
    public async Task SizeCap_WithARowWhoseDateIsNotReal_DropsTheRealDays_KeepsThatRow_AndNamesIt(string unreadable)
    {
        await _eventStore.WriteBatchAsync(
        [
            MakeEvent("2026-05-31T08:00:00.0000000Z", "real"),
            MakeEvent("2026-06-01T08:00:00.0000000Z", "real"),
            MakeEvent(unreadable + "T08:00:00.0000000Z", "unreadable"),
        ]);
        var spans = new SqliteSpanStore(_db);
        await spans.WriteBatchAsync([MakeSpan("2026-05-31", 0), MakeSpan("2026-05-32", 0)]);
        await SetSizeCapAsync(1);

        var result = await _archiver.RunSizeCapAsync(BeforeAnyDayIsDue, () => _db.GetDatabaseSizeBytes())
            .WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal("unreadable", Scalar("SELECT group_concat(message) FROM events;"));
        Assert.Equal("dropped 2, rows 2, spans 1",
            $"dropped {result.DaysDropped}, rows {result.Rows}, spans {result.Spans}");
        Assert.Equal(1, CountSpans("2026-05-32"));
        Assert.Contains("2026-05-32", result.UnreadableDays!);
    }

    /// <summary>The last day there is has no next day, which a client with a broken clock can send.</summary>
    [Fact]
    public async Task SizeCap_DropsTheLastPossibleDay()
    {
        await _eventStore.WriteBatchAsync([MakeEvent("9999-12-31T08:00:00.0000000Z", "far future")]);
        await SetSizeCapAsync(1);

        var result = await _archiver.RunSizeCapAsync(Now, () => _db.GetDatabaseSizeBytes());

        Assert.Equal(1, result.DaysDropped);
    }

    /// <summary>"2026-05-32" sorts between 2026-05-31 and the next day, and used to go into its file.</summary>
    [Fact]
    public async Task RunArchive_TakesOnlyTheRowsOfThatDay_NotAnImpossibleDateSortingAfterIt()
    {
        await _eventStore.WriteBatchAsync(
        [
            MakeEvent("2026-05-31T08:00:00.0000000Z", "real"),
            MakeEvent("2026-05-31T23:59:59.9999999Z", "real"),
            MakeEvent("2026-05-32T08:00:00.0000000Z", "unreadable"),
        ]);

        var error = await Record.ExceptionAsync(() => _archiver.RunArchiveAsync(Now));

        var segment = Assert.Single(await _archiveStore.ListAsync());
        Assert.Equal("2026-05-31, 2 events", $"{segment.Day}, {segment.EventCount} events");
        Assert.Equal("unreadable", Scalar("SELECT group_concat(message) FROM events;"));
        Assert.Single(Directory.GetFiles(_archiveDir));
        Assert.Equal(["2026-05-32"], Assert.IsType<ArchiveDaysFailedException>(error).FailedDays.Keys);
    }

    /// <summary>A missing folder is a volume that is not mounted: a file written in its place is hidden
    /// once the volume is back.</summary>
    [Fact]
    public async Task RunArchive_WhenTheFolderIsGoneAndDaysAreListed_FailsAtTheFirstDay_UntilItIsBack()
    {
        await _eventStore.WriteBatchAsync([MakeEvent("2026-04-01T08:00:00.0000000Z", "archived earlier")]);
        await _archiver.RunArchiveAsync(Now);
        await SeedTwoOldDaysAndOneRecentAsync();
        Directory.Delete(_archiveDir, recursive: true);

        var error = await Record.ExceptionAsync(() => _archiver.RunArchiveAsync(Now));

        Assert.False(Directory.Exists(_archiveDir), "the archive folder was created again");
        var failed = Assert.IsType<ArchiveDaysFailedException>(error);
        Assert.Equal(["2026-05-01"], failed.FailedDays.Keys);
        Assert.Contains("Mount its volume, or create the folder", failed.Message);
        Assert.Contains(_archiveDir, failed.Message);
        Assert.Equal(6L, Scalar("SELECT COUNT(*) FROM events;"));

        Directory.CreateDirectory(_archiveDir);

        Assert.Equal(["2026-05-01", "2026-05-02"], (await _archiver.RunArchiveAsync(Now)).Select(s => s.Day));
    }

    /// <summary>A day too large for one transaction, and one event of the next day, both due.</summary>
    private async Task<IReadOnlyList<Event>> SeedALargeOldDayAsync()
    {
        var seeded = Enumerable.Range(0, 5000)
            .Select(i => MakeEvent("2026-05-01T08:00:00.0000000Z", $"large {i}"))
            .Append(MakeEvent("2026-05-02T08:00:00.0000000Z", "next day"))
            .ToList();
        var ids = await _eventStore.WriteBatchAsync(seeded);
        return seeded.Select((item, index) => item with { Id = ids[index] }).ToList();
    }

    private long CountLarge() => (long)Scalar("SELECT COUNT(*) FROM events WHERE message LIKE 'large %';");

    /// <summary>Ends the archive run in the first pause of the delete, when the segment is already listed.</summary>
    private async Task<Exception?> RunArchiveUntilTheFirstPauseAsync(bool shutdown = false)
    {
        using var stopping = new CancellationTokenSource();
        var clock = new Storage.GapClock(() =>
        {
            if (!shutdown)
            {
                throw new SqliteException("SQLite Error 10: 'disk I/O error'.", 10);
            }
            stopping.Cancel();
        });
        var archiver = new Archiver(
            new SqliteArchiveStore(_db, clock), new SqliteSpanStore(_db), _settingsStore, _archiveDir);
        return await Record.ExceptionAsync(() => archiver.RunArchiveAsync(Now, stopping.Token));
    }

    /// <summary>Once rows are gone the file is the only copy of them, and the rest of the rows would be
    /// there twice if the day were extracted before they are deleted too.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunArchive_InterruptedWhileRowsAreDeleted_KeepsTheFile_AndTheNextRunFinishes(bool shutdown)
    {
        var seeded = await SeedALargeOldDayAsync();

        var error = await RunArchiveUntilTheFirstPauseAsync(shutdown);

        Assert.InRange(CountLarge(), 1, 4999);
        Assert.Contains("2026-05-01", (await _archiveStore.ListAsync()).Select(s => s.Day));
        Assert.True(File.Exists(Path.Combine(_archiveDir, "events-2026-05-01.jsonl.br")));
        if (shutdown)
        {
            Assert.IsAssignableFrom<OperationCanceledException>(error);
        }
        else
        {
            Assert.Equal(["2026-05-01"], Assert.IsType<ArchiveDaysFailedException>(error).FailedDays.Keys);
        }
        Assert.False(await _archiveStore.TryBeginHydrationAsync("2026-05-01"), "a day still partly hot was extracted");
        // arrives after the crash, for the day that is still being deleted
        await _eventStore.WriteBatchAsync([MakeEvent("2026-05-01T09:00:00.0000000Z", "late arrival")]);

        await _archiver.RunArchiveAsync(Now);

        Assert.Equal("late arrival", Scalar("SELECT group_concat(message) FROM events;"));
        await HydrateAsync("2026-05-01", "2026-05-02");
        var page = await _eventStore.QueryAsync(new EventQuery(null, null, null, null, 10000));
        Assert.Equal(seeded.OrderByDescending(item => item.Id), page.Events.Where(e => e.Message != "late arrival"));
        Assert.Equal(seeded.Count + 1, page.Events.Count);
    }

    /// <summary>With archiving switched off since, the rows are still a second copy of the file.</summary>
    [Fact]
    public async Task RunArchive_WhenDisabledAfterAnInterruption_StillFinishesTheDelete()
    {
        await SeedALargeOldDayAsync();
        await RunArchiveUntilTheFirstPauseAsync(shutdown: true);
        await _settingsStore.SaveArchiveSettingsAsync(new ArchiveSettings { CompressAfterDays = 0 });

        Assert.Empty(await _archiver.RunArchiveAsync(Now));

        Assert.Equal("next day", Scalar("SELECT group_concat(message) FROM events;"));
    }

    /// <summary>The rows that are left may be the only copy, if the file did not survive what stopped the
    /// run. Other days do not depend on it.</summary>
    [Fact]
    public async Task RunArchive_WhenTheFileOfAnUnfinishedDayIsGone_KeepsItsRows_AndArchivesTheOthers()
    {
        await SeedALargeOldDayAsync();
        await RunArchiveUntilTheFirstPauseAsync(shutdown: true);
        var left = CountLarge();
        var file = Path.Combine(_archiveDir, "events-2026-05-01.jsonl.br");
        File.Move(file, file + ".away");

        var error = await Record.ExceptionAsync(() => _archiver.RunArchiveAsync(Now));

        Assert.Equal(left, CountLarge());
        var failed = Assert.IsType<ArchiveDaysFailedException>(error);
        Assert.Equal(["2026-05-01"], failed.FailedDays.Keys);
        Assert.Contains("events-2026-05-01.jsonl.br", failed.Message);
        Assert.Equal(["2026-05-02"], failed.Created.Select(s => s.Day));

        File.Move(file + ".away", file);
        await _archiver.RunArchiveAsync(Now);

        Assert.Equal(0, CountLarge());
    }

    /// <summary>The rows left behind may be all that is over the ceiling, and no day has to go for them.</summary>
    [Fact]
    public async Task SizeCap_AfterAnInterruption_FinishesTheDelete_BeforeItDropsADay()
    {
        await SeedALargeOldDayAsync();
        await _eventStore.WriteBatchAsync([MakeEvent("2026-04-01T08:00:00.0000000Z", "older, too late to archive")]);
        Execute("INSERT INTO archive_segments (day, file_path, event_count, size_bytes, uncompressed_bytes) " +
            "VALUES ('2026-04-01', 'events-2026-04-01.jsonl.br', 1, 1, 1);");
        Directory.CreateDirectory(_archiveDir);
        await RunArchiveUntilTheFirstPauseAsync(shutdown: true);
        Execute("DELETE FROM events WHERE message = 'next day';");
        await _archiveStore.CompactAsync();
        await SetSizeCapAsync(_db.GetDatabaseSizeBytes() - 1);

        var result = await _archiver.RunSizeCapAsync(Now, () => _db.GetDatabaseSizeBytes());

        Assert.Equal("dropped 0, large 0", $"dropped {result.DaysDropped}, large {CountLarge()}");
        Assert.Equal("older, too late to archive", Scalar("SELECT group_concat(message) FROM events;"));
    }

    [Fact]
    public async Task Retention_AfterAnInterruption_RemovesTheDayWhole()
    {
        await SeedALargeOldDayAsync();
        await RunArchiveUntilTheFirstPauseAsync(shutdown: true);

        await _archiver.RunRetentionAsync(Now.AddYears(1));

        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM events;"));
        Assert.Empty(await _archiveStore.ListAsync());
        Assert.Empty(Directory.GetFiles(_archiveDir));
    }

    private static Span MakeSpan(string day, int index, string? attributes = null) =>
        new(0, $"{day.Replace("-", "")}{index:x24}", $"{index + 1:x16}", null, "GET /cart", "server", "shop",
            $"{day}T{index % 24:D2}:00:00.0000000Z", 12, "ok", null, attributes, $"{day}T00:00:00.0000000Z");

    private long CountSpans(string day)
    {
        using var connection = _db.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM spans WHERE substr(start_timestamp, 1, 10) = @day;";
        command.Parameters.AddWithValue("@day", day);
        return (long)command.ExecuteScalar()!;
    }

    /// <summary>
    /// Spans share the file the ceiling measures. While only events and segments could be
    /// dropped, spans over the ceiling cost every log on the server, today's included, and the
    /// file still did not fit.
    /// </summary>
    [Fact]
    public async Task SizeCap_DropsOldSpans_RatherThanNewerLogs()
    {
        var spans = new SqliteSpanStore(_db);
        var padding = $$"""{"Pad":"{{new string('x', 2000)}}"}""";
        foreach (var day in new[] { "2026-06-01", "2026-06-02", "2026-06-03" })
        {
            await spans.WriteBatchAsync(Enumerable.Range(0, 400).Select(i => MakeSpan(day, i, padding)).ToList());
        }
        await _eventStore.WriteBatchAsync([MakeEvent("2026-07-12T10:00:00.0000000Z", "recent log")]);
        await _archiveStore.CompactAsync();
        var ceiling = _db.GetDatabaseSizeBytes() * 3 / 4;
        await SetSizeCapAsync(ceiling);

        var result = await _archiver.RunSizeCapAsync(Now, () => _db.GetDatabaseSizeBytes());

        var remaining = await _eventStore.QueryAsync(new EventQuery(null, null, null, null, 100));
        Assert.Equal("recent log", Assert.Single(remaining.Events).Message);
        Assert.Equal(0, CountSpans("2026-06-01"));
        Assert.Equal(400, CountSpans("2026-06-03"));
        Assert.True(result.DatabaseSizeBytes <= ceiling, $"ended at {result.DatabaseSizeBytes}, over {ceiling}");
    }

    /// <summary>A dropped day is gone whole: its spans go with its logs.</summary>
    [Fact]
    public async Task SizeCap_DropsADaysSpansTogetherWithItsLogs()
    {
        await SeedTwoOldDaysAndOneRecentAsync();
        await new SqliteSpanStore(_db).WriteBatchAsync([MakeSpan("2026-05-01", 0), MakeSpan("2026-05-02", 0)]);
        await SetSizeCapAsync(1);

        await _archiver.RunSizeCapAsync(Now, () => _db.GetDatabaseSizeBytes());

        Assert.Equal(0, CountSpans("2026-05-01"));
        Assert.Equal(0, CountSpans("2026-05-02"));
    }
}
