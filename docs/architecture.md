# LogHarbor Architecture

--- OVERVIEW ---

LogHarbor is a self-hosted structured log server modeled after Seq.
Clients (apps using Serilog, NLog, Winston, etc.) POST structured events over HTTP.
LogHarbor stores them in SQLite and serves a React SPA for search, live tail, and dashboards.

--- SYSTEM DIAGRAM ---

[Client apps] --CLEF/JSON over HTTP--> [Ingestion API] --> [Event Store (SQLite)]
                                            |                     |
                                            v                     v
                                      [SignalR Hub] <---- [Query Engine]
                                            |                     |
                                            +-----> [React SPA] <-+

--- COMPONENTS ---

Ingestion API:
  POST /api/events/raw, accepts CLEF (newline-delimited JSON) and Seq's {"Events":[...]}
  envelope, sniffed from the body rather than Content-Type
  Validates API key, parses events, writes batch to store, broadcasts to live tail
  Every request that does not end in stored events — 401/413/429/400 refusals and
  500 write failures alike — is counted, logged and stored as an ingest_rejections
  bucket; otherwise a client that silently drops its events leaves no trace anywhere
  on the server (docs/data-model.md)
  Wire-compatible with Seq (same path, both bodies, X-Seq-ApiKey accepted as a header alias),
  so existing Seq sinks ingest into LogHarbor unchanged (docs/ingestion-app.md)
  POST /v1/logs accepts OTLP/HTTP (OpenTelemetry logs) in protobuf and JSON
  encodings — standard path, so OTEL_EXPORTER_OTLP_ENDPOINT pointed at LogHarbor
  works with any OTel SDK or Collector (docs/ingestion-otlp.md); same API-key
  gate and rate limits as CLEF

Event Store:
  SQLite (WAL mode) with JSON1 for property queries and FTS5 for full-text message search
  Append-heavy writes, indexed on timestamp and level
  Single writer: concurrent ingestion requests serialize on the write lock
  (busy_timeout 5s absorbs bursts); if ingestion volume ever outgrows this,
  funnel writes through one background channel — not needed for V1
  A write that waits about 30 s fails (500), so maintenance deletes and vacuums, and
  extraction inserts, in short transactions with pauses in between (docs/archiving.md)

Archive Engine:
  Compresses events older than CompressAfterDays into daily Brotli segments (docs/archiving.md)
  Hydrates segments back into a cache table on demand, evicts after HydrationKeepDays
  Retention deletes archive segments older than RetentionDays

Query Engine:
  Parses the LogHarbor filter language (docs/query-language.md) into SQL
  Powers search page, signals, and dashboard aggregations

SignalR Hub:
  Pushes newly ingested events to connected browsers (live tail)
  Clients subscribe with an optional active filter
  Matching runs as SQL over the just-inserted ids (reuses the query translator;
  a separate in-memory evaluator would silently drift from SQL semantics)
  Requires the session cookie when auth is enabled, checked again before every push

Web API:
  REST endpoints for search, signals, API keys, dashboard queries (docs/api.md)
  Swagger UI at /swagger — every environment, admin session required
  (middleware registered after the auth gate; AuthPolicy lists /swagger)

Self-telemetry:
  Custom meters (Meter "LogHarbor", plain System.Diagnostics.Metrics in Core):
  ingest rate and ingest request duration by source (clef/seq-raw/otlp), rejected
  ingestion requests by reason, event query duration, archive job duration.
  logharbor.ingest.duration doubles as the
  tripwire for the parked write-path channel refactor.
  Exported via OTLP together with ASP.NET Core request metrics ONLY when
  OTEL_EXPORTER_OTLP_ENDPOINT is set — off by default, near-zero cost unlistened

Auth:
  Multi-user accounts (admin / viewer roles), PBKDF2-hashed passwords, session cookie
  First start seeds an admin account, so an install is never left open. Its password is
  LOGHARBOR_ADMIN_PASSWORD; without it an empty database refuses to start (docs/api.md AUTH)
  Ingestion is unaffected: it authenticates by API key, not by session
  Login and password-change endpoints rate limited against brute force, per client: an IPv4
  address, or an IPv6 /64, because one host normally owns all of it
  Directory sign-in (LDAP/AD, docs/ldap.md): binds as the user themselves, reads their own
  memberOf, and maps a group to a role. No service account, no stored password, and no local
  row — the role is re-read on every login, because a mirrored copy goes stale the moment
  somebody leaves a group. Turning it on turns auth on: an LDAP-only install has no local
  accounts, and counting those was the whole test for "is auth enabled?"

