-- 022: the traffic map reads the newest spans of one project. By time alone it had to pass
-- everybody else's spans to find them, and listing the projects of a window meant reading all of it.

CREATE INDEX ix_spans_project ON spans(project, start_timestamp);
