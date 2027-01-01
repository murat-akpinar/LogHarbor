# LogHarbor

[![License: GPL v3](https://img.shields.io/badge/license-GPL%20v3-1a1a1a?style=flat-square&labelColor=1a1a1a&color=8a6f3a)](LICENSE)
[![Built with Claude Code](https://img.shields.io/badge/built%20with-Claude%20Code-1a1a1a?style=flat-square&labelColor=1a1a1a&color=d8b66b)](https://claude.com/claude-code)
[![Status](https://img.shields.io/badge/status-active-1a1a1a?style=flat-square&labelColor=1a1a1a&color=4a9e6b)](https://github.com/murat-akpinar/LogHarbor)
[![.NET](https://img.shields.io/badge/.NET-10.0-1a1a1a?style=flat-square&labelColor=1a1a1a&color=512bd4)](https://dotnet.microsoft.com)
[![React](https://img.shields.io/badge/React-19-1a1a1a?style=flat-square&labelColor=1a1a1a&color=61dafb)](https://react.dev)
[![SQLite](https://img.shields.io/badge/SQLite-JSON1%20%2B%20FTS5-1a1a1a?style=flat-square&labelColor=1a1a1a&color=003b57)](https://www.sqlite.org)
[![Docker](https://img.shields.io/badge/docker-ready-1a1a1a?style=flat-square&labelColor=1a1a1a&color=2496ed&logo=docker&logoColor=fff)](https://www.docker.com)

Self-hosted log and trace server, inspired by [Seq](https://datalust.co/seq). It takes logs from Seq
clients, and logs and traces from [OpenTelemetry](https://opentelemetry.io) (OTLP over HTTP; metrics
are not supported). The web UI has search, live tail, errors, slow requests and SQL queries, a live
traffic map and alerts. It runs as one container and keeps its data in SQLite.

<p align="center">
  <a href="images/Dashboard.png">
    <img src="images/logharbor-promo.avif" width="860"
         alt="LogHarbor in motion: dashboard, live events, errors, a replayed request and the traffic map">
  </a>
</p>
<p align="center"><sub>The real pages with sample data. Click for a full-size still
of the dashboard.</sub></p>

*[Türkçe README](README_TR.md)*

**New here?** [Running in 5 minutes](docs/running-in-5-minutes.md) — start the
container, sign in, create a key, see your first log line on screen.

- **Search** with a Seq-like filter language (`@Level = 'Error' and Elapsed > 500`)
- **Live tail** over SignalR, filtered server-side
- **Signals**: saved filters you can toggle on
- **Dashboard**: level histogram, summary cards, activity heatmap
- **Errors**: top errors grouped by message template, and the exceptions behind them with their
  source location
- **Performance**: requests (endpoints + status codes), SQL queries by cost, and operations slower
  than their own p95 baseline
- **Services**: per-service RED overview (event rate, error %, p95) straight from the logs
- **Users**: activity per user id
- **Live traffic map**: every traced request on one map as it happens, per application
- **Traces**: follow one request across services; OTLP spans render as a waterfall
- **Alerts**: webhook when a filter or signal matches N events — or a dead man's switch when one
  goes silent; Slack / Discord / generic payloads
- **Archive**: old events compressed to daily Brotli segments, hydrated back on demand
- **Seq wire-compatible**: existing Seq sinks ingest into LogHarbor unchanged — both of
  Seq's body formats, verified against the real Serilog, winston-seq and seqlog clients
- **No silent drops**: every ingestion request LogHarbor refuses is counted, logged and
  shown, so a misconfigured client cannot lose events unnoticed
- **One container**, one SQLite file, and the compressed archive next to it

---

## Quick start

```bash
git clone https://github.com/murat-akpinar/LogHarbor.git
cd LogHarbor
LOGHARBOR_ADMIN_PASSWORD='...' docker compose up -d
```

Put your own password in place of the `...`, at least 8 characters. There is no default one: without
it a new server does not start. Later starts do not need it.

Open http://localhost:5000, sign in as **admin**, and create an API key under **Settings**. The
token is shown **once**.

**Opening it from another machine?** Over plain HTTP the sign-in does not stick, even with the
right password. Turn on HTTPS, or for a test on a trusted network set
`LogHarbor__AllowInsecureCookie=true`. Behind a reverse proxy set `LogHarbor__KnownProxies__0` too,
or ten wrong passwords from one person lock everybody out.
[Running LogHarbor in production](docs/deployment.md) has the steps.

People can also sign in with their Active Directory or LDAP account: [docs/ldap.md](docs/ldap.md).

---

## The web UI

| Page | What it answers |
|---|---|
| **Dashboard** | How is everything right now: volume, errors, latency, and what changed without a rule asking |
| **Events** | What happened: search, live tail, event detail, traces, JSON/CSV export |
| **Errors** | What is failing, and what is failing for the first time |
| **Performance** | Which requests and SQL queries are slow, and which are slower than usual |
| **Services** | Which service is in trouble: up/down board, live traffic map, rates per service |
| **Users** | Who is affected, by the user id in your logs |
| **Alerts** | Webhook rules for too many events, or for silence |
| **Settings** | API keys, accounts, archiving, backup, LDAP, redaction |

Every page in detail: [docs/web-ui.md](docs/web-ui.md).

---

## Sending logs

The **Send logs** page in the app shows these snippets with your own address and key filled in.

**From your app.** LogHarbor speaks Seq's protocol, so an existing Seq sink only needs the new
address and key. Serilog, with `Serilog.Sinks.Seq`:

```csharp
Log.Logger = new LoggerConfiguration()
    .WriteTo.Seq("http://localhost:5000", apiKey: Environment.GetEnvironmentVariable("LOGHARBOR_API_KEY"))
    .CreateLogger();

Log.Error(ex, "Order {OrderId} failed for {Customer}", 123, "acme");
```

Every `Order {OrderId} failed` counts as one error whatever the id, and `OrderId` is a field you can
filter on. Python and Node work the same way, but both can lose events silently if they are set up
wrong: [docs/ingestion-app.md](docs/ingestion-app.md) has the tested snippets.

**OpenTelemetry**, logs and traces, from any SDK or Collector
([docs/ingestion-otlp.md](docs/ingestion-otlp.md)):

```bash
OTEL_EXPORTER_OTLP_ENDPOINT=http://localhost:5000
OTEL_EXPORTER_OTLP_PROTOCOL=http/protobuf
OTEL_EXPORTER_OTLP_HEADERS=X-LogHarbor-ApiKey=<your-key>
```

**Plain HTTP**, one JSON object per line. `@t` is the event's own time, so an old date falls outside
the last hour that the pages open on:

```bash
curl -X POST http://localhost:5000/api/events/raw \
  -H "X-LogHarbor-ApiKey: logharbor_your_token_here" \
  -H "Content-Type: application/vnd.serilog.clef" \
  --data-binary "{\"@t\":\"$(date -u +%Y-%m-%dT%H:%M:%SZ)\",\"@l\":\"Error\",\"@mt\":\"Order {OrderId} failed\",\"OrderId\":123}"
```

**Docker containers**, without touching the apps: one Vector container per host,
[docs/ingestion-docker.md](docs/ingestion-docker.md).

**Is a service up?** A small probe reports systemd units and containers once a minute:
[docs/service-status.md](docs/service-status.md).

**Nothing arrives?** Most sinks hide a refused request. LogHarbor shows every one it refused, with
the reason, in a red panel at the top of the Dashboard. No panel means the requests never reached it.

---

## Query language

```
@Level = 'Error' and StatusCode >= 500
(UserId = 42 or UserId = 43) and not RequestPath like '/health%'
@Message contains 'timeout'
Has(OrderId) and @Level = 'Warning'
'connection refused'                     -- free text, full-text searched
```

**[Filter guide](docs/filter-guide.md)**: what to type for what you want to find, and why a filter
finds nothing. Full grammar: [docs/query-language.md](docs/query-language.md).

---

## Configuration, backup, upgrade

Settings are environment variables, all of them in
[docs/deployment.md](docs/deployment.md#configuration). By default events are compressed after 90
days and deleted after 365. There is no limit on the database size until you set one.

- **Backup:** one zip from the Settings page. It restores with the steps in
  [Backup & restore](docs/deployment.md#backup--restore).
- **Upgrade:** `git pull && docker compose up -d --build`. The database is upgraded at startup, so
  take a backup first: [Upgrading](docs/deployment.md#upgrading).

---

## Running from source

Requires .NET 10 SDK and Node 22.13+ (the Docker image builds on Node 26).

```bash
# terminal 1 — backend on :5000 (Swagger UI at /swagger, behind the admin session)
LOGHARBOR_ADMIN_PASSWORD='...' dotnet run --project backend/LogHarbor.Api

# terminal 2 — frontend dev server on :5173, proxies /api and /hubs to the backend
cd frontend && npm install && npm run dev
```

Open **http://localhost:5173** and sign in as **admin**. Port 5000 serves the committed build of the
UI, which can be older than the source you cloned.

```bash
dotnet test backend
cd frontend && npm test && npm run build && npm run lint
```

---

## Docs

| File | Contents |
|---|---|
| [docs/running-in-5-minutes.md](docs/running-in-5-minutes.md) | Zero to first log line, step by step |
| [docs/deployment.md](docs/deployment.md) | HTTPS, reverse proxy, every setting, backup, restore, upgrade |
| [docs/web-ui.md](docs/web-ui.md) | The web UI, page by page |
| [docs/architecture.md](docs/architecture.md) | System overview and components |
| [docs/data-model.md](docs/data-model.md) | Event schema and storage design |
| [docs/api.md](docs/api.md) | HTTP API endpoints |
| [docs/filter-guide.md](docs/filter-guide.md) | What to type in the filter box, with examples |
| [docs/query-language.md](docs/query-language.md) | Filter/search syntax |
| [docs/frontend.md](docs/frontend.md) | UI structure and pages |
| [docs/ingestion-app.md](docs/ingestion-app.md) | Sending logs from your app |
| [docs/ingestion-otlp.md](docs/ingestion-otlp.md) | Sending logs with OpenTelemetry (OTLP) |
| [docs/ingestion-docker.md](docs/ingestion-docker.md) | Collecting Docker logs via Vector |
| [docs/archiving.md](docs/archiving.md) | Tiered storage: compression, hydration, retention |
| [docs/redaction.md](docs/redaction.md) | Property values LogHarbor refuses to store |
| [docs/service-status.md](docs/service-status.md) | Up/down for systemd units and Docker containers |
| [docs/ldap.md](docs/ldap.md) | Directory sign-in: the fields, the two groups, reading the test button |
