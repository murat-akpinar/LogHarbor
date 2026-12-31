-- 020: which project a span's service belongs to (OTel's service.namespace). The traffic map
-- offers one list of applications, and with a few projects on one server that list is
-- everybody's. Spans already stored did not keep it and stay without a project.
-- Appended last so SqliteSpanStore reader ordinals do not shift.

ALTER TABLE spans ADD COLUMN project TEXT;
