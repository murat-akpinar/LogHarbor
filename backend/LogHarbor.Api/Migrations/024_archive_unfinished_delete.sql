-- 024: a day's rows are deleted in many short transactions after its segment is recorded, because one
-- long one kept ingestion waiting until requests failed (docs/archiving.md). delete_up_to_id is the
-- largest id that went into the file. Set while rows of it may still be in events, NULL once they are
-- gone: a crash in between is finished later instead of leaving them both there and in the file.
-- Appended last so SqliteArchiveStore reader ordinals do not shift.

ALTER TABLE archive_segments ADD COLUMN delete_up_to_id INTEGER;
