using System.Diagnostics;
using LogHarbor.Api.Archiving;
using LogHarbor.Core.Archiving;
using LogHarbor.Core.Events;
using LogHarbor.Core.Storage;
using LogHarbor.Tests.Api;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace LogHarbor.Tests.Archiving;

public sealed class ArchiveSchedulerTests : IDisposable
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-07-13T12:00:00Z");
    private const string Expired = "2025-05-01T08:00:00.0000000Z"; // past the 365 day retention
    private const string DueForArchive = "2026-05-01T08:00:00.0000000Z";

    private readonly string _root =
        Path.Combine(Path.GetTempPath(), $"logharbor-test-scheduler-{Guid.NewGuid():N}");

    private readonly string _archiveDir;
    private readonly LogHarborDb _db;
    private readonly SqliteArchiveStore _archiveStore;
    private readonly SqliteSettingsStore _settings;
    private readonly CapturingLoggerProvider _logs = new();
    private readonly ILoggerFactory _loggers;
    private readonly ManualTime _time = new();
    private readonly Archiver _archiver;
    private ArchiveScheduler _scheduler;
    private readonly Func<ArchiveScheduler> _withFullDisk;
    private readonly Func<ArchiveScheduler> _withOneByteCeilingAndDaysTooLarge;
    private readonly Func<ArchiveScheduler> _withOneByteCeiling;

    public ArchiveSchedulerTests()
    {
        Directory.CreateDirectory(_root);
        _archiveDir = Path.Combine(_root, "archive");
        _db = new LogHarborDb(Path.Combine(_root, "logs.db"));
        MigrationRunner.Apply(_db, Path.Combine(AppContext.BaseDirectory, "Migrations"));
        _archiveStore = new SqliteArchiveStore(_db);
        var spans = new SqliteSpanStore(_db);
        _settings = new SqliteSettingsStore(_db,
            new ArchiveSettings { CompressAfterDays = 30, HydrationKeepDays = 1, RetentionDays = 365 });
        _loggers = LoggerFactory.Create(builder => builder.AddProvider(_logs));
        _archiver = new Archiver(_archiveStore, spans, _settings, _archiveDir);
        ArchiveScheduler Create(IDatabaseSizeStore sizes, Archiver? archiver = null) => new(
            archiver ?? _archiver, spans, _settings, new SqliteIngestRejectionStore(_db), sizes, _db,
            _loggers.CreateLogger<ArchiveScheduler>(), _time);
        _scheduler = Create(new SqliteDatabaseSizeStore(_db));
        _withFullDisk = () => Create(new FullDiskSizeStore());
        // as a default, not a stored row: a stored ceiling under 64 MB is refused
        _withOneByteCeilingAndDaysTooLarge = () => Create(new SqliteDatabaseSizeStore(_db), new Archiver(
            ArchiverTests.WatchedStore.Wrap(
                _archiveStore, onRead: _ => throw new OutOfMemoryException("the day is too large")).Store,
            spans,
            new SqliteSettingsStore(_db, new ArchiveSettings { CompressAfterDays = 30, MaxDatabaseBytes = 1 }),
            _archiveDir));
        _withOneByteCeiling = () => Create(new SqliteDatabaseSizeStore(_db), new Archiver(
            _archiveStore, spans,
            new SqliteSettingsStore(_db, new ArchiveSettings { CompressAfterDays = 30, MaxDatabaseBytes = 1 }),
            _archiveDir));
    }

    /// <summary>With the size ceiling off, which is the default, retention is all that bounds the
    /// disk: an archive folder that cannot be written must not switch it off.</summary>
    [Fact]
    public async Task WhenArchivingFails_RetentionStillRuns_AndArchivingIsRetriedOnTheNextTick()
    {
        await new SqliteEventStore(_db).WriteBatchAsync([MakeEvent(Expired), MakeEvent(DueForArchive)]);
        await new SqliteSpanStore(_db).WriteBatchAsync([MakeSpan(Expired), MakeSpan(DueForArchive)]);
        await File.WriteAllTextAsync(_archiveDir, "a file where the archive directory should be");

        await _scheduler.StartAsync(CancellationToken.None);

        // spans go last, so once the old one is gone the events were handled as well
        await WaitUntilAsync(() => Count("spans") == 1, "the expired span to be deleted");
        Assert.Equal(1, Count("events"));
        Assert.Equal(1, Count($"events WHERE timestamp = '{DueForArchive}'"));
        AssertLogged("Archiving failed");

        File.Delete(_archiveDir);
        _time.Tick();

        await WaitUntilAsync(() => Count("archive_segments") == 1, "the day to be archived on the next tick");
        Assert.NotNull(await _archiveStore.FindAsync("2026-05-01"));
    }

    /// <summary>A date that does not exist, as a hand-edited or damaged row would have it, fails on
    /// every pass. The days after it are archived, and the log names the one that was not.</summary>
    [Fact]
    public async Task WhenOneDayFails_TheOthersAreArchived_TheLogNamesIt_AndItIsRetriedOnTheNextTick()
    {
        await new SqliteEventStore(_db).WriteBatchAsync(
            [MakeEvent(Expired), MakeEvent("2026-02-30T08:00:00.0000000Z"), MakeEvent(DueForArchive)]);
        await new SqliteSpanStore(_db).WriteBatchAsync([MakeSpan(Expired), MakeSpan(DueForArchive)]);

        await _scheduler.StartAsync(CancellationToken.None);

        // spans go last, so once the old one is gone archiving and retention have both run
        await WaitUntilAsync(() => Count("spans") == 1, "the expired span to be deleted");
        Assert.Equal("segments 1, events 1", $"segments {Count("archive_segments")}, events {Count("events")}");
        Assert.NotNull(await _archiveStore.FindAsync("2026-05-01"));
        Assert.Equal(1, Count("events WHERE timestamp LIKE '2026-02-30%'"));
        AssertLogged("Archived 2 day(s)");
        AssertLogged("Archiving failed for 2026-02-30: ");

        using (var connection = _db.OpenConnection())
        using (var repair = connection.CreateCommand())
        {
            repair.CommandText = "UPDATE events SET timestamp = '2026-02-28T08:00:00.0000000Z';";
            repair.ExecuteNonQuery();
        }
        _time.Tick();

        await WaitUntilAsync(() => Count("archive_segments") == 2, "the repaired day to be archived on the next tick");
        Assert.NotNull(await _archiveStore.FindAsync("2026-02-28"));
    }

    /// <summary>A failing day the ceiling then drops is gone for good, so the log must name it even
    /// though later rounds of the same pass no longer see it.</summary>
    [Fact]
    public async Task OverTheCeiling_TheLogNamesEveryDayThatCouldNotBeArchived()
    {
        await new SqliteEventStore(_db).WriteBatchAsync(
            [MakeEvent(DueForArchive), MakeEvent("2026-05-02T08:00:00.0000000Z")]);
        _scheduler.Dispose();
        _scheduler = _withOneByteCeilingAndDaysTooLarge();

        await _scheduler.StartAsync(CancellationToken.None);

        await WaitUntilAsync(() => Logged("Size cap dropped 2"), "both days to be dropped");
        lock (_logs.Messages)
        {
            var line = Assert.Single(_logs.Messages, text => text.Contains("Over the size ceiling"));
            Assert.Contains("2026-05-01: ", line);
            Assert.Contains("2026-05-02: ", line);
        }
    }

    /// <summary>A row with an impossible date as the oldest stopped the whole pass, retention included.</summary>
    [Fact]
    public async Task OverTheCeiling_ARowWithAnImpossibleDate_IsNamedInTheLog_AndThePassGoesOn()
    {
        var events = new SqliteEventStore(_db);
        await events.WriteBatchAsync([MakeEvent(Expired)]);
        await _archiver.RunArchiveAsync(Now);
        await events.WriteBatchAsync([MakeEvent("2026-13-45T08:00:00.0000000Z")]);
        _scheduler.Dispose();
        _scheduler = _withOneByteCeiling();

        await _scheduler.StartAsync(CancellationToken.None);

        // the ceiling leaves archived days alone, so only retention removes the expired one
        await WaitUntilAsync(() => Logged("pass failed") || Count("archive_segments") == 0, "retention to run");
        await _scheduler.StopAsync(CancellationToken.None);
        Assert.False(Logged("pass failed"), string.Join(" | ", _logs.Messages));
        Assert.Contains(_logs.Entries, entry =>
            entry.Level == LogLevel.Warning && entry.Message.Contains("2026-13-45"));
        Assert.Equal(1, Count("events"));
    }

    /// <summary>The day is whatever the row holds: a line break in it would forge a line of the log, and
    /// thousands of damaged rows would make one line of any length.</summary>
    [Fact]
    public async Task DamagedDaysInTheLog_StayOnOneLine_AndOnlyTenAreNamed()
    {
        await new SqliteEventStore(_db).WriteBatchAsync(
            Enumerable.Range(10, 12).Select(i => MakeEvent($"\n026-01-{i}T08:00:00.0000000Z")).ToList());
        var error = await Record.ExceptionAsync(() => _archiver.RunArchiveAsync(Now));
        _scheduler.Dispose();
        _scheduler = _withOneByteCeiling();

        await _scheduler.StartAsync(CancellationToken.None);

        await WaitUntilAsync(() => Logged("Archiving failed for"), "the daily archive job to fail");
        await _scheduler.StopAsync(CancellationToken.None);
        Assert.DoesNotContain("\n026", error?.ToString());
        Assert.DoesNotContain(_logs.Messages, line => line.Contains('\n'));
        foreach (var start in new[] { "Over the size ceiling, but archiving", "Over the size ceiling, but rows", "Archiving failed for" })
        {
            var line = Assert.Single(_logs.Messages, text => text.StartsWith(start));
            Assert.Contains("026-01-19", line);
            Assert.DoesNotContain("026-01-20", line);
            Assert.Contains("and 2 more", line);
        }
    }

    /// <summary>A full disk refuses the insert of the size reading first, and retention is what frees it.</summary>
    [Fact]
    public async Task WhenTheSizeReadingCannotBeStored_RetentionStillRuns()
    {
        await new SqliteEventStore(_db).WriteBatchAsync([MakeEvent(Expired), MakeEvent(DueForArchive)]);
        _scheduler.Dispose();
        _scheduler = _withFullDisk();

        await _scheduler.StartAsync(CancellationToken.None);

        await WaitUntilAsync(
            () => Count("events") == 0 && Count("archive_segments") == 1, "archiving and retention to run");
        AssertLogged("size could not be recorded");
    }

    /// <summary>The row goes, or a database restored without its archive would list the day for good.
    /// But the file may be back tomorrow on a volume that was not mounted, with nothing left to
    /// delete it, so the operator has to hear about it.</summary>
    [Fact]
    public async Task WhenAnExpiredFileIsMissing_TheDayIsRemoved_AndTheLogSaysSo()
    {
        await new SqliteEventStore(_db).WriteBatchAsync([MakeEvent(Expired)]);
        await _archiver.RunArchiveAsync(Now);
        File.Delete(Assert.Single(Directory.GetFiles(_archiveDir)));

        await _scheduler.StartAsync(CancellationToken.None);

        // the row goes first: stopping once it is gone could cancel the pass before it logs
        await WaitUntilAsync(
            () => Logged("1 expired archive file(s) were not found"), "the missing file to be reported");
        await _scheduler.StopAsync(CancellationToken.None);
        Assert.Equal(0, Count("archive_segments"));
        AssertLogged("1 expired archive file(s) were not found");
    }

    /// <summary>A hand-edited or restored row never passed the endpoint's check. Correcting it to some
    /// other number would delete logs nobody agreed to lose, so nothing goes until it is saved again.</summary>
    [Theory]
    [InlineData("retentionDays is 0", 30, 1, 0, 0)]
    [InlineData("retentionDays is -1", 30, 1, -1, 0)]
    [InlineData("hydrationKeepDays is 0", 30, 0, 365, 0)]
    [InlineData("compressAfterDays is -1", -1, 1, 365, 0)]
    [InlineData("maxDatabaseBytes is 67108863", 30, 1, 365, 67108863)]
    [InlineData("maxDatabaseBytes is 1", 30, 1, 365, 1)]
    public async Task WhenAStoredSettingIsInvalid_NothingIsDeleted_UntilValidValuesAreSaved(
        string logged, int compress, int keep, int retention, long ceiling)
    {
        var events = new SqliteEventStore(_db);
        await events.WriteBatchAsync([MakeEvent(Expired), MakeEvent(DueForArchive)]);
        await _archiver.RunArchiveAsync(Now);
        // late arrivals: the same two days hold an archive file and a hot event each
        await events.WriteBatchAsync([MakeEvent(Expired), MakeEvent(DueForArchive)]);
        await new SqliteSpanStore(_db).WriteBatchAsync([MakeSpan(Expired), MakeSpan(DueForArchive)]);
        await _settings.SaveArchiveSettingsAsync(new ArchiveSettings
        {
            CompressAfterDays = compress, HydrationKeepDays = keep, RetentionDays = retention,
            MaxDatabaseBytes = ceiling,
        });

        await _scheduler.StartAsync(CancellationToken.None);

        // spans go last, so a pass that deletes is caught as well as one that refuses
        await WaitUntilAsync(() => Logged("pass failed") || Count("spans") < 2, "the first pass to end");
        Assert.Equal(
            "events 2, spans 2, segments 2, files 2",
            $"events {Count("events")}, spans {Count("spans")}, segments {Count("archive_segments")}, "
            + $"files {Directory.GetFiles(_archiveDir).Length}");
        AssertLogged(logged);
        AssertLogged("Settings page");

        await _settings.SaveArchiveSettingsAsync(
            new ArchiveSettings { CompressAfterDays = 30, HydrationKeepDays = 1, RetentionDays = 365 });
        _time.Tick();

        await WaitUntilAsync(() => Count("spans") == 1, "the expired span to be deleted after the repair");
        Assert.Equal(1, Count("events"));
        Assert.Equal(1, Count("archive_segments"));
        Assert.Single(Directory.GetFiles(_archiveDir));
    }

    /// <summary>A negative ceiling has always meant "off" and deletes nothing, and older versions could
    /// store one: halting on it would fill the disk after an upgrade.</summary>
    [Fact]
    public async Task WhenTheStoredCeilingIsNegative_RetentionStillRuns()
    {
        await new SqliteEventStore(_db).WriteBatchAsync([MakeEvent(Expired), MakeEvent(DueForArchive)]);
        await new SqliteSpanStore(_db).WriteBatchAsync([MakeSpan(Expired), MakeSpan(DueForArchive)]);
        await _settings.SaveArchiveSettingsAsync(new ArchiveSettings { CompressAfterDays = 0, MaxDatabaseBytes = -1 });

        await _scheduler.StartAsync(CancellationToken.None);

        await WaitUntilAsync(() => Logged("pass failed") || Count("spans") < 2, "the first pass to end");
        Assert.Equal("events 1, spans 1", $"events {Count("events")}, spans {Count("spans")}");
    }

    private void AssertLogged(string text)
    {
        lock (_logs.Messages)
        {
            Assert.Contains(_logs.Messages, line => line.Contains(text));
        }
    }

    private bool Logged(string text)
    {
        lock (_logs.Messages)
        {
            return _logs.Messages.Exists(line => line.Contains(text));
        }
    }

    private static Event MakeEvent(string timestamp) =>
        new(0, timestamp, "Information", "message", "tpl", null, null, timestamp, null, null);

    private static Span MakeSpan(string timestamp) =>
        new(0, timestamp[..10].Replace("-", "").PadRight(32, '0'), "b7ad6b7169203331", null, "GET /cart",
            "server", "shop", timestamp, 12, "ok", null, null, timestamp);

    private long Count(string from)
    {
        using var connection = _db.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM {from};";
        return (long)command.ExecuteScalar()!;
    }

    private async Task WaitUntilAsync(Func<bool> condition, string what)
    {
        var started = Stopwatch.GetTimestamp();
        while (!condition())
        {
            if (Stopwatch.GetElapsedTime(started) > TimeSpan.FromSeconds(10))
            {
                lock (_logs.Messages)
                {
                    Assert.Fail($"waited 10 s for {what}; log: {string.Join(" | ", _logs.Messages)}");
                }
            }
            await Task.Delay(20);
        }
    }

    public void Dispose()
    {
        _scheduler.StopAsync(CancellationToken.None).GetAwaiter().GetResult();
        _scheduler.Dispose();
        _loggers.Dispose();
        _db.ClearPool();
        Directory.Delete(_root, recursive: true);
    }

    private sealed class FullDiskSizeStore : IDatabaseSizeStore
    {
        public Task RecordAsync(long sizeBytes, DateTimeOffset at, CancellationToken cancellationToken = default) =>
            throw new SqliteException("SQLite Error 13: 'database or disk is full'.", 13);

        public Task<IReadOnlyList<DatabaseSizeSample>> ListSinceAsync(
            DateTimeOffset since, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<int> PruneAsync(int keepDays, CancellationToken cancellationToken = default) => Task.FromResult(0);
    }

    /// <summary>A fixed clock whose timers fire only when told to, so a test need not wait an hour.</summary>
    private sealed class ManualTime : TimeProvider
    {
        private Action? _fire;

        public override DateTimeOffset GetUtcNow() => Now;

        public void Tick() => _fire!();

        public override ITimer CreateTimer(
            TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _fire = () => callback(state);
            return new Inert();
        }

        private sealed class Inert : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose() { }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
