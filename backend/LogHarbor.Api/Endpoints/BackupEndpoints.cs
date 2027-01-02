using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using LogHarbor.Core.Archiving;
using LogHarbor.Core.Storage;
using Microsoft.Data.Sqlite;

namespace LogHarbor.Api.Endpoints;

public static class BackupEndpoints
{
    public const string DatabaseEntryName = "logharbor.db";
    public const string ArchiveEntryPrefix = "archive/";

    public static void MapBackup(this IEndpointRouteBuilder app)
    {
        // One zip holding everything a running instance needs: the SQLite file plus the archive
        // segments. The database alone is NOT a complete backup once archiving has run — segments
        // hold the compressed history and the database only stores their file names, so restoring
        // the .db by itself yields an instance that lists days it can no longer produce.
        //
        // One at a time, download included: each is a copy of the whole database in the temp
        // directory until its download ends, so overlapping requests could fill the disk. A page of
        // another application on this host can send them with the admin's cookie (an <img> is enough).
        var turn = new SemaphoreSlim(1, 1);
        app.MapGet("/api/admin/backup", async (
            HttpContext context, LogHarborDb db, Archiver archiver, ILoggerFactory loggerFactory,
            CancellationToken cancellationToken) =>
        {
            if (!turn.Wait(0, CancellationToken.None))
            {
                return AlreadyRunning();
            }
            try
            {
                // sent from here, not returned, so the turn lasts until the zip is off the disk
                var download = await CreateBackupAsync(
                    db, archiver, loggerFactory.CreateLogger("LogHarbor.Backup"), cancellationToken);
                await download.ExecuteAsync(context);
                return Results.Empty;
            }
            finally
            {
                turn.Release();
            }
        });

        // The Settings page asks this first: the browser saves the download by itself and does not say
        // why one was refused. It only looks. The download still has to get the turn, and can still fail.
        app.MapGet("/api/admin/backup/check", async (
            LogHarborDb db, IArchiveStore archive, Archiver archiver, ILoggerFactory loggerFactory,
            CancellationToken cancellationToken) =>
        {
            if (turn.CurrentCount == 0)
            {
                return AlreadyRunning();
            }
            return await FindObstacleAsync(
                    db, archive, archiver, loggerFactory.CreateLogger("LogHarbor.Backup"), cancellationToken)
                ?? Results.Ok(new { canStart = true });
        });
    }

    private static IResult AlreadyRunning() =>
        Results.Problem(statusCode: StatusCodes.Status409Conflict,
            title: "Backup already running",
            detail: "Another backup is being prepared or downloaded. Try again when it has finished.");

    private static IResult ArchiveMissing() =>
        Results.Problem(statusCode: StatusCodes.Status500InternalServerError,
            title: "Backup failed",
            detail: "The archive folder is missing or has none of the archived days the database lists. "
                + "Check that its volume is mounted, then try again. The server log has the path.");

    private static void LogArchiveMissing(ILogger logger, string archiveDirectory, int listed) =>
        logger.LogError(
            "Backup failed: the archive folder {Directory} is missing or has none of the {Listed} archive segments "
            + "the database lists. Is its volume mounted?", archiveDirectory, listed);

    /// <summary>What would make a backup fail now, as far as it can be told without making one.</summary>
    private static async Task<IResult?> FindObstacleAsync(
        LogHarborDb db, IArchiveStore archive, Archiver archiver, ILogger logger, CancellationToken cancellationToken)
    {
        var listed = await archive.ListAsync(cancellationToken);
        var present = listed.Where(segment => File.Exists(archiver.SegmentPathOf(segment.FilePath))).ToList();
        if (listed.Count > 0 && present.Count == 0)
        {
            LogArchiveMissing(logger, archiver.ArchiveDirectory, listed.Count);
            return ArchiveMissing();
        }

        // the snapshot and the zip with the segments are on disk together. What the database takes up in
        // the zip is not known before, so this is the least a backup needs
        var needed = await GetUsedBytesAsync(db, cancellationToken) + present.Sum(segment => segment.SizeBytes);
        var free = new DriveInfo(Path.GetTempPath()).AvailableFreeSpace;
        return free >= needed
            ? null
            : Results.Problem(statusCode: StatusCodes.Status507InsufficientStorage,
                title: "Not enough disk space",
                detail: "The server's temp directory does not have enough free space for a backup: it needs at least "
                    + $"{ToMegabytes(needed)} MB and has {ToMegabytes(free)} MB.");
    }

    private static long ToMegabytes(long bytes) => bytes / (1024 * 1024);

    /// <summary>Without the free pages, which the snapshot leaves out: after archiving they can be most of the file.</summary>
    private static async Task<long> GetUsedBytesAsync(LogHarborDb db, CancellationToken cancellationToken)
    {
        await using var connection = db.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT (page_count - freelist_count) * page_size FROM pragma_page_count, pragma_freelist_count, pragma_page_size;";
        return (long)(await command.ExecuteScalarAsync(cancellationToken) ?? 0L);
    }

