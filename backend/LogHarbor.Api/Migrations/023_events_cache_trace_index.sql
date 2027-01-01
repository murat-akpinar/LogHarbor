-- 023: events_cache gets the trace index events has had since 008.
-- A trace is looked up in both tables, so with a day brought back from the archive every trace
-- opened read the whole cache: 60 ms against 0.01 ms, measured on 300,000 rows.

-- partial, as on events: most events carry no trace
CREATE INDEX ix_events_cache_trace ON events_cache(trace_id) WHERE trace_id IS NOT NULL;
