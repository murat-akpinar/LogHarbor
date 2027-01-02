# LogHarbor Archiving & Compression

Tiered storage to prevent database bloat. Old events are compressed to disk
and transparently extracted on demand.

--- TIERS ---

Hot:      recent events in the main SQLite db, instantly queryable
Cold:     events older than CompressAfterDays, Brotli-compressed daily segments on disk
Hydrated: cold segments temporarily extracted into a cache table for reading

--- LIFECYCLE ---

[hot events] --after CompressAfterDays--> [daily .clef.br segment] --after RetentionDays--> deleted

MaxDatabaseBytes is the brake behind all three. They are time policies, and time is the wrong
unit for a disk: doubling the ingest rate fills the volume long before RetentionDays elapses,
and the configuration that was right last month is wrong this month. Over the ceiling, the
oldest days in the database are dropped whatever their age — hot rows and spans together —
until the file fits. Archived days are kept: their files are not part of the size being
measured, so deleting them would not bring the database under the ceiling. RetentionDays
removes those. It runs on the scheduler's HOURLY tick, not the daily one, because a
volume filling up cannot wait until tomorrow. 0 disables it, which is the default: a setting
that deletes history should not arrive unannounced.

Extracted days go before any of that. They sit in the same file but only duplicate segments that
stay on disk, so over the ceiling all of them return to cold, however recently they were read,
and a day is dropped only if the file still does not fit. A day that is still being extracted returns to
cold too, and its extraction stops. An extraction near the ceiling can therefore be undone within the
hour; extract the day again or raise the ceiling.

Days already past CompressAfterDays go next: they are archived on the spot instead of waiting for
the daily job, and a day is dropped only if the file still does not fit. If archiving
fails, the log names the days that were tried (at most ten) and the reasons, and the ceiling still holds, so the
oldest day can then be lost uncompressed.

Rows whose date is not a real one (2026-13-45, edited by hand or damaged) are never dropped for the
ceiling: how old they are would be a guess. The oldest real days go instead, and a warning names the
unreadable ones so they can be corrected or deleted by hand. If only such rows are left, the file stays
over the ceiling.

Losing the oldest day is the better failure. Running out of disk was measured to stop every
write while the server still reported itself healthy.

--- WHERE THE FILE IS HEADING ---

The ceiling says when the server starts dropping days; on its own it does not say when that
will first happen, so the operator sets a number and waits to be surprised by it. The hourly
pass already measures the database length to decide on the cap, and now keeps the reading in
db_size_samples (one row per pass, kept 14 days, pruned on the daily tick).

GET /api/archive/forecast fits a least-squares line over the last 7 days of those readings and
reports bytes per day plus, when a ceiling is set, how many days of room are left. Settings
renders it as one line under the ceiling field.

A fit, not last-minus-first: the size cap and the daily archive pass both cut the file back, so
a window starting or ending next to one of those steps would report a slope the disk never had.
A flat or falling fit is reported as "steady" rather than as negative growth — the question is
when the disk runs out, and "never, at this rate" is the whole answer. Below four readings or
three hours it says it is still measuring instead of extrapolating from one point.

--- PICKING A CEILING ---

The default of 0 is about not surprising anyone, not about 0 being right. Set one.

Project the settled size first: growth per day (the forecast reports it) x days kept hot, plus
the compressed tail, which is that daily figure over the remaining retention divided by the
compression ratio the Settings page shows for this instance's own data. Then take several times
that as the ceiling and check it is comfortably under the free disk.

Worked example, the test instance on 2026-08-09: 25 MB/day, hot for 90 days -> ~2.3 GB, plus
275 days compressed at the ~30x measured here -> ~0.25 GB, so about 2.7 GB settled against 64 GB
of free disk. Ceiling set to 10 GB; the forecast then answered 396 days.

That last number is the check worth doing. 396 is *past* RetentionDays (365), which is what a
correctly sized ceiling looks like: retention still decides what goes in normal running, and the
ceiling only ever engages when something abnormal makes the file grow faster than the projection.
A ceiling the forecast says is reached in fewer days than RetentionDays is not a brake, it is the
retention policy — silently, and by size rather than by the number the operator set.

Segments are files, not rows. archive_segments stores a day's file name, event count and
status; the events themselves only exist inside the .br file on disk. That split is why
GET /api/admin/backup ships a zip of the database AND the archive directory — a database
restored on its own lists days it cannot produce, and the Settings page marks such a day
"file missing" rather than offering to extract it (docs/api.md).
                                                |
                                     user opens old range
                                                |
                                       [hydrated cache] --unused for HydrationKeepDays--> evicted

--- ARCHIVE JOB (BACKGROUND, DAILY) ---

1. Find full UTC days older than CompressAfterDays still in the events table
2. Per day: export rows as JSON lines (all columns INCLUDING original id),
   compress with Brotli -> data/archive/events-YYYY-MM-DD.jsonl.br
   The rows go from the database into the file one at a time, so the day does not have to fit
   in memory: 500,000 events (605 MB) peaked at 97 MB, against 1.4 GB when the day was read
   first. The ids are sorted, not the rows, which took a temporary file of 507 MB for that day and now
   takes 3. Events can be written meanwhile; the WAL keeps what they add until the read ends