React SPA:
  Served as static files by the backend in production
  Vite dev server with proxy during development (docs/frontend.md)

--- HOST-SIDE TOOLS (NOT PART OF THE SERVER) ---

service-probe (tools/service-probe, docs/service-status.md):
  A systemd timer on a watched host runs systemctl is-active / docker inspect once a
  minute and POSTs the result as ordinary CLEF events (Source="service-probe", up=1|0).
  Up/down therefore needs no endpoint, table or alert type of its own: alerting is the
  existing silence rule over a signal matching the up=1 heartbeat.

--- BACKEND PROJECTS ---

LogHarbor.Api:   ASP.NET Core host, endpoints, SignalR hub, migrations, static SPA hosting
LogHarbor.Core:  domain types, stores, CLEF parser, query language parser, retention
LogHarbor.Tests: xUnit tests for Core and Api

--- DATA FLOW: INGESTION ---

1. Client POSTs CLEF batch to /api/events/raw with X-LogHarbor-ApiKey (or X-Seq-ApiKey) header
2. ApiKeyMiddleware validates the key
3. ClefParser parses each line into an Event
4. EventStore.WriteBatch inserts events in one transaction
5. The batch is queued for the live tail; a background worker filters and pushes it to subscribers,
   so a costly filter never holds up the sender. A tail 1000 batches behind skips the oldest
6. API returns 201

--- DATA FLOW: SEARCH ---

1. SPA sends GET /api/events?filter=...&from=...&to=...&count=...
2. QueryParser turns the filter string into a SQL WHERE clause + parameters
3. EventStore executes, returns newest-first page
4. SPA renders rows; expanding a row shows full properties

--- CONFIGURATION ---

appsettings.json keys:
  LogHarbor:DatabasePath                -> SQLite file location (default: data/logharbor.db)
  LogHarbor:RetentionDays               -> delete archive segments older than N days (default: 365);
                                       when archiving is disabled (CompressAfterDays=0), deletes
                                       hot events directly so the db never grows unbounded;
                                       below 1 stops startup
  LogHarbor:MaxBatchBytes               -> max ingestion payload size (default: 5 MB)
  LogHarbor:MaxEventBytes               -> max size of a single event (default: 256 KB)
  LogHarbor:IngestRateLimitPerMinute    -> per-API-key ingestion rate limit (default: 1200)
  LogHarbor:LoginRateLimitPerMinute     -> login attempt limit per IPv4 address or IPv6 /64 (default: 10)
  LogHarbor:KnownProxies                -> IP addresses of the reverse proxies whose X-Forwarded-For
                                       is believed (default: none); an entry that is no address
                                       stops startup, a blank one counts as unset
  LogHarbor:Archive:CompressAfterDays   -> compress events older than N days (default: 90, 0 = off)
  LogHarbor:Archive:HydrationKeepDays   -> evict extracted data after N days unused (default: 1);
                                       below 1 stops startup
  LogHarbor:Archive:MaxDatabaseBytes    -> hard ceiling on the database file (default: 0 = off);
                                       over it, the oldest days in it are dropped regardless of
                                       RetentionDays, hourly (docs/archiving.md); 1 byte up to
                                       just under 64 MB stops startup
  LogHarbor:ArchivePath                 -> segment directory (default: archive/ next to the database)
  LogHarbor:SeedDefaultAdmin            -> seed the first admin account when the user table is
                                       empty (default: true; needs the password below)
Archive values are defaults only: values saved from the Settings page (stored in the
settings table) take precedence at runtime.
Environment only (secrets):
  LOGHARBOR_ADMIN_PASSWORD              -> password for the seeded admin account (required
                                       on an empty database, not read after that)

--- DEPLOYMENT MODEL ---

Single process, single container (modular monolith, like Seq itself)
Frontend build served as static files by the backend
Docker: one image, one volume mounted at data/ for the SQLite file
Layered code (Api/Core + store interfaces) keeps a future split possible, not planned for V1

--- NON-GOALS (V1) ---

Microservices / clustering / multi-node
Log file tailing agents (HTTP ingestion only; use Vector, docs/ingestion-docker.md)
