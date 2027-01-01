# LogHarbor Test Tooling

Seven tools. Six of them put real events into a running LogHarbor; `perf-check` is the odd one
out and brings its own. They answer different questions, so pick by what you want to find out —
none of them is a replacement for the unit suites (`dotnet test backend`, `npm run test` in
`frontend/`).

| Tool | Question it answers | Shape |
|---|---|---|
| [`scripts/seed-demo.ps1`](scripts/seed-demo.ps1) | "What does a populated UI look like, right now?" | one-shot backfill: ~3000 events spread over the last 7 days |
| [`traffic-sim/`](traffic-sim/README.md) | "What does LogHarbor feel like against a real stream?" | continuous daemon: ~10k events/day plus a trace a minute, four services, day/night rhythm, runs for days |
| [`anomaly-test/`](anomaly-test/README.md) | "Does LogHarbor actually notice a slowdown?" | ramped `Elapsed` (60 → 600 ms) until slow-operations and an alert webhook fire |
| [`outage-app/`](outage-app/README.md) | "When redis or the database goes down, does LogHarbor show it?" | continuous: a small app whose real redis and postgres are stopped in turn, one every five minutes |
| [`db-query-sim/`](db-query-sim/README.md) | "What does a populated Queries tab look like, right now?" | one-shot backfill: EF-shaped `Executed DbCommand` events with latency profiles + timeout errors |
| [`load-char/`](load-char/README.md) | "Does the write path keep up under sustained load?" | two-phase burst: 300 then 1000 ev/s for ~20 min, CLEF + OTLP mixed, latency percentiles recorded — README carries the results |
| [`perf-check/`](perf-check/README.md) | "Did the pages get slower since last month?" | starts its own server, seeds 18k events from a fixed seed, drives every page in a real browser, prints requests/bytes/settle time — README carries the baseline |

## Which one do I want?

- **Just want data on screen for a demo or a screenshot?** `seed-demo.ps1`. It finishes in seconds
  and backfills history, so the dashboard, heatmap, Errors and Performance pages all have shape immediately.
- **Want to live with the product for a few days?** `traffic-sim`. It streams in real time, so live
  tail trickles like a real service and the heatmap grows a genuine daytime band and weekend gap.
- **Want to test detection, not decoration?** `anomaly-test`. It proves the two ways LogHarbor
  surfaces a regression: the Performance page's "Slower than usual" (pull) and an alert webhook (push).
  Its README also records what the live run found, including LogHarbor bugs it surfaced.
- **Want to know the ingestion ceiling before optimizing?** `load-char`. One measured run per
  question — its README records the 2026-07-18 verdict (1000 ev/s sustained, p99 < 90 ms, zero
  errors: the write-path channel refactor can wait).
- **Want to know whether the UI got slower?** `perf-check`. It is the only one here that touches
  no server of yours: it builds the API, runs it against a temp database with a password it
  invents, seeds a fixed data set, and deletes all of it afterwards. Run it, compare the table
  to the baseline in its README, and update that baseline when a change moves it on purpose.

`traffic-sim` and `anomaly-test` can run at the same time against the same server — they use
different `Source` tags and different message templates, so their events never merge into one group.

## Configuration and secrets

Each tool reads a git-ignored `.env` next to it, created from the committed `.env.example`:

```bash
cd test/traffic-sim     # or test/anomaly-test
cp .env.example .env    # then fill in the CHANGE_ME values
```

`.env` is ignored globally (`.gitignore`), and every `.env.example` carries `CHANGE_ME` instead of
a real value. **Never commit a real API key or admin password.** `seed-demo.ps1` takes its
password as a parameter instead of a file.

Ingestion only needs an API key. `anomaly-test` additionally needs admin credentials, because
creating signals/alerts and reading `/api/stats/*` sit behind the auth gate; `traffic-sim` does not.

## Cleaning up

**There is no delete-events API.** Anything these tools send stays until retention (default 365
days). Every event is tagged so you can filter it out:

```
Source <> 'traffic-sim'      -- exclude the traffic simulator
Source <> 'anomaly-sim'      -- exclude the anomaly harness
Source <> 'load-char'        -- exclude the load characterization run
```

Bear that in mind before pointing any of these at a server whose data you care about. Each tool's
README documents its own stop/cleanup steps.