3. Flush the file to the disk and verify the segment (line count matches)
4. Record the segment in archive_segments (day, path, event_count, size_bytes, and delete_up_to_id,
   the largest id in the file). The same transaction counts those rows in the database and rolls back,
   keeping hot data and discarding the file, if the counts disagree
5. Delete those rows from events + FTS in short transactions, then clear delete_up_to_id
6. Incremental vacuum reclaims db space, also in short transactions

Once step 4 is done the file is never discarded: rows already deleted exist only in it. When step 5 is
interrupted (a crash, a shutdown, an error), delete_up_to_id stays set and the next archive run, at startup
or within the hour, deletes the rest first, even with archiving switched off since. Until then the day
cannot be extracted, because its remaining rows would be there twice; a request leaves it cold. If the
file is missing or has another size by then, the remaining rows are kept, until RetentionDays or the
size ceiling deletes them. The log says so on every pass until the file is back or the day expires.

Original ids are preserved so keyset pagination (afterId) stays stable
across hot and hydrated data. Only rows up to the largest exported id are
deleted, and ids are never given out twice, so events that arrive mid-archive are never lost.

A day that already has a segment is never re-archived: events that arrive
late for such a day stay in the hot table (safe, slightly larger db) rather
than risk merging into a verified segment file. They are still subject to
retention, which deletes hot rows past the cutoff whether archiving is on or
off — otherwise a late arrival could never be archived and never be deleted,
and one backfill would strand its rows in the database permanently.

Scheduling: one background service runs eviction hourly and archive +
retention once per UTC day (over MaxDatabaseBytes, archiving also runs in the
hourly pass), including a pass at startup so frequently
restarted servers still archive. Segments stuck in 'hydrating' after a
crash are returned to cold at startup.

A day that cannot be archived (a damaged row, for example) is skipped: its events
stay in the database, no file is left for it, and the other due days are archived. The log names
such days (the first ten, then how many more) with their reasons on every pass until they succeed or
RetentionDays deletes them.
When the archive folder cannot be written or the disk is full, every day would fail the same way, so
archiving stops at the day where that happens. The later days are not tried, and the log does not name them.

A missing archive folder counts as such a failure when the database already lists archived days: its
volume is probably not mounted, and a file written in its place would be hidden once the volume is back.
Mount the volume, or create the folder if the archive files are gone for good; the next hourly pass
archives again. With no archived days listed, as on a new server, the folder is created. A folder that
exists but is empty is used as it is.
A size ceiling still holds meanwhile: with the volume away and the file over the ceiling, the oldest days
are dropped uncompressed.

A failed archive job, for one day or for all (an archive folder that cannot be written, a full disk) is logged and does
not stop retention: expired events, segments and spans are still deleted, and the daily jobs run
again on the next hourly tick until they succeed. An expired segment whose file cannot be deleted
stays listed and is retried the same way. One whose file is not there at all is no longer listed, and
a warning says so: if the archive folder was only unmounted, those files have to be deleted by hand.

--- THE WRITE LOCK ---

SQLite has one writer, so ingestion waits while maintenance writes. A request that cannot write for about
30 seconds is answered with 500 and its events are not stored. So archiving, retention, the size ceiling
and eviction delete 1,000 rows at a time and vacuum 1,000 pages at a time, and extraction inserts 1,000 rows
at a time or about 4 million characters, whichever comes first, each step its own transaction,
with a pause of 50 ms in between for other writers. Measured on an NVMe disk with 500,000 events of one
day: deleted in one transaction they kept a writer waiting for 28 seconds, in steps for 0.4 at worst (2
in any of these jobs). The delete itself went from 30 to 43 seconds.

A delete that is interrupted keeps what it has done, and the next pass goes on from there if the rows are still due.

Extraction, measured the same way while another writer stored one event after the other, three runs each:
inserted in one transaction, the day kept that writer waiting for 31 seconds every time and writes failed in
two of the runs; in steps the longest wait was 0.7 seconds and none failed. It took 59 to 85 seconds instead of
39 to 83, and 97 MB of memory instead of 1.2 GB.

--- HYDRATION ---

Trigger: user extracts a day from the Settings page archive list, or POST
/api/archive/hydrate
1. Delete what an interrupted eviction left of the day in events_cache
2. Decompress the segment and insert it into the events_cache table step by step (same schema as
   events + segment_day column, original ids kept); only one step is in memory at a time.
   events_cache has its own FTS table (events_cache_fts) so free-text search works over hydrated data too
3. Count the day's rows, and mark the segment hydrated if they are as many as event_count; searches
   over that range read events UNION events_cache
4. last_accessed_at updated on every query that touches the segment

