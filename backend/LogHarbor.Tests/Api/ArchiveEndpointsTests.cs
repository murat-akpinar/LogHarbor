using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using LogHarbor.Core.Archiving;
using LogHarbor.Core.Events;
using LogHarbor.Core.Storage;

namespace LogHarbor.Tests.Api;

public sealed class ArchiveEndpointsTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-07-13T12:00:00Z");

    private readonly LogHarborApiFactory _factory = new();
    private readonly HttpClient _client;

    public ArchiveEndpointsTests() => _client = _factory.CreateClient();

    public async Task InitializeAsync()
    {
        var store = _factory.Services.GetRequiredService<IEventStore>();
        await store.WriteBatchAsync(
        [
            new Event(0, "2026-03-01T10:00:00.0000000Z", "Error", "archived error", null, null, null,
                "2026-03-01T10:00:01.0000000Z"),
            new Event(0, "2026-03-01T11:00:00.0000000Z", "Information", "archived info", null, null, null,
                "2026-03-01T11:00:01.0000000Z"),
            new Event(0, "2026-07-12T10:00:00.0000000Z", "Information", "hot event", null, null, null,
                "2026-07-12T10:00:01.0000000Z"),
        ]);
    }

    public Task DisposeAsync()
    {
        _factory.Dispose();
        return Task.CompletedTask;
    }

    private Task<IReadOnlyList<ArchiveSegment>> RunArchiveAsync() =>
        _factory.Services.GetRequiredService<Archiver>().RunArchiveAsync(Now);

    [Fact]
    public async Task Segments_EmptyWithoutArchive_ListsSegmentAfterArchiveRun()
    {
        var empty = await _client.GetFromJsonAsync<JsonElement>("/api/archive/segments");
        Assert.Equal(0, empty.GetArrayLength());

        await RunArchiveAsync();

        var segments = await _client.GetFromJsonAsync<JsonElement>("/api/archive/segments");
        var segment = segments.EnumerateArray().Single();
        Assert.Equal("2026-03-01", segment.GetProperty("day").GetString());
        Assert.Equal("cold", segment.GetProperty("status").GetString());
        Assert.Equal(2, segment.GetProperty("eventCount").GetInt64());
        Assert.True(segment.GetProperty("sizeBytes").GetInt64() > 0);
        Assert.True(segment.GetProperty("uncompressedBytes").GetInt64() > 0);
        Assert.False(segment.GetProperty("fileMissing").GetBoolean());
    }

    /// <summary>What a database restored without its archive directory looks like. The row
    /// survives and claims its events, so the listing has to admit the file is gone — otherwise
    /// the UI advertises history that no hydration can ever produce.</summary>
    [Fact]
    public async Task Segments_ReportFileMissing_WhenTheSegmentFileIsGone()
    {
        var archived = Assert.Single(await RunArchiveAsync());
        File.Delete(_factory.Services.GetRequiredService<Archiver>().SegmentPathOf(archived.FilePath));

        var segments = await _client.GetFromJsonAsync<JsonElement>("/api/archive/segments");

        var segment = segments.EnumerateArray().Single();
        Assert.True(segment.GetProperty("fileMissing").GetBoolean());
        Assert.Equal(2, segment.GetProperty("eventCount").GetInt64());
    }

    [Fact]
    public async Task Events_RangeTouchingColdSegment_IncludesArchivedDays()
    {
        await RunArchiveAsync();

        var page = await _client.GetFromJsonAsync<JsonElement>("/api/events");

        Assert.Equal(["2026-03-01"],
            page.GetProperty("archivedDays").EnumerateArray().Select(day => day.GetString()));
        Assert.Equal(["hot event"],
            page.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("message").GetString()));
    }

    [Fact]
    public async Task HydrateFlow_MakesArchivedEventsSearchableAgain()
    {
        await RunArchiveAsync();

        var accepted = await _client.PostAsJsonAsync("/api/archive/hydrate",
            new { from = "2026-03-01T00:00:00Z", to = "2026-03-02T00:00:00Z" });
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        var body = await accepted.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Single(body.GetProperty("segments").EnumerateArray());

        await WaitForStatusAsync("2026-03-01", "hydrated");

        var page = await _client.GetFromJsonAsync<JsonElement>("/api/events");
        Assert.Equal(0, page.GetProperty("archivedDays").GetArrayLength());
        Assert.Equal(["hot event", "archived info", "archived error"],
            page.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("message").GetString()));
    }

    [Fact]
    public async Task TraceEvents_IncludeTheOnesBroughtBackFromTheArchive()
    {
        static Event Traced(string at, string message) =>
            new(0, at, "Information", message, null, null, null, at, "abab");
        await _factory.Services.GetRequiredService<IEventStore>().WriteBatchAsync(
        [
            Traced("2026-03-01T12:00:00.0000000Z", "archived step"),
            Traced("2026-07-12T12:00:00.0000000Z", "hot step"),
        ]);
        await RunArchiveAsync();
        await _client.PostAsJsonAsync("/api/archive/hydrate",
            new { from = "2026-03-01T00:00:00Z", to = "2026-03-02T00:00:00Z" });
        await WaitForStatusAsync("2026-03-01", "hydrated");

        var page = await _client.GetFromJsonAsync<JsonElement>("/api/traces/abab/events");

        Assert.Equal(["hot step", "archived step"],
            page.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("message").GetString()));
    }

    [Fact]
    public async Task Hydrate_MissingBounds_Returns400()
    {
        var response = await _client.PostAsJsonAsync("/api/archive/hydrate", new { from = "2026-03-01T00:00:00Z" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task HydrateStatus_InvalidTimestamp_Returns400()
    {
        var response = await _client.GetAsync("/api/archive/hydrate/status?from=not-a-date");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task ArchiveSettings_GetReturnsDefaults_PutPersists()
    {
        var defaults = await _client.GetFromJsonAsync<JsonElement>("/api/settings/archive");
        Assert.Equal(90, defaults.GetProperty("compressAfterDays").GetInt32());
        Assert.Equal(1, defaults.GetProperty("hydrationKeepDays").GetInt32());
        Assert.Equal(365, defaults.GetProperty("retentionDays").GetInt32());

        var put = await _client.PutAsJsonAsync("/api/settings/archive",
            new { compressAfterDays = 30, hydrationKeepDays = 2, retentionDays = 180 });
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);

        var saved = await _client.GetFromJsonAsync<JsonElement>("/api/settings/archive");
        Assert.Equal(30, saved.GetProperty("compressAfterDays").GetInt32());
        Assert.Equal(2, saved.GetProperty("hydrationKeepDays").GetInt32());
        Assert.Equal(180, saved.GetProperty("retentionDays").GetInt32());
    }

    [Theory]
    [InlineData(-1, 1, 365)]
    [InlineData(90, 0, 365)]
    [InlineData(90, 1, 0)]
    // retention shorter than the compression delay would compress a day and delete it on the
    // same pass, while reading as if it keeps data for 30 days
    [InlineData(90, 1, 30)]
    public async Task ArchiveSettings_InvalidValues_Return400(int compress, int keep, int retention)
    {
        var response = await _client.PutAsJsonAsync("/api/settings/archive",
            new { compressAfterDays = compress, hydrationKeepDays = keep, retentionDays = retention });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    // a day count that reaches past year 1 makes every hourly maintenance pass throw, so neither
    // the size ceiling nor retention runs and the disk fills
    [Theory]
    [InlineData("compressAfterDays", 36501, 1, 36500)]
    [InlineData("hydrationKeepDays", 90, 36501, 365)]
    [InlineData("retentionDays", 90, 1, 36501)]
    [InlineData("hydrationKeepDays", 90, int.MaxValue, 365)]
    public async Task ArchiveSettings_MoreThanAHundredYears_Return400NamingTheField(
        string field, int compress, int keep, int retention)
    {
        var response = await _client.PutAsJsonAsync("/api/settings/archive",
            new { compressAfterDays = compress, hydrationKeepDays = keep, retentionDays = retention });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var errors = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errors");
        var error = Assert.Single(errors.EnumerateObject());
        Assert.Equal(field, error.Name);
        Assert.Contains("36500", error.Value[0].GetString());
    }

    [Fact]
    public async Task ArchiveSettings_ExactlyTheLimit_IsSaved()
    {
        var response = await _client.PutAsJsonAsync("/api/settings/archive",
            new { compressAfterDays = 36500, hydrationKeepDays = 36500, retentionDays = 36500 });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    /// <summary>
    /// Regression: the export loop read page.Events and page.HasMore but dropped
    /// page.ArchivedDays, so a cold day vanished from the file with no seam — the surrounding
    /// days were all present. On the test instance that silently omitted 14,535 events.
    /// </summary>
    [Fact]
    public async Task Export_RangeContainingAColdDay_RefusesAndNamesTheDay()
    {
        await RunArchiveAsync();

        var response = await _client.GetAsync(
            "/api/events/export?from=2026-03-01T00:00:00Z&to=2026-07-13T00:00:00Z&format=json");

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains("2026-03-01", problem.GetProperty("detail").GetString());
    }

    [Fact]
    public async Task Export_RangeOfHotDataOnly_StillWorks()
    {
        await RunArchiveAsync();

        var response = await _client.GetAsync(
            "/api/events/export?from=2026-07-01T00:00:00Z&to=2026-07-13T00:00:00Z&format=json");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var events = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1, events.GetArrayLength());
    }

    /// <summary>
    /// The endpoint is open to viewers and took an unbounded range, so one call could
    /// decompress the whole archive back into SQLite on the single writer, with eviction unable
    /// to reclaim any of it for at least HydrationKeepDays.
    /// </summary>
    [Fact]
    public async Task Hydrate_RangeWithMoreSegmentsThanTheCap_IsRefused()
    {
        var store = _factory.Services.GetRequiredService<IEventStore>();
        // 40 consecutive archivable days, one event each, past the 31-segment cap
        var start = new DateOnly(2026, 1, 1);
        var seed = Enumerable.Range(0, 40)
            .Select(offset => $"{start.AddDays(offset):yyyy-MM-dd}T10:00:00.0000000Z")
            .Select(ts => new Event(0, ts, "Information", "old", null, null, null, ts))
            .ToList();
        await store.WriteBatchAsync(seed);
        await RunArchiveAsync();

        var response = await _client.PostAsJsonAsync("/api/archive/hydrate",
            new { from = "2026-01-01T00:00:00Z", to = "2026-02-09T23:59:59Z" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains("31", problem.GetProperty("detail").GetString());

        // and nothing was claimed: every one of those segments is still cold
        var segments = await _client.GetFromJsonAsync<JsonElement>("/api/archive/segments");
        Assert.All(
            segments.EnumerateArray().Where(s => s.GetProperty("day").GetString()!.StartsWith("2026-0")),
            s => Assert.Equal("cold", s.GetProperty("status").GetString()));
    }

    [Fact]
    public async Task Hydrate_RangeInsideTheCap_IsAccepted()
    {
        await RunArchiveAsync();

        var response = await _client.PostAsJsonAsync("/api/archive/hydrate",
            new { from = "2026-03-01T00:00:00Z", to = "2026-03-01T23:59:59Z" });

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
    }

    [Fact]
    public async Task Export_Csv_StreamsHeaderAndRows()
    {
        var response = await _client.GetAsync(
            "/api/events/export?from=2026-07-01T00:00:00Z&to=2026-07-13T00:00:00Z&format=csv");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var csv = await response.Content.ReadAsStringAsync();
        var lines = csv.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.StartsWith("id,timestamp,level,message,", lines[0]);
        Assert.Contains("hot event", Assert.Single(lines[1..]));
    }

    [Fact]
    public async Task Export_HonoursTheLimit()
    {
        var response = await _client.GetAsync("/api/events/export?format=json&limit=2");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var events = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(2, events.GetArrayLength());
    }

    [Fact]
    public async Task Export_AfterHydration_IncludesTheOnceColdDay()
    {
        await RunArchiveAsync();
        await _client.PostAsJsonAsync("/api/archive/hydrate",
            new { from = "2026-03-01T00:00:00Z", to = "2026-03-01T23:59:59Z" });
        await WaitForStatusAsync("2026-03-01", "hydrated");

        var response = await _client.GetAsync(
            "/api/events/export?from=2026-03-01T00:00:00Z&to=2026-07-13T00:00:00Z&format=json");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var events = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(3, events.GetArrayLength());
    }

    [Fact]
    public async Task ArchiveSettings_ShortRetentionAllowedWhenArchivingIsOff()
    {
        // CompressAfterDays = 0 disables archiving, so there is no delay to be shorter than
        var response = await _client.PutAsJsonAsync("/api/settings/archive",
            new { compressAfterDays = 0, hydrationKeepDays = 1, retentionDays = 7 });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private async Task WaitForStatusAsync(string day, string expected)
    {
        var url = $"/api/archive/hydrate/status?from={day}T00:00:00Z&to={day}T23:59:59Z";
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (true)
        {
            var status = await _client.GetFromJsonAsync<JsonElement>(url);
            var segment = status.GetProperty("segments").EnumerateArray()
                .SingleOrDefault(s => s.GetProperty("day").GetString() == day);
            if (segment.ValueKind == JsonValueKind.Object && segment.GetProperty("status").GetString() == expected)
            {
                return;
            }
            Assert.True(DateTimeOffset.UtcNow < deadline, $"segment {day} never reached status '{expected}'");
            await Task.Delay(50);
        }
    }

    [Fact]
    public async Task ArchiveSettings_RejectASizeCapTooSmallToBeUseful()
    {
        var response = await _client.PutAsJsonAsync("/api/settings/archive", new
        {
            compressAfterDays = 30,
            hydrationKeepDays = 1,
            retentionDays = 365,
            maxDatabaseBytes = 1024,
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    /// <summary>The field arrived after the other three. A client that does not send it must
    /// not switch off a ceiling someone set deliberately.</summary>
    [Fact]
    public async Task ArchiveSettings_OmittingTheSizeCap_KeepsTheStoredValue()
    {
        var cap = 128L * 1024 * 1024;
        Assert.Equal(HttpStatusCode.OK, (await _client.PutAsJsonAsync("/api/settings/archive", new
        {
            compressAfterDays = 30,
            hydrationKeepDays = 1,
            retentionDays = 365,
            maxDatabaseBytes = cap,
        })).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await _client.PutAsJsonAsync("/api/settings/archive", new
        {
            compressAfterDays = 45,
            hydrationKeepDays = 1,
            retentionDays = 365,
        })).StatusCode);

        var settings = await _client.GetFromJsonAsync<JsonElement>("/api/settings/archive");
        Assert.Equal(45, settings.GetProperty("compressAfterDays").GetInt32());
        Assert.Equal(cap, settings.GetProperty("maxDatabaseBytes").GetInt64());
    }

    /// <summary>Maintenance stands still on such a row, and the Settings page is where it gets repaired.</summary>
    [Fact]
    public async Task ArchiveSettings_AnInvalidStoredRow_CanBeReadAndRepaired()
    {
        await _factory.Services.GetRequiredService<ISettingsStore>()
            .SaveArchiveSettingsAsync(new ArchiveSettings { RetentionDays = 0 });

        var read = await _client.GetFromJsonAsync<JsonElement>("/api/settings/archive");
        Assert.Equal(0, read.GetProperty("retentionDays").GetInt32());

        var put = await _client.PutAsJsonAsync("/api/settings/archive",
            new { compressAfterDays = 90, hydrationKeepDays = 1, retentionDays = 180, maxDatabaseBytes = 0 });
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        var saved = await _client.GetFromJsonAsync<JsonElement>("/api/settings/archive");
        Assert.Equal(180, saved.GetProperty("retentionDays").GetInt32());
    }

    /// <summary>Day counts of 0 are what the page's question before a save takes for "nothing is deleted
    /// now". The defaults would look like a working server, and saving them would delete unasked.</summary>
    [Theory]
    [InlineData("{broken")]
    [InlineData("null")]
    public async Task ArchiveSettings_AnUnreadableStoredRow_ReadsAsInvalid_AndCanBeRepaired(string stored)
    {
        var settings = _factory.Services.GetRequiredService<ISettingsStore>();
        await settings.SaveArchiveSettingsAsync(new ArchiveSettings());
        using (var connection = _factory.Services.GetRequiredService<LogHarborDb>().OpenConnection())
        using (var damage = connection.CreateCommand())
        {
            damage.CommandText = "UPDATE settings SET value = @value WHERE key = 'archive';";
            damage.Parameters.AddWithValue("@value", stored);
            Assert.Equal(1, damage.ExecuteNonQuery());
        }

        var read = await _client.GetAsync("/api/settings/archive");
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        Assert.Equal(
            """{"compressAfterDays":0,"hydrationKeepDays":0,"retentionDays":0,"maxDatabaseBytes":0,"archivingEnabled":false,"sizeCapEnabled":false}""",
            await read.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync("/api/archive/forecast")).StatusCode);
        var refusal = await Record.ExceptionAsync(() => settings.GetMaintenanceSettingsAsync());
        Assert.Contains("stored archive settings cannot be read", refusal?.Message);

        // whatever ceiling was set is unknown, so "leave it alone" cannot be honoured
        var omitted = await _client.PutAsJsonAsync("/api/settings/archive",
            new { compressAfterDays = 90, hydrationKeepDays = 1, retentionDays = 180 });
        Assert.Equal(HttpStatusCode.BadRequest, omitted.StatusCode);
        var detail = (await omitted.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("detail").GetString();
        Assert.Contains("cannot be read", detail);
        Assert.Contains("maxDatabaseBytes", detail);
        await Assert.ThrowsAsync<InvalidOperationException>(() => settings.GetMaintenanceSettingsAsync());

        var put = await _client.PutAsJsonAsync("/api/settings/archive",
            new { compressAfterDays = 90, hydrationKeepDays = 1, retentionDays = 180, maxDatabaseBytes = 0 });
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        Assert.Equal(180, (await settings.GetMaintenanceSettingsAsync()).RetentionDays);
    }

    /// <summary>All zeros, but readable: no ceiling is known to be lost, so omitting it stays allowed.</summary>
    [Fact]
    public async Task ArchiveSettings_OmittingTheSizeCap_OverAReadableRowOfZeros_IsSaved()
    {
        await _factory.Services.GetRequiredService<ISettingsStore>().SaveArchiveSettingsAsync(
            new ArchiveSettings { CompressAfterDays = 0, HydrationKeepDays = 0, RetentionDays = 0 });

        var response = await _client.PutAsJsonAsync("/api/settings/archive",
            new { compressAfterDays = 90, hydrationKeepDays = 1, retentionDays = 365 });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    /// <summary>Keeping it would answer 200 to a save that leaves maintenance standing still.</summary>
    [Fact]
    public async Task ArchiveSettings_OmittingTheSizeCap_DoesNotKeepAnInvalidStoredOne()
    {
        await _factory.Services.GetRequiredService<ISettingsStore>()
            .SaveArchiveSettingsAsync(new ArchiveSettings { MaxDatabaseBytes = 1024 });

        var response = await _client.PutAsJsonAsync("/api/settings/archive",
            new { compressAfterDays = 90, hydrationKeepDays = 1, retentionDays = 365 });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var errors = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errors");
        Assert.Equal("maxDatabaseBytes", Assert.Single(errors.EnumerateObject()).Name);
    }

    [Fact]
    public async Task ArchiveSettings_OmittingTheSizeCap_SavesANegativeStoredOneAsOff()
    {
        await _factory.Services.GetRequiredService<ISettingsStore>()
            .SaveArchiveSettingsAsync(new ArchiveSettings { MaxDatabaseBytes = -1 });

        var response = await _client.PutAsJsonAsync("/api/settings/archive",
            new { compressAfterDays = 90, hydrationKeepDays = 1, retentionDays = 365 });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var saved = await _client.GetFromJsonAsync<JsonElement>("/api/settings/archive");
        Assert.Equal(0, saved.GetProperty("maxDatabaseBytes").GetInt64());
    }

    [Fact]
    public async Task ArchiveSettings_AnExplicitNegativeSizeCap_Returns400()
    {
        var response = await _client.PutAsJsonAsync("/api/settings/archive",
            new { compressAfterDays = 90, hydrationKeepDays = 1, retentionDays = 365, maxDatabaseBytes = -1 });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Forecast_WithoutHistory_SaysItIsStillMeasuring()
    {
        var forecast = await _client.GetFromJsonAsync<JsonElement>("/api/archive/forecast");

        Assert.Equal("measuring", forecast.GetProperty("status").GetString());
        Assert.Equal(0, forecast.GetProperty("sampleCount").GetInt32());
        Assert.True(forecast.GetProperty("databaseBytes").GetInt64() > 0);
        Assert.Equal(JsonValueKind.Null, forecast.GetProperty("dailyGrowthBytes").ValueKind);
    }

    [Fact]
    public async Task Forecast_ReadsTheRecordedSizes_AndCountsDownToTheCeiling()
    {
        var sizes = _factory.Services.GetRequiredService<IDatabaseSizeStore>();
        var now = DateTimeOffset.UtcNow;
        for (var hoursAgo = 24; hoursAgo >= 0; hoursAgo--)
        {
            await sizes.RecordAsync((100 - hoursAgo) * 1024L * 1024, now.AddHours(-hoursAgo));
        }
        await _client.PutAsJsonAsync("/api/settings/archive", new
        {
            compressAfterDays = 30, hydrationKeepDays = 1, retentionDays = 365,
            maxDatabaseBytes = 1024L * 1024 * 1024,
        });

        var forecast = await _client.GetFromJsonAsync<JsonElement>("/api/archive/forecast");

        Assert.Equal("growing", forecast.GetProperty("status").GetString());
        Assert.Equal(25, forecast.GetProperty("sampleCount").GetInt32());
        Assert.Equal(24 * 1024L * 1024, forecast.GetProperty("dailyGrowthBytes").GetInt64());
        Assert.True(forecast.GetProperty("daysUntilFull").GetDouble() > 0);
    }

    [Fact]
    public async Task Forecast_DoesNotRecordAReadingOfItsOwn()
    {
        await _client.GetFromJsonAsync<JsonElement>("/api/archive/forecast");
        await _client.GetFromJsonAsync<JsonElement>("/api/archive/forecast");

        var sizes = _factory.Services.GetRequiredService<IDatabaseSizeStore>();
        Assert.Empty(await sizes.ListSinceAsync(DateTimeOffset.UtcNow.AddDays(-30)));
    }

    [Fact]
    public async Task ArchiveSettings_SizeCapCanBeDisabledExplicitly()
    {
        await _client.PutAsJsonAsync("/api/settings/archive", new
        {
            compressAfterDays = 30, hydrationKeepDays = 1, retentionDays = 365,
            maxDatabaseBytes = 128L * 1024 * 1024,
        });

        Assert.Equal(HttpStatusCode.OK, (await _client.PutAsJsonAsync("/api/settings/archive", new
        {
            compressAfterDays = 30, hydrationKeepDays = 1, retentionDays = 365, maxDatabaseBytes = 0,
        })).StatusCode);

        var settings = await _client.GetFromJsonAsync<JsonElement>("/api/settings/archive");
        Assert.Equal(0, settings.GetProperty("maxDatabaseBytes").GetInt64());
    }
}
