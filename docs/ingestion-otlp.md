# Sending Events With OpenTelemetry (OTLP)

LogHarbor accepts the OpenTelemetry protocol for logs and traces: OTLP/HTTP on the
standard /v1/logs and /v1/traces paths, in BOTH encodings (binary protobuf and JSON).
Anything that speaks OTLP — an OTel SDK in any language, an OTel Collector, or another
forwarder — ingests into LogHarbor without a Seq-compatible sink.

  POST /v1/logs                          (log records -> events table)
  POST /v1/traces                        (spans -> spans table; see the trace page)
    X-LogHarbor-ApiKey: <token>          (same key as CLEF ingestion)
    Content-Type: application/x-protobuf | application/json

Spans are stored by trace_id and feed the live map on Services > Traffic. One trace is
rendered as a waterfall on the Events page when the
filter is exactly @TraceId = '...' (the detail pane's "View trace" button). A span with
no usable trace/span id, or larger than MaxEventBytes with its service.name and service.namespace, is dropped
and reported in the response's partial_success.rejected_spans. Spans are retained by RetentionDays and are
never archived.

Not implemented: OTLP/gRPC (:4317) and the metrics signal; POST /v1/metrics answers 404
so exporters fail fast instead of buffering forever.

--- SDK CONFIGURATION (ANY LANGUAGE) ---

OTel SDKs read these environment variables; no code change needed:

  OTEL_EXPORTER_OTLP_ENDPOINT=http://logharbor:5000
  OTEL_EXPORTER_OTLP_PROTOCOL=http/protobuf
  OTEL_EXPORTER_OTLP_HEADERS=X-LogHarbor-ApiKey=<token>

(http/json also works where the SDK supports it. The key is a secret: environment
only, never committed — rules.md SECURITY.)

--- OTEL COLLECTOR ---

Already running a Collector? Add an exporter and put it in the logs pipeline:

  exporters:
    otlphttp/logharbor:
      endpoint: http://logharbor:5000
      headers:
        X-LogHarbor-ApiKey: ${env:LOGHARBOR_API_KEY}

  service:
    pipelines:
      logs:
        exporters: [otlphttp/logharbor]

--- MAPPING (LogRecord -> Event) ---

severity_number 1-24 -> the six canonical levels in blocks of four
  (1-4 Verbose, 5-8 Debug, 9-12 Information, 13-16 Warning, 17-20 Error,
  21-24 Fatal); missing number -> severity_text through the CLEF alias map
time_unix_nano -> timestamp (UTC fixed format, future clamp — same normalization
  as CLEF @t); 0 -> observed_time_unix_nano; both 0 -> server time
body            -> message (string bodies as-is, structured bodies as JSON text;
  empty/absent body falls back to the message_template text)
message_template.text OR {OriginalFormat} -> message_template (error grouping on the
  Analysis page then works exactly like CLEF @mt). Serilog's OTel sink sends the first;
  every bridge built on a structured logging API — .NET's ILogger, Python's logging,
  Log4j2 — sends the second, which is the key the OTel spec itself names. Reading only
  message_template.text until 2026-07-31 meant every non-Serilog OTel sender silently
  lost its template and had its errors grouped by rendered message, which groups nothing
  once the ids are inside it. Found by running the /send page's own snippet. Both are
  consumed rather than kept as properties; message_template.text wins if both arrive.
trace_id/span_id -> lowercase hex into the trace columns (@TraceId/@SpanId filters)
attributes      -> properties; resource attributes (service.name, ...) merge in
  first, so a record attribute wins on key collision. NaN, Infinity and -Infinity have no
  JSON number and are stored as those strings
exception.type/message/stacktrace attributes -> the exception column, composed as
  "{type}: {message}\n{stacktrace}" so exception grouping matches .NET text

Dotted attribute keys are first-class in filters: service.name = 'checkout-api'
(docs/query-language.md PROPERTY ACCESS).

--- RESPONSES ---

200 with ExportLogsServiceResponse (same encoding as the request)
  partial_success set when records were dropped (rejected_log_records +
  error_message): a record over MaxEventBytes counting its resource attributes, or
  more than 262,144 records in one request (fewer once the service.name copies below
  count). Also set, with 0 rejected, when copies of the resource attributes pass 64 MB
  in one request: the remaining records are stored with service.name as their only
  resource attribute. 8192 records reach that with a
  resource of about 8 KB; send smaller batches. On /v1/traces, spans are dropped once
  they and their copies of service.name and service.namespace pass the same 64 MB
400 unparseable body | 401 bad key | 404 unknown /v1 path
413 over MaxBatchBytes | 415 unsupported content type | 429 rate limited

--- SMOKE TEST ---

  curl -X POST "$LOGHARBOR_URL/v1/logs" \
    -H "X-LogHarbor-ApiKey: $LOGHARBOR_API_KEY" \
    -H "Content-Type: application/json" \
    -d '{"resourceLogs":[{"resource":{"attributes":[{"key":"service.name","value":{"stringValue":"curl-test"}}]},"scopeLogs":[{"logRecords":[{"timeUnixNano":"0","severityNumber":9,"body":{"stringValue":"hello from OTLP"}}]}]}]}'

Expect {} back; the event appears in the UI with service.name = 'curl-test'.