    /// <summary>Called once at startup, before any backup can run: a process killed during one leaves
    /// copies as large as the database, and with TMPDIR on the data volume no restart clears them.</summary>
    public static void DeleteLeftovers(LogHarborDb db, string tempDirectory, ILogger logger)
    {
        // anyone can name a file in a shared temp directory, and the name goes to the log
        var ownName = new Regex(
            $"^({SnapshotPrefix(db)}|{ZipPrefix(db)})[0-9a-f]{{32}}\\.(db|db-journal|zip)\\z", RegexOptions.CultureInvariant);
        try
        {
            foreach (var path in Directory.GetFiles(tempDirectory, "logharbor-*"))
            {
                if (ownName.IsMatch(Path.GetFileName(path)))
                {
                    DeleteLeftover(path, logger);
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // wasted disk space is no reason to refuse to start
            logger.LogWarning(exception, "Could not look for files left by an interrupted backup");
        }
    }

    private static void DeleteLeftover(string path, ILogger logger)
    {
        try
        {
            File.Delete(path);
            logger.LogInformation("Deleted {File}, left by an interrupted backup", path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // the others may still be deletable
            logger.LogWarning(exception, "Could not delete {File}, left by an interrupted backup", path);
        }
    }

    private static string SnapshotPrefix(LogHarborDb db) => $"logharbor-snapshot-{DatabaseId(db)}-";

    private static string ZipPrefix(LogHarborDb db) => $"logharbor-backup-{DatabaseId(db)}-";

    /// <summary>Marks a temp file as this server's own. The temp directory may hold another server's
    /// running backup, or a downloaded one waiting to be restored, and those are not ours to delete.</summary>
    private static string DatabaseId(LogHarborDb db) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(db.DatabasePath)))[..16];

    private static async Task<IResult> CreateBackupAsync(
        LogHarborDb db, Archiver archiver, ILogger logger, CancellationToken cancellationToken)
    {
        var snapshotPath = Path.Combine(Path.GetTempPath(), $"{SnapshotPrefix(db)}{Guid.NewGuid():N}.db");
        var zipPath = Path.Combine(Path.GetTempPath(), $"{ZipPrefix(db)}{Guid.NewGuid():N}.zip");
        bool hasArchives;
        try
        {
            await SnapshotDatabaseAsync(db, snapshotPath, cancellationToken);
            // Snapshot first, segments second: a day archived in between lands in the zip
            // without a row referring to it, which restores harmlessly. The other order
            // would produce the failure this whole endpoint exists to prevent.
            var listed = await ReadListedSegmentsAsync(snapshotPath, cancellationToken);
            hasArchives = WriteZip(snapshotPath, listed, archiver.ArchiveDirectory, zipPath, logger);
        }
        catch
        {
            Delete(snapshotPath);
            Delete(zipPath);
            throw;
        }
        Delete(snapshotPath);
        if (!hasArchives)
        {
            Delete(zipPath);
            return ArchiveMissing();
        }

        // DeleteOnClose: the zip removes itself when the download completes or aborts
        var stream = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 64 * 1024,
            FileOptions.DeleteOnClose | FileOptions.Asynchronous | FileOptions.SequentialScan);
        return Results.Stream(stream, "application/zip",
            $"logharbor-backup-{DateTime.UtcNow:yyyyMMdd-HHmmss}.zip");
    }

    /// <summary>VACUUM INTO is SQLite's supported online snapshot: consistent while writes
    /// continue, WAL folded in, output compacted. It refuses to overwrite, hence the guid.</summary>
    private static async Task SnapshotDatabaseAsync(
        LogHarborDb db, string snapshotPath, CancellationToken cancellationToken)
    {
        await using var connection = db.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "VACUUM INTO $path";
        command.Parameters.AddWithValue("$path", snapshotPath);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>The file names of the archived days. Read from the snapshot, not the live database, which
    /// may have archived another day since. Not pooled: a pool would keep the deleted file open.</summary>
    private static async Task<HashSet<string>> ReadListedSegmentsAsync(
        string snapshotPath, CancellationToken cancellationToken)
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = snapshotPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        }.ToString();
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT file_path FROM archive_segments;";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var names = new HashSet<string>(StringComparer.Ordinal);
        while (await reader.ReadAsync(cancellationToken))
        {
            names.Add(Path.GetFileName(reader.GetString(0)));
        }
        return names;
    }

    /// <summary>False when segments are listed and none of their files is there: an archive volume that is
    /// not mounted, and a zip that would pass for a complete backup.</summary>
    private static bool WriteZip(
        string snapshotPath, HashSet<string> listed, string archiveDirectory, string zipPath, ILogger logger)
    {
        using var file = new FileStream(zipPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var zip = new ZipArchive(file, ZipArchiveMode.Create);

        zip.CreateEntryFromFile(snapshotPath, DatabaseEntryName, CompressionLevel.Optimal);

        var missing = new HashSet<string>(listed, listed.Comparer);
        var segments = Directory.Exists(archiveDirectory) ? Directory.EnumerateFiles(archiveDirectory, "*.br") : [];
        foreach (var segment in segments)
        {
            var name = Path.GetFileName(segment);
            try
            {
                // segments are already Brotli-compressed; deflating them again only costs CPU
                zip.CreateEntryFromFile(segment, ArchiveEntryPrefix + name, CompressionLevel.NoCompression);
                missing.Remove(name);
            }
            catch (FileNotFoundException)
            {
                // retention deleted it after it was listed. Any other error still fails the backup: one
                // that lacks a segment the server has is worse than none
                logger.LogWarning(
                    "Archive file {File} was deleted while the backup was being made and is left out of it", name);
            }
        }

        if (missing.Count == 0)
        {
            return true;
        }
        if (missing.Count == listed.Count)
        {
            LogArchiveMissing(logger, archiveDirectory, listed.Count);
            return false;
        }
        logger.LogWarning(
            "The backup lacks the files of {Missing} of {Listed} archive segments the database lists",
            missing.Count, listed.Count);
        return true;
    }

    private static void Delete(string path)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }
}
