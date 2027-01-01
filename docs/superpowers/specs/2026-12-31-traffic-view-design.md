# Traffic view — Design

**Date:** 2026-12-31
**Status:** Approved
**Replaces:** the "span-based stats or a service map" exclusion in
`2026-07-18-otlp-traces-design.md`.

## Problem

A trace can only be opened from a log line. Nobody can watch all requests, or the
requests of one application, without searching first.

## What it is

A **Traffic** tab on the Services page (the top bar has no room for a twelfth link):
an application picker, three figures with their shape (requests/min, failed %, p95),
one map with every request of the window merged into it, and the newest requests.
A request opens the existing trace page. Tab and application live in the URL. The time
range and Live are the app's shared ones, not a second pair with its own default.

## Rules

- A **request** is one trace. It belongs to the window its entry span started in, and its
  duration, name and failure are the entry span's. A failed call the request recovered from
  counts on the map and does not make the request failed.
- **Red means failing now**, as of the end of the window: a call failed in its last 5 minutes, or
  nothing has worked since the last failure. Otherwise an outage that ended half an hour ago
  looked like one still going on. What recovered is marked ↺ and keeps its count of failures.
- A **stop** follows the trace map's rules (`frontend/src/lib/serviceMap.ts`): a service that
  reported a span, or the far end of an outgoing call nothing answered.
- A stop's and a link's calls are arrivals: a service's internal spans are not calls to it.
- Choosing an application keeps the requests that passed through it, whole. A database or a
  third party can be chosen by its box as well.
- A **project** is `service.namespace`, OTel's own name for a group of services. An API key per
  project was the other way: it mixes them again behind a shared collector. A request that
  crosses projects belongs to each; a service that names none is under "No project".
- While Live is on, requests that arrive are drawn as dots along their path; on a call that
  failed the dot is red and stops short, so an outage shows where it is. The first load,
  another application and another range start with none.

## Approaches

1. **Summarise on the server** (chosen). Small answer, one bounded read.
2. Send spans and merge them in the browser with the existing code. No second copy of the
   stop rules, but megabytes on every ten-second refresh.
3. Roll-up tables written at ingest. Fast at any volume, but a schema, a backfill and
   retention for figures nobody has yet asked for beyond the newest traffic. The next step
   if the limit below is met in normal use.

## Limits

- The newest 20,000 spans of the window, or of the chosen project in it: with fifty projects one
  shared limit left each a few minutes of an hour. When there are more, the window is shortened to
  what they cover, `truncated` is set, the page says so, and the rates use the shorter window.
- Past 40 stops or 120 links there is no map, only a note to choose an application.
- Names are cleaned of control and direction characters and cut to 100 characters, on the server.
- Only applications that send OpenTelemetry traces appear. The page says so.

## Not in it

Live push of spans (the ten-second refresh is enough), alerts on spans, span search.
