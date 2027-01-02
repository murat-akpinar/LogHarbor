using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using LogHarbor.Api.Endpoints;
using LogHarbor.Core.Archiving;
using LogHarbor.Core.Events;
using LogHarbor.Core.Storage;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LogHarbor.Tests.Api;

public sealed class BackupEndpointsTests : IDisposable
{
    private readonly LogHarborApiFactory _factory = new();

    private HttpClient NewClient() =>
        _factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });

    public void Dispose() => _factory.Dispose();

    private static async Task LoginAsync(HttpClient client, string username, string password)
    {
        var response = await client.PostAsJsonAsync("/api/auth/login", new { username, password });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private static async Task IngestOneEventAsync(HttpClient client)
    {
        var keyResponse = await client.PostAsJsonAsync("/api/apikeys", new { title = "backup" });
        var token = (await keyResponse.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString()!;
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/events/raw")
        {
            Content = new StringContent(
                """{"@t":"2026-07-13T10:00:00Z","@m":"backup me"}""",
                Encoding.UTF8, "application/vnd.serilog.clef"),
        };
        request.Headers.Add("X-LogHarbor-ApiKey", token);
        Assert.Equal(HttpStatusCode.Created, (await client.SendAsync(request)).StatusCode);
    }

    private static async Task<ZipArchive> DownloadBackupAsync(HttpClient client)
    {
        var backup = await client.GetAsync("/api/admin/backup");
        Assert.Equal(HttpStatusCode.OK, backup.StatusCode);
        Assert.Contains("logharbor-backup-", backup.Content.Headers.ContentDisposition?.FileName);
        Assert.EndsWith(".zip", backup.Content.Headers.ContentDisposition?.FileName);
        return new ZipArchive(new MemoryStream(await backup.Content.ReadAsByteArrayAsync()));
    }

    private static async Task<byte[]> ReadEntryAsync(ZipArchive zip, string name)
    {
        var entry = zip.GetEntry(name);
        Assert.NotNull(entry);
        using var buffer = new MemoryStream();
        await using (var content = entry!.Open())
        {
            await content.CopyToAsync(buffer);
        }
        return buffer.ToArray();
    }

    [Fact]
    public async Task Backup_ContainsADatabaseSqliteCanOpen()
    {
        var client = NewClient();
        await IngestOneEventAsync(client);

        using var zip = await DownloadBackupAsync(client);
        var database = await ReadEntryAsync(zip, "logharbor.db");

        Assert.Equal("SQLite format 3\0"u8.ToArray(), database.Take(16).ToArray());

        var restoredPath = Path.Combine(Path.GetTempPath(), $"logharbor-restore-{Guid.NewGuid():N}.db");
        await File.WriteAllBytesAsync(restoredPath, database);
        try
        {
            await using var connection = new SqliteConnection(
                $"Data Source={restoredPath};Mode=ReadOnly;Pooling=False");
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM events";
            Assert.Equal(1L, (long)command.ExecuteScalar()!);
        }
        finally
        {
            File.Delete(restoredPath);
        }
    }

    /// <summary>The regression this format exists for: the database only stores segment file
    /// names, so a backup without the files restores an instance that lists days it cannot
    /// produce — and says nothing about it.</summary>
    [Fact]
    public async Task Backup_ContainsTheArchiveSegments_NotJustTheDatabase()
    {
        var client = NewClient();
        var events = _factory.Services.GetRequiredService<IEventStore>();
        await events.WriteBatchAsync(
        [
            new Event(0, "2026-03-01T10:00:00.0000000Z", "Error", "archived error", null, null, null,
                "2026-03-01T10:00:01.0000000Z"),
        ]);
        var segments = await _factory.Services.GetRequiredService<Archiver>()
            .RunArchiveAsync(new DateTimeOffset(2026, 7, 13, 12, 0, 0, TimeSpan.Zero));
        var segment = Assert.Single(segments);

        using var zip = await DownloadBackupAsync(client);

        var archived = await ReadEntryAsync(zip, $"archive/{segment.FilePath}");
        Assert.Equal(segment.SizeBytes, archived.Length);
    }

    [Fact]
    public async Task Backup_HoldsOnlyTheDatabase_WhenNothingHasBeenArchived()
    {
        var client = NewClient();
        await IngestOneEventAsync(client);

        using var zip = await DownloadBackupAsync(client);

        Assert.Equal(["logharbor.db"], zip.Entries.Select(entry => entry.FullName));
    }

    [Fact]
    public async Task Backup_IsAdminOnly_EvenThoughItIsAGet()
    {
        var admin = NewClient();
        Assert.Equal(HttpStatusCode.Created, (await admin.PostAsJsonAsync(
            "/api/users", new { username = "alice", password = "password123", role = "admin" })).StatusCode);
        await LoginAsync(admin, "alice", "password123");
        Assert.Equal(HttpStatusCode.Created, (await admin.PostAsJsonAsync(
            "/api/users", new { username = "bob", password = "password123", role = "viewer" })).StatusCode);

        var viewer = NewClient();
        await LoginAsync(viewer, "bob", "password123");

        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync("/api/admin/backup")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/api/admin/backup")).StatusCode);
    }

    [Fact]
    public async Task Backup_RequiresASession_OnceAuthIsEnabled()
    {
        var bootstrap = NewClient();
        Assert.Equal(HttpStatusCode.Created, (await bootstrap.PostAsJsonAsync(
            "/api/users", new { username = "alice", password = "password123", role = "admin" })).StatusCode);

        var anonymous = NewClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/admin/backup")).StatusCode);
    }

    /// <summary>Each backup is a copy of the whole database on disk until its download ends, so a
    /// page that keeps asking for one could fill the volume.</summary>
    [Fact]
    public async Task Backup_IsRefused_WhileAnotherIsStillDownloading()
    {
        var client = NewClient();
        await AddSegmentTooLargeToBufferAsync();

        using (var first = await client.GetAsync("/api/admin/backup", HttpCompletionOption.ResponseHeadersRead))
        {
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);

            using var second = await client.GetAsync("/api/admin/backup", HttpCompletionOption.ResponseHeadersRead);

            Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
            Assert.Equal("application/problem+json", second.Content.Headers.ContentType?.MediaType);
        }

        // the first download was abandoned half way; that must not lock backups out for good
        await AssertBackupBecomesAvailableAsync(client);
    }

    /// <summary>Retention may delete a segment after the backup has listed it. A dangling link behaves the
    /// same way on every run: the listing has it, and opening it finds no file.</summary>
    [Fact]
    public async Task Backup_LeavesOutASegmentDeletedMeanwhile_AndKeepsTheOthers()
    {
        var logs = new CapturingLoggerProvider();
        _factory.Services.GetRequiredService<ILoggerFactory>().AddProvider(logs);
        var client = NewClient();
        Directory.CreateDirectory(_factory.ArchivePath);
        var deleted = Path.Combine(_factory.ArchivePath, "events-2026-01-01.jsonl.br");
        File.CreateSymbolicLink(deleted, deleted + ".missing");
        Assert.Contains(deleted, Directory.EnumerateFiles(_factory.ArchivePath, "*.br"));
        Assert.Throws<FileNotFoundException>(() => File.OpenRead(deleted));
        await File.WriteAllTextAsync(Path.Combine(_factory.ArchivePath, "events-2026-01-02.jsonl.br"), "kept");

        using var zip = await DownloadBackupAsync(client);

        // the exact list: an empty entry for the deleted day would restore as a damaged segment
        Assert.Equal(
            ["archive/events-2026-01-02.jsonl.br", "logharbor.db"],
            zip.Entries.Select(entry => entry.FullName).Order(StringComparer.Ordinal));
        Assert.Equal("kept"u8.ToArray(), await ReadEntryAsync(zip, "archive/events-2026-01-02.jsonl.br"));
        Assert.Contains(logs.Messages, message =>
            message.Contains("events-2026-01-01.jsonl.br", StringComparison.Ordinal)
            && message.Contains("left out", StringComparison.Ordinal));
    }

    /// <summary>An archive volume that is not mounted leaves no folder or an empty one. A backup of the
    /// database alone would then pass for a complete one.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Backup_Fails_WhenSegmentsAreListedButNoneOfTheirFilesIsThere(bool emptyFolder)
    {
        var logs = new CapturingLoggerProvider();
        _factory.Services.GetRequiredService<ILoggerFactory>().AddProvider(logs);
        var earlierZip = await PathOfARunningBackupAsync(_factory);
        var client = NewClient();
        await ArchiveDaysAsync("2026-03-01");
        Directory.Delete(_factory.ArchivePath, recursive: true);
        if (emptyFolder)
        {
            Directory.CreateDirectory(_factory.ArchivePath);
        }

        using var response = await client.GetAsync("/api/admin/backup");

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("archive folder is missing", body, StringComparison.Ordinal);
        Assert.DoesNotContain(_factory.ArchivePath, body, StringComparison.Ordinal);
        Assert.Contains(logs.Entries, entry => entry.Level == LogLevel.Error
            && entry.Message.Contains(_factory.ArchivePath, StringComparison.Ordinal));
        Assert.Empty(TempFilesOfTheServerThatMade(earlierZip));

        // the folder is back, and the failed backup must not have kept the turn
        await File.WriteAllTextAsync(
            Path.Combine(Directory.CreateDirectory(_factory.ArchivePath).FullName, "events-2026-03-01.jsonl.br"), "back");
        await AssertBackupBecomesAvailableAsync(client);
    }

    private const string CheckPath = "/api/admin/backup/check";

    [Fact]
    public async Task Check_SaysThatABackupCanStart_AndStartsNone()
    {
        var client = NewClient();
        await ArchiveDaysAsync("2026-03-01");

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(CheckPath)).StatusCode);

        // a check that took the turn would refuse the download it is asked for
        using var zip = await DownloadBackupAsync(client);
    }

    [Fact]
    public async Task Check_IsRefused_WhileABackupIsDownloading()
    {
        var client = NewClient();
        await AddSegmentTooLargeToBufferAsync();
        using var running = await client.GetAsync("/api/admin/backup", HttpCompletionOption.ResponseHeadersRead);

        using var check = await client.GetAsync(CheckPath);

        Assert.Equal(HttpStatusCode.Conflict, check.StatusCode);
        Assert.Contains("Another backup", await check.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Check_Fails_WhenNoneOfTheListedSegmentsHasItsFile()
    {
        var logs = new CapturingLoggerProvider();
        _factory.Services.GetRequiredService<ILoggerFactory>().AddProvider(logs);
        var client = NewClient();
        await ArchiveDaysAsync("2026-03-01");
        Directory.Delete(_factory.ArchivePath, recursive: true);

        using var check = await client.GetAsync(CheckPath);

        Assert.Equal(HttpStatusCode.InternalServerError, check.StatusCode);
        var body = await check.Content.ReadAsStringAsync();
        Assert.Contains("archive folder is missing", body, StringComparison.Ordinal);
        Assert.DoesNotContain(_factory.ArchivePath, body, StringComparison.Ordinal);
        Assert.Contains(logs.Entries, entry => entry.Level == LogLevel.Error
            && entry.Message.Contains(_factory.ArchivePath, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Check_Fails_WhenTheTempDirectoryHasNoRoomForTheCopies()
    {
        var client = NewClient();
        await ArchiveDaysAsync("2026-03-01");
        await using (var connection = _factory.Services.GetRequiredService<LogHarborDb>().OpenConnection())
        {
            using var command = connection.CreateCommand();
            // 4 EB: more than any disk the tests run on has free
            command.CommandText = "UPDATE archive_segments SET size_bytes = 4000000000000000000;";
            Assert.Equal(1, command.ExecuteNonQuery());
        }

        using var check = await client.GetAsync(CheckPath);

        Assert.Equal(HttpStatusCode.InsufficientStorage, check.StatusCode);
        Assert.Contains("free space", await check.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Check_IsAdminOnly()
    {
        var admin = NewClient();
        Assert.Equal(HttpStatusCode.Created, (await admin.PostAsJsonAsync(
            "/api/users", new { username = "alice", password = "password123", role = "admin" })).StatusCode);
        await LoginAsync(admin, "alice", "password123");
        Assert.Equal(HttpStatusCode.Created, (await admin.PostAsJsonAsync(
            "/api/users", new { username = "bob", password = "password123", role = "viewer" })).StatusCode);
        var viewer = NewClient();
        await LoginAsync(viewer, "bob", "password123");

        Assert.Equal(HttpStatusCode.Unauthorized, (await NewClient().GetAsync(CheckPath)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync(CheckPath)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync(CheckPath)).StatusCode);
    }

    [Fact]
    public async Task Backup_Succeeds_WhenNothingWasArchivedAndThereIsNoFolder()
    {
        var client = NewClient();
        Assert.False(Directory.Exists(_factory.ArchivePath));

        using var zip = await DownloadBackupAsync(client);

        Assert.Equal(["logharbor.db"], zip.Entries.Select(entry => entry.FullName));
    }

    [Fact]
    public async Task Backup_WarnsHowManyListedSegmentsItLacks_WhenOnlySomeFilesAreMissing()
    {
        var logs = new CapturingLoggerProvider();
        _factory.Services.GetRequiredService<ILoggerFactory>().AddProvider(logs);
        var client = NewClient();
        await ArchiveDaysAsync("2026-03-01", "2026-03-02");
        File.Delete(Path.Combine(_factory.ArchivePath, "events-2026-03-01.jsonl.br"));

        using var zip = await DownloadBackupAsync(client);

        Assert.Equal(
            ["archive/events-2026-03-02.jsonl.br", "logharbor.db"],
            zip.Entries.Select(entry => entry.FullName).Order(StringComparer.Ordinal));
        Assert.Contains(logs.Entries, entry => entry.Level == LogLevel.Warning
            && entry.Message.Contains("1 of 2 archive segments", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Backup_WorksAgain_AfterOneFailed()
    {
        var client = NewClient();
        Directory.CreateDirectory(_factory.ArchivePath);
        var broken = Path.Combine(_factory.ArchivePath, "events-2026-01-01.jsonl.br");
        // a link to itself: there, but it cannot be opened, not even by root
        File.CreateSymbolicLink(broken, broken);
        Assert.Equal(HttpStatusCode.InternalServerError, (await client.GetAsync("/api/admin/backup")).StatusCode);

        File.Delete(broken);

        await AssertBackupBecomesAvailableAsync(client);
    }

    /// <summary>A killed process cleans nothing up, and each file left behind is as large as the
    /// database, so the next start has to.</summary>
    [Fact]
    public async Task Start_DeletesWhatAKilledBackupLeftBehind()
    {
        var zip = await PathOfARunningBackupAsync(_factory);
        var snapshot = SnapshotPathFor(zip);
        _factory.Dispose();
        try
        {
            await File.WriteAllTextAsync(zip, "half a zip");
            await File.WriteAllTextAsync(snapshot, "half a database");

            using var restarted = new LogHarborApiFactory(databasePath: _factory.DatabasePath);
            restarted.CreateClient();

            Assert.False(File.Exists(zip), "the zip is still there after a restart");
            Assert.False(File.Exists(snapshot), "the snapshot is still there after a restart");
        }
        finally
        {
            File.Delete(zip);
            File.Delete(snapshot);
        }
    }

    /// <summary>The temp directory can be the data volume or shared by two servers: a backup the
    /// admin downloaded and another server's running one have to survive a start.</summary>
    [Fact]
    public async Task Start_KeepsDownloadedBackups_AndThoseOfAnotherServer()
    {
        var anotherServers = await PathOfARunningBackupAsync(_factory);
        var anotherServersSnapshot = SnapshotPathFor(anotherServers);
        _factory.Dispose();
        var downloaded = Path.Combine(Path.GetTempPath(), $"logharbor-backup-{DateTime.UtcNow:yyyyMMdd-HHmmss}.zip");
        try
        {
            await File.WriteAllTextAsync(anotherServers, "in use");
            await File.WriteAllTextAsync(anotherServersSnapshot, "in use");
            await File.WriteAllTextAsync(downloaded, "precious");

            using var started = new LogHarborApiFactory();
            started.CreateClient();

            Assert.True(File.Exists(anotherServers), "deleted a backup of another server");
            Assert.True(File.Exists(anotherServersSnapshot), "deleted a snapshot of another server");
            Assert.True(File.Exists(downloaded), "deleted a backup the admin had downloaded");
        }
        finally
        {
            File.Delete(anotherServers);
            File.Delete(anotherServersSnapshot);
            File.Delete(downloaded);
        }
    }

    /// <summary>Before, a missing temp directory only broke the backup itself.</summary>
    [Fact]
    public void Cleanup_DoesNotStopTheStart_WhenTheTempDirectoryCannotBeListed()
    {
        var missing = Path.Combine(Path.GetTempPath(), $"logharbor-missing-{Guid.NewGuid():N}");
        var db = _factory.Services.GetRequiredService<LogHarborDb>();

        var failure = Record.Exception(() => BackupEndpoints.DeleteLeftovers(db, missing, NullLogger.Instance));

        Assert.Null(failure);
    }

    /// <summary>In a shared temp directory anyone can name a file, and the name goes to the log: only
    /// names this server could have made are handled, so no escape sequence gets there.</summary>
    [Fact]
    public async Task Cleanup_IgnoresANameThisServerWouldNotGive()
    {
        var zip = Path.GetFileName(await PathOfARunningBackupAsync(_factory));
        var db = _factory.Services.GetRequiredService<LogHarborDb>();
        var directory = Directory.CreateTempSubdirectory("logharbor-cleanup-");
        try
        {
            var own = Path.Combine(directory.FullName, zip);
            var forged = Path.Combine(directory.FullName, zip[..^"0.zip".Length] + "\u001b[2J.zip");
            await File.WriteAllTextAsync(own, "left behind");
            await File.WriteAllTextAsync(forged, "forged");

            BackupEndpoints.DeleteLeftovers(db, directory.FullName, NullLogger.Instance);

            Assert.False(File.Exists(own), "did not delete this server's own leftover");
            Assert.True(File.Exists(forged), "handled a file with a forged name");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    /// <summary>Where this server keeps its zip during a download. Other tests share the temp
    /// directory, so the zip is recognised by a segment only this server has.</summary>
    private static async Task<string> PathOfARunningBackupAsync(LogHarborApiFactory factory)
    {
        var client = factory.CreateClient();
        var segment = $"events-{Guid.NewGuid():N}.jsonl.br";
        Directory.CreateDirectory(factory.ArchivePath);
        // too large for the test server's response buffer, so the download stays open
        await File.WriteAllBytesAsync(Path.Combine(factory.ArchivePath, segment), new byte[8 * 1024 * 1024]);

        using var download = await client.GetAsync("/api/admin/backup", HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);
        var zip = Assert.Single(
            Directory.GetFiles(Path.GetTempPath(), "logharbor-backup-*.zip"), path => HasEntry(path, $"archive/{segment}"));

        // the server deletes it just after the download is abandoned; a caller that puts a file
        // there sooner would lose it to that, not to the cleanup under test
        download.Dispose();
        for (var attempt = 0; attempt < 100 && File.Exists(zip); attempt++)
        {
            await Task.Delay(50);
        }
        Assert.False(File.Exists(zip), "the abandoned download kept its zip");
        return zip;
    }

    private async Task ArchiveDaysAsync(params string[] days)
    {
        await _factory.Services.GetRequiredService<IEventStore>().WriteBatchAsync(
            [.. days.Select(day => new Event(0, $"{day}T10:00:00.0000000Z", "Error", "archived error", null, null, null,
                $"{day}T10:00:01.0000000Z"))]);
        var segments = await _factory.Services.GetRequiredService<Archiver>()
            .RunArchiveAsync(new DateTimeOffset(2026, 7, 13, 12, 0, 0, TimeSpan.Zero));
        Assert.Equal(days.Length, segments.Count);
    }

    /// <summary>Snapshots and zips, side files included. Names differ per server, so other tests' files don't count.</summary>
    private static string[] TempFilesOfTheServerThatMade(string zipPath)
    {
        var zipPrefix = Path.GetFileName(zipPath)[..^$"{Guid.Empty:N}.zip".Length];
        var snapshotPrefix = zipPrefix.Replace("logharbor-backup-", "logharbor-snapshot-");
        return [.. Directory.GetFiles(Path.GetTempPath(), zipPrefix + "*"),
            .. Directory.GetFiles(Path.GetTempPath(), snapshotPrefix + "*")];
    }

    private static string SnapshotPathFor(string zipPath) =>
        Path.ChangeExtension(zipPath.Replace("logharbor-backup-", "logharbor-snapshot-"), ".db");

    private static bool HasEntry(string zipPath, string entryName)
    {
        try
        {
            using var zip = ZipFile.OpenRead(zipPath);
            return zip.GetEntry(entryName) is not null;
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException)
        {
            // another test's zip: still being written, or gone since the listing
            return false;
        }
    }

    /// <summary>Larger than the test server's response buffer, so the download stays open until it is read.</summary>
    private async Task AddSegmentTooLargeToBufferAsync()
    {
        Directory.CreateDirectory(_factory.ArchivePath);
        await File.WriteAllBytesAsync(
            Path.Combine(_factory.ArchivePath, "events-2026-01-01.jsonl.br"), new byte[8 * 1024 * 1024]);
    }

    /// <summary>The server lets go just after the client sees the end of the response, hence the retries.</summary>
    private static async Task AssertBackupBecomesAvailableAsync(HttpClient client)
    {
        var status = HttpStatusCode.Conflict;
        for (var attempt = 0; attempt < 100 && status == HttpStatusCode.Conflict; attempt++)
        {
            await Task.Delay(50);
            using var response = await client.GetAsync("/api/admin/backup");
            status = response.StatusCode;
        }
        Assert.Equal(HttpStatusCode.OK, status);
    }
}
