-- 021: ix_spans_trace goes. ux_spans_identity (012) starts with the same column and answers
-- every lookup by trace_id, so each span was written into two indexes for one use: measured on
-- 400,000 spans, reading a trace took the same time without it and 16 MB came free.

DROP INDEX ix_spans_trace;
