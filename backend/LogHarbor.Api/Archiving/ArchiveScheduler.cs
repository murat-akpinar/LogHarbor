using LogHarbor.Core.Archiving;
using LogHarbor.Core.Events;
using LogHarbor.Core.Storage;

namespace LogHarbor.Api.Archiving;

/// <summary>
/// Periodic tiered-storage maintenance (docs/archiving.md): eviction hourly,
/// archive + retention once per UTC day. The first pass runs at startup so a
/// server that is restarted often still archives.
/// </summary>
public sealed class ArchiveScheduler : BackgroundService
{
    private readonly Archiver _archiver;
    private readonly ISpanStore _spans;
    private readonly ISettingsStore _settings;
    private readonly IIngestRejectionStore _rejections;
    private readonly IDatabaseSizeStore _sizes;
    private readonly LogHarborDb _db;
    private readonly ILogger<ArchiveScheduler> _logger;
    private readonly TimeProvider _time;

    public ArchiveScheduler(
        Archiver archiver, ISpanStore spans, ISettingsStore settings,
        IIngestRejectionStore rejections, IDatabaseSizeStore sizes, LogHarborDb db,
        ILogger<ArchiveScheduler> logger, TimeProvider? time = null)
    {
        _archiver = archiver;
        _spans = spans;
        _settings = settings;
        _rejections = rejections;
        _sizes = sizes;
        _db = db;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var lastArchiveDate = DateOnly.MinValue;
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1), _time);
        try
        {
            do
            {
                lastArchiveDate = await RunOnceAsync(lastArchiveDate, stoppingToken);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException)
        {
            // shutdown
        }
    }

    private async Task<DateOnly> RunOnceAsync(DateOnly lastArchiveDate, CancellationToken stoppingToken)
    {
        var now = _time.GetUtcNow();
        try
        {
            var evicted = await _archiver.RunEvictionAsync(now, stoppingToken);
            if (evicted.Count > 0)
            {
                _logger.LogInformation("Evicted {Count} hydrated segment(s)", evicted.Count);
            }

            // hourly, not daily: a volume filling up cannot wait until tomorrow, and running
            // out of disk takes the server down (measured) while retention only prunes by age
            var capped = await _archiver.RunSizeCapAsync(now, _db.GetDatabaseSizeBytes, stoppingToken);
            if (capped.ArchiveError is not null)
            {
                var failed = capped.FailedDays is { Count: > 0 } days
                    ? ArchiveDaysFailedException.Describe(days)
                    : $"every due day: {capped.ArchiveError.Message}";
                _logger.LogError(capped.ArchiveError,
                    "Over the size ceiling, but archiving failed for {Failed}; days may have been dropped uncompressed",
                    failed);
            }
            if (capped.DaysArchived > 0)
            {
                _logger.LogInformation("Archived {Count} day(s) to get under the size ceiling", capped.DaysArchived);
            }
            if (capped.RemovedAnything)
            {
                _logger.LogWarning(
                    "Size cap dropped {Days} oldest day(s), {Rows} hot row(s), {Spans} span(s); database now {Bytes} bytes",
                    capped.DaysDropped, capped.Rows, capped.Spans, capped.DatabaseSizeBytes);
            }

            if (capped.UnreadableDays is { Count: > 0 } unreadable)
            {
                _logger.LogWarning(
                    "Over the size ceiling, but rows dated {Days} were kept: that is not a real date. "
                    + "Correct or delete those rows in the database by hand",
                    LoggedDays.Join(", ", unreadable.Select(day => $"\"{day}\"")));
            }

            // recorded after the cap has run, so the series follows the file the operator
            // actually has rather than the peak it reached before maintenance cut it back
            try
            {
                await _sizes.RecordAsync(capped.DatabaseSizeBytes, now, stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                // a full disk refuses this insert first; retention below is what frees the space
                _logger.LogError(ex, "The database size could not be recorded; maintenance goes on");
            }

            var today = DateOnly.FromDateTime(now.UtcDateTime);
            if (today != lastArchiveDate)
            {
                var complete = true;
                try
                {
                    LogArchived(await _archiver.RunArchiveAsync(now, stoppingToken));
                }
                catch (ArchiveDaysFailedException ex)
                {
                    complete = false;
                    LogArchived(ex.Created);
                    _logger.LogError(ex,
                        "Archiving failed for {Failed}; retention still runs, archiving is retried within the hour",
                        ex.Message);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    // caught here, not below: with the size ceiling off, the deletes that follow are
                    // all that keeps the disk from filling, and a full disk is what fails archiving
                    complete = false;
                    _logger.LogError(ex, "Archiving failed; retention still runs, archiving is retried within the hour");
                }

                var removed = await _archiver.RunRetentionAsync(now, stoppingToken);
                if (removed.RemovedAnything)
                {
                    _logger.LogInformation(
                        "Retention removed {Segments} segment(s) and {Rows} hot event row(s)",
                        removed.Segments, removed.Rows);
                }
                if (removed.FilesMissing > 0)
                {
                    _logger.LogWarning(
                        "{Count} expired archive file(s) were not found in {Directory}; their days are no longer listed. "
                        + "If that folder was only unavailable, delete the files by hand",
                        removed.FilesMissing, _archiver.ArchiveDirectory);
                }
                if (removed.FileError is not null)
                {
                    complete = false;
                    _logger.LogError(removed.FileError,
                        "Retention could not delete every expired archive file; retried within the hour");
                }

                var retention = await _settings.GetMaintenanceSettingsAsync(stoppingToken);
                var spanCutoff = ClefParser.FormatTimestamp(now.AddDays(-retention.RetentionDays));
                var spansRemoved = await _spans.DeleteSpansOlderThanAsync(spanCutoff, stoppingToken);
                if (spansRemoved > 0)
                {
                    _logger.LogInformation("Retention removed {Count} span(s)", spansRemoved);
                }

                // rejection buckets have their own fixed window: they are an operational trail,
                // not log data, so RetentionDays (which users shorten to save disk) must not
                // silently erase the evidence that a client has been failing all week
                var rejectionsRemoved = await _rejections.PruneAsync(
                    SqliteIngestRejectionStore.DefaultKeepDays, stoppingToken);
                if (rejectionsRemoved > 0)
                {
                    _logger.LogInformation(
                        "Retention removed {Count} ingest rejection bucket(s)", rejectionsRemoved);
                }

                // same reasoning as the rejection buckets: the size series is an operational
                // trail, so it keeps its own window rather than following RetentionDays
                await _sizes.PruneAsync(SqliteDatabaseSizeStore.DefaultKeepDays, stoppingToken);
                if (complete)
                {
                    lastArchiveDate = today;
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // a failed pass must not kill the scheduler; the next tick retries
            _logger.LogError(ex, "Archive maintenance pass failed: {Reason}", ex.Message);
        }
        return lastArchiveDate;
    }

    private void LogArchived(IReadOnlyList<ArchiveSegment> created)
    {
        if (created.Count > 0)
        {
            _logger.LogInformation("Archived {Count} day(s)", created.Count);
        }
    }
}