Every read of events_cache takes only rows of hydrated days, checked in the same statement. A day that is
half written or half evicted is therefore in no result, and is listed under archivedDays.

Each step first checks, in its own transaction, that the segment is still 'hydrating'. Retention, eviction
and the size ceiling stop an extraction by deleting the segment or returning it to cold; the log has a
warning, not an error. A file that is damaged or has another number of events fails the extraction: what was
written is deleted and the day is cold again. A shutdown or crash leaves the rows, unseen, until the next
start deletes them. In all these cases the day can be extracted again.

Eviction job (hourly): a segment whose last_accessed_at is older than HydrationKeepDays reverts
to cold, then its events_cache rows are deleted. An interrupted eviction is finished by the next one.
Over MaxDatabaseBytes the same happens to every hydrated segment, whatever its last access.

--- STORAGE TABLES ---

archive_segments:
  day               TEXT   'YYYY-MM-DD', primary key
  file_path         TEXT   file name inside the archive directory
  event_count       INTEGER
  size_bytes        INTEGER compressed file size
  uncompressed_bytes INTEGER exported JSONL size (for the compression-ratio stat)
  status            TEXT   cold | hydrating | hydrated
  hydrated_at       TEXT   nullable
  last_accessed_at  TEXT   nullable
  delete_up_to_id   INTEGER nullable; set while rows that are in the file may still be in events

events_cache: same columns as events, plus segment_day TEXT (FK to archive_segments)

settings: key TEXT primary key, value TEXT (JSON) — runtime-changeable settings;
the 'archive' key holds the values above and overrides appsettings.json defaults

--- CONFIGURATION (SETTINGS PAGE + appsettings.json) ---

LogHarbor:ArchivePath                 default: archive/ next to the database file
LogHarbor:Archive:CompressAfterDays   default 90   (0 = archiving disabled)
LogHarbor:Archive:HydrationKeepDays   default 1
LogHarbor:RetentionDays               default 365  (deletes archive segments AND hot events
                                                past the cutoff, archiving on or off, so
                                                retention means one thing everywhere and
                                                growth is always bounded. Must be >=
                                                CompressAfterDays: a shorter value would
                                                compress a day to a file and delete it on
                                                the same pass, and the Settings page
                                                rejects it)
A RetentionDays below CompressAfterDays that comes from appsettings, the environment or a stored row
does not stop startup, it logs a warning: events are deleted at RetentionDays and never archived.
Setting only CompressAfterDays=730 does this, because RetentionDays stays 365; raise both. The check
uses the settings in effect, so saved values win, and CompressAfterDays=0 never warns.
A negative CompressAfterDays from appsettings or the environment also turns archiving off. The server
starts and, while no saved values replace it, logs a warning; 0 is the value for "off".
The three day counts go up to 36500 (a hundred years): the API refuses more, and a larger
value from appsettings, the environment or an older save is read as 36500.
RetentionDays or HydrationKeepDays below 1, or a MaxDatabaseBytes above 0 but under 64 MB, stops
startup when it comes from appsettings or the environment, even if the Settings page has saved
values of its own: with nothing saved, the first maintenance pass would delete by it.
A stored row with such a value, or with a negative CompressAfterDays (edited by hand or restored),
does not stop startup. Maintenance then archives and deletes nothing, and the
database keeps growing: every hourly pass logs an error naming the setting and its value until valid
values are saved on the Settings page, and the next pass works again without a restart.
A stored row that is not valid JSON is treated the same way. What it held is unknown, so the Settings page
shows 0 for all its values, the size ceiling included: set each one again before saving.
A negative MaxDatabaseBytes is no ceiling, the same as 0, and maintenance goes on.

--- API ---

GET  /api/archive/segments                200: [ segment ] (day, status, counts, sizes)
POST /api/archive/hydrate                 body { from, to }  202: hydration started
GET  /api/archive/hydrate/status?from&to  200: { segments: [ { day, status } ] }

--- SEARCH BEHAVIOR ---

Query range fully hot: normal search
Range touches cold segments: response includes "archivedDays" list; results cover
  hot + hydrated data only. The Events page names those days above the results and offers to
  extract them; the Settings page does the same per day, next to the archive stats
Range touches hydrated segments: seamless, events_cache included via UNION

--- UI (SETTINGS PAGE) ---

Compress events older than: [90] days   (0 disables)
Keep extracted data for:    [1] day
Delete archives older than: [365] days
Saving asks first when the new values delete more than the stored ones do: a shorter retention,
  a database size ceiling that is lower or was off, or later or no compression while a ceiling
  is set (a day not yet due is dropped, not archived). It also asks when a stored value is invalid,
  because nothing is deleted until the save. The API itself does not ask
Archive stats: segment count, total compressed size, compression ratio
Archived days: one row per segment (day, events, size, status) with an Extract
  button on the cold ones (admins only); polls until the day is searchable, then
  refreshes the segment list and the event queries

--- WHY BROTLI ---

Built into .NET (System.IO.Compression), no external dependency
10-20x typical ratio on repetitive log text
