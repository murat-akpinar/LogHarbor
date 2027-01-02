# LogHarbor HTTP API

Base URL: /api
All responses JSON. Errors use ProblemDetails (RFC 7807).

--- AUTH ---

Multi-user auth, enabled automatically once at least one user account exists, or once
directory sign-in is configured — an LDAP-only install legitimately has no local accounts,
and counting them alone left every endpoint open on a server that looked configured.
The first start seeds an 'admin' account, so a fresh install is never reachable without a
login; after that, accounts are managed under /api/users. Roles: admin (full access) and
viewer (read-only: GETs, /api/query/validate and /api/archive/hydrate only).
When enabled, all endpoints except ingestion, /healthz and /api/auth/* require a
session cookie; mutating requests additionally require the admin role, and all of
/api/users requires admin regardless of method. The SignalR hub /hubs/tail requires
the same session cookie (it streams log data).
Because every GET is open to a viewer, a response that would hand one a secret has to
say so at the endpoint. Two do: /api/apikeys never returns a token to anyone (it exists
once, in the POST that creates it), and /api/alerts masks webhookUrl for non-admins.

Session lifetime differs by where the account came from, and the reason is that only one
of the two can be re-checked. A local account is a row: deleting it, or changing its
password, ends its sessions on the very next request, and no endpoint changes a local
role at all, so its cookie keeps the scheme's 7-day sliding window. A directory principal has no row — their role is what
the directory answered at sign-in, and LogHarbor cannot ask again, because it binds as
the person signing in and never keeps their password. Their session therefore expires on
a fixed 12-hour deadline that does NOT slide: signing in again is the only re-check there
is, so it has to actually come round. Turning LDAP off ends every directory session on its next
request, and turning it back on does not revive them. Before this it slid, which meant an open tab renewed
a revoked admin's role indefinitely.

Seeding the first admin, on an empty user table only:
  LOGHARBOR_ADMIN_PASSWORD set  -> 'admin' with that password, ready to use
  not set, or under 8 chars -> the server does not start, and says which variable to set
There is no default password: with a known one, whoever reached a new server first chose the
admin password. Once an account exists the variable is not read and not needed.

mustChangePassword means the session can do nothing but change its own password: everything
behind the auth gate answers 403 "Password change required" until POST /api/auth/password
succeeds (which re-issues the cookie without the flag). /api/auth stays outside the gate, so
login, logout and the change itself keep working. Only a server first started before 2027-01
can have such an account: it was seeded as admin/admin. Sign in and change it.
LogHarbor:SeedDefaultAdmin=false turns the seeding off entirely (tests, and installs that manage
the user table themselves). Until an account exists or LDAP is on, such a server is open to anyone.

POST /api/auth/login     body { username, password, method? }
                         method: 'standard' (default, the local user table) or 'ldap'
                         (the configured directory, docs/ldap.md). A directory sign-in
                         creates no local account; the role comes from group membership
                         and is re-read on every login.
                         200: { authenticated, username, role, mustChangePassword } | 401
                         429 after too many attempts from one IPv4 address or IPv6 /64
POST /api/auth/logout    204
POST /api/auth/password  body { currentPassword, newPassword }  changes the caller's own password
                         and ends the account's other sessions; this one gets a new cookie
                         204 | 400 (newPassword under 8 chars, or same as the current one)
                         403 for a directory session, before any password is checked: its password is
                             in the directory, and a local account of the same name is another account
                         401 (no session, or currentPassword wrong) | 429, rate limited like login
A refused sign-in or a wrong currentPassword is one warning in the server log: the username, cut to
64 characters, and the client address, never the password. The address names X-Forwarded-For too when
the request carries it; that part is the client's own claim. A 429 is not logged. A directory sign-in
that succeeds as viewer is one warning too when not all nested groups could be read (docs/ldap.md).

GET  /api/auth/status    200: { "authRequired": bool, "authenticated": bool, "username": string|null,
                                "role": "admin"|"viewer", "mustChangePassword": bool,
                                "ldapEnabled": bool, "source": "local"|"ldap"|null }
                         ldapEnabled is readable unauthenticated on purpose: the login page has
                         to know whether to offer the directory tab before anyone has signed in.
                         source is where the session was signed in, named as in /api/users; null when
                         nobody is signed in or authentication is off.

--- USERS (admin only) ---

GET    /api/users      200: [ { id, username, role, createdAt, lastLoginAt, source } ]
                        (passwords never returned)
                        source 'local' — an account in the users table. id is its id,
                          createdAt is when it was created, lastLoginAt is null until the
                          first successful sign-in (a rejected password stamps nothing).
                        source 'ldap' — a directory principal that has signed in at least
                          once. id is null: there is no local row, nothing to edit or delete,
                          and the row grants nothing. createdAt is the first sign-in and role
                          is what the directory answered at the last one — the directory is
                          still asked again on every login (docs/ldap.md).
POST   /api/users      body { username, password, role }  201: User | 400 validation
                        (username: 1-64 chars [A-Za-z0-9._-]; password: min 8 chars;
                        role: 'admin'|'viewer'; the first user ever created must be admin)
DELETE /api/users/{id} 204 | 404 | 400 when deleting the last remaining admin

--- INGESTION ---

POST /api/events/raw
  Headers: X-LogHarbor-ApiKey: <token>, Content-Type: application/vnd.serilog.clef
  Body: newline-delimited CLEF JSON events, or Seq's {"Events":[...]} envelope
  201 Created | 400 invalid payload | 401 missing/invalid key | 413 too large | 429 rate limited
  Limits: MaxBatchBytes per request, MaxEventBytes per event, rate limit per API key

  X-Seq-ApiKey is accepted as an alias for X-LogHarbor-ApiKey (checked only when the latter is
  absent), which makes the endpoint wire-compatible with Seq sinks: Serilog.Sinks.Seq,
  NLog.Targets.Seq, seqlog, winston-seq all work by pointing them at LogHarbor
  (docs/ingestion-app.md).

  Every rejection here is recorded and readable at GET /api/stats/ingest-rejections — a 4xx
  otherwise leaves no trace on the server, and the client silently drops the batch.

  Both of Seq's body formats are accepted, distinguished by the body rather than Content-Type:
  a JSON object whose top level holds an "Events" array (and no CLEF @t) is the envelope,
  everything else is parsed as CLEF lines. Serilog and NLog send CLEF; seqlog and winston-seq
  send the envelope. 400 details name the position in the format that was sent — "line 2: ..."
  for CLEF, "event 2: ..." for the envelope — and no event of a rejected batch is stored.

Example CLEF body:
{"@t":"2026-07-13T10:00:00Z","@l":"Error","@mt":"Order {OrderId} failed","OrderId":123}

Example Seq raw events body (Timestamp required; MessageTemplate/Message/Exception mirror
@mt/@m/@x; Properties is the property bag; Renderings and EventType are ignored):
{"Events":[{"Timestamp":"2026-07-13T10:00:00Z","Level":"Error",
            "MessageTemplate":"Order {OrderId} failed","Properties":{"OrderId":123}}]}

POST /v1/logs
  OTLP/HTTP log ingestion (docs/ingestion-otlp.md). X-LogHarbor-ApiKey header;
  Content-Type application/x-protobuf or application/json.
  200 ExportLogsServiceResponse (partial_success when records were dropped or stored
  without most of their resource attributes; the limits are in docs/ingestion-otlp.md),
  400/401/413/415/429 as for CLEF ingestion.

POST /v1/traces
  OTLP/HTTP trace ingestion (docs/ingestion-otlp.md). Same header and encodings as
  /v1/logs; spans land in the spans table (read them via GET /api/traces/{id}).
  200 ExportTraceServiceResponse (partial_success.rejected_spans when spans were
  dropped for a missing id or for passing a size limit), 400/401/413/415/429 as above.

--- EVENTS (SEARCH) ---

GET /api/events
  Query params:
    filter   optional, LogHarbor filter expression (docs/query-language.md)
    from     optional, ISO-8601 UTC lower bound
    to       optional, ISO-8601 UTC upper bound
    count    optional, page size, default 100, max 1000
    afterId  optional, keyset pagination cursor (return events with id < afterId)
  200: { "events": [Event], "hasMore": bool }
  Ordered by id DESC, matching the afterId cursor exactly (gap-free pagination).
  Timestamps come from clients, so a late-arriving batch with old @t values may
  appear slightly out of timestamp order; ordering by timestamp with an id cursor
  would skip or repeat events, so id order wins.

GET /api/events/{id}
  200: full Event | 404

GET /api/events/export
  Query params: same filter/from/to as GET /api/events, plus:
    format  'json' | 'csv', default 'json'
    limit   default 10000, max 100000
  200: file download (Content-Disposition attachment), paged internally in the same
  order as the search. In CSV a ' goes before =, +, - or @ at the start of a cell, and
  after a ;, tab or line break inside one, to defuse spreadsheet formula injection from
  untrusted log content: Excel splits on ; where that is the system's list separator, as in
  Turkish. The JSON export keeps the exact text.
  409: the range contains archived days, named in the detail. They would be missing
  from the file with no visible gap, so the export refuses rather than writing a
  quietly incomplete download — extract them first (POST /api/archive/hydrate).

GET /api/search/suggest
  Query params: prefix (default ""), property (optional), each at most 200 characters
  Without property: 200 { "suggestions": [propertyName, ...] } — up to 10 distinct
    JSON property keys seen on recent events, matching the prefix.
  With property: 200 { "suggestions": [literal, ...] } — up to 10 distinct values seen
    for that property, matching the prefix. Each is written as the query language reads it,
    ready to follow `=`: 42 for a number, '42' for the same digits sent as text, 'O''Brien'.
    The prefix is matched without the quotes. Built-in fields (@Level etc.) are not covered.

--- SIGNALS ---

The title of a signal, an alert rule and an API key follows one rule: control and format
characters (zero-width and direction marks among them) and line and paragraph separators are
removed before it is stored, and what is left must be 1 to 200 characters, otherwise 400 on
`title`. Most emoji count as two, since the length is in UTF-16 units. Titles stored before this rule stay as they are until
their row is next saved.

GET    /api/signals              200: [Signal]
POST   /api/signals              body { title, filter }  201: Signal | 400 invalid filter
PUT    /api/signals/{id}         body { title, filter }  200: Signal | 404
DELETE /api/signals/{id}         204 | 404 | 400 when an alert rule still references the signal

--- ALERTS ---

Evaluated once a minute. An `at-least` rule (the default) fires a webhook POST when the
watched filter matches at least thresholdCount events within the trailing windowMinutes. A
`silence` rule (dead man's switch) fires when that filter matched at least once between
the rule's creation and the start of the window, but zero events within the window —
a once-alive heartbeat that stopped.

A rule watches exactly one thing, and says which by sending exactly one of two fields:
`filter` (its own expression, the usual case) or `signalId` (a saved signal, when the same
filter is also one you toggle on while reading events). Sending both, or neither, is a 400
on `filter`; so is an expression that does not parse, which is checked at save time rather
than left for the next evaluation pass to discover. A rule with its own filter needs no
signal to exist at all, so an install with an empty Signals list can still alert.

GET    /api/alerts        200: [ { id, title, signalId, filter, thresholdCount, windowMinutes,
                                    webhookUrl, isEnabled, createdAt, lastTriggeredAt, lastError,
                                    payloadFormat, condition, acknowledgedUntil, acknowledgedBy } ]
                                (signalId and filter: exactly one is set, the other is null)
                          webhookUrl is MASKED for a viewer: scheme, host and port, then "/…".
                          It is a credential, not a setting — a Slack or Discord incoming hook is
                          a bearer token in URL form, and other targets carry theirs in the query
                          string — and every GET is open to the viewer role. Admins get it whole.
POST   /api/alerts        body { title, signalId | filter, thresholdCount, windowMinutes, webhookUrl,
                                 isEnabled, payloadFormat?, condition? }
                          201: AlertRule | 400 validation | 400 duplicate title | 400 unknown signal
PUT    /api/alerts/{id}   same body  200: AlertRule | 404 | 400 (as above)
                          switching which of the two is sent moves the rule between them
DELETE /api/alerts/{id}   204 | 404

webhookUrl is validated as an absolute http(s) URL of at most 2048 characters (longer is a 400 on
`webhookUrl`; a longer one stored before this limit keeps working, but any edit to its rule,
disabling it included, must supply a shorter URL) and otherwise unrestricted: an admin may
point a rule at any address the server can reach, including hosts on its own network. That is
deliberate — an internal Mattermost or a script on the LAN is the ordinary case, and an
allow-list would break it for a threat the deployment already contains, since creating a rule
is admin-only and an admin can read the whole database anyway. Worth naming rather than
leaving implicit: the response body never comes back, but its status code does (a rule's
lastError reads "webhook answered HTTP 401"), so an admin can use it to learn what is
listening inside. Revisit if "admin" ever stops meaning "trusted with this server".
The address is never written to the server log: for Slack and Discord its path is the secret.
Redirects are not followed: a 3xx answer is a failed delivery, and lastError says to enter the
final address. The response body is not read, so delivery is judged by the status code alone.

POST   /api/alerts/{id}/acknowledge   body { minutes }   200: AlertRule | 400 | 404
DELETE /api/alerts/{id}/acknowledge                      200: AlertRule | 404

Acknowledging silences a rule until now + minutes (1 .. 10080, the same ceiling as a
window): the evaluator skips it entirely — before the count query — so no webhook is
sent and lastTriggeredAt is not touched. It is not disabling: the rule stays enabled,
nothing about its schedule changes, and the moment the acknowledgement expires it fires
again if the condition still holds. That is the whole point — the lever an operator
reaches for at 3am must not be able to leave a rule off forever. DELETE lifts it early.
acknowledgedBy records the session's username where the install has sign-in, and null
where it does not; an acknowledgedUntil in the past is an expired one and is honoured
by nobody. Both are mutations, so both need the admin role.

condition is 'at-least' (default; thresholdCount must be >= 1) or 'silence' (thresholdCount
is ignored and may be 0). webhookUrl must be an absolute http(s) URL (never a file path or
other local scheme). After firing (successfully or not) a rule cools down for one full
windowMinutes before it can retrigger, so a dead webhook is not hammered every evaluation
pass; a silence rule therefore re-fires once per window while the signal stays quiet.
payloadFormat picks the webhook body shape (default generic). In the generic payloads `filter`
is always what was evaluated, and `signal` is the signal's name or null for a rule carrying its
own filter; the slack/discord message names the signal where there is one and the filter text
otherwise:
  generic (at-least)  { rule, signal, filter, count, threshold, windowMinutes, from, to }
  generic (silence)   { rule, signal, filter, condition: "silence", count: 0, windowMinutes, from, to }
  slack    { "text": "LogHarbor alert '<rule>': ..." }
  discord  { "content": same message }   (paste a Slack/Discord incoming-webhook
                                          URL as webhookUrl and pick its format)

--- API KEYS ---

GET    /api/apikeys              200: [ { id, title, createdAt, isActive } ]  (never returns tokens)
POST   /api/apikeys              body { title }  201: { id, title, token }  token shown only here
DELETE /api/apikeys/{id}         204 (sets is_active = 0)

--- DASHBOARD / STATS ---

GET /api/stats/histogram
  Query: filter?, from, to, buckets (default 50)
  200: { "buckets": [ { "start", "counts": { "Error": n, "Warning": n, ... } } ] }

GET /api/stats/latency
  Query: filter?, from, to, buckets (default 50)
  Average and p95 of the Elapsed property, over the range and per bucket. The
  range figures are ranked over the same rows in one pass: a range p95 cannot be
  recovered from the bucket p95s. avgMs/p95Ms are null wherever nothing carried
  Elapsed - an untimed bucket is not a fast one - and `sampled` counts the events
  that did, so "nothing is timed here" is tellable from "everything was quick".
  200: { "avgMs", "p95Ms", "sampled",
         "buckets": [ { "start", "avgMs", "p95Ms" } ] }

GET /api/stats/summary
  Query: filter?, from, to  (same filter support as histogram, so dashboard
  cards and chart always describe the same slice)
  200: { "total", "byLevel": { level: count } }

GET /api/stats/heatmap
  Query: filter?, from, to
  Counts by (day-of-week, hour-of-day), both UTC; dayOfWeek 0 = Sunday.
  Searches hot + hydrated data; cells with no events are omitted.
  200: { "cells": [ { dayOfWeek, hour, count } ] }

GET /api/stats/ingestion-lag
  Query: filter?, from, to, lateAfterSeconds? (0..86400, default 60)
  How late the events in the range arrived, measured as ingested_at - timestamp: the
  dashboard's one answer to "is the x-axis of every chart above trustworthy?". An event
  whose own timestamp is in the future of its arrival is counted as skewed rather than
  as negatively late, because a client clock ahead of the server is a different fault.
  Percentiles are over the whole range, and worstTimestamp/worstIngestedAt name the one
  event that took longest so it can be looked up.
  200: { "lateAfterSeconds", "lag": { total, lateCount, skewedCount, p50Seconds,
                                      p95Seconds, maxSeconds, worstTimestamp,
                                      worstIngestedAt } }

GET /api/stats/ingest-rejections
  Query: days? (1..30, default 7)
  Ingestion requests that were turned away, so events a client believes it sent but that
  were never stored are visible without reading server logs. Aggregated per (api key,
  reason, UTC day) rather than per request: a misconfigured client retries forever.
  reason is one of unauthorized | rate_limited | invalid_payload | too_large |
  unsupported_media_type | write_failed. write_failed is the 5xx half — the batch was
  valid and storage failed (full disk, read-only mount), so unlike the others nothing
  on the client side is wrong and nothing there will ever correct it. apiKeyId 0 (apiKeyTitle null) means the request had no valid key.
  lastDetail is the server's own message, capped at 200 chars, and can quote the client's
  payload. Buckets are kept 30 days, independent of RetentionDays.
  200: { "rejections": [ { apiKeyId, apiKeyTitle, reason, day, requestCount,
                           firstSeen, lastSeen, lastDetail } ], "totalRequests" }

--- ANALYSIS ---

These endpoints share filter?/from/to (from/to required) and limit?
(default 20 unless noted, max 100), and search hot + hydrated data (same
UNION as /api/events). Results are ordered by count descending.
A property name in a parameter (property, routeProperty, ...), here and on the other
/api/stats endpoints, is at most 200 characters of [A-Za-z0-9_.], otherwise 400.

GET /api/stats/top-errors
  Query: also levels? (repeatable, default Error and Fatal)
  Groups events by (message_template, level); events without a CLEF @mt are excluded.
  200: { "errors": [ { template, level, count, firstSeen, lastSeen } ] }

GET /api/stats/top-exceptions
  Groups events by exception type = first line of the exception up to ':'
  (the whole first line when it has no colon).
  200: { "exceptions": [ { type, count, firstSeen, lastSeen } ] }

GET /api/settings/redaction
  200: { "properties": ["password"], "enabled": true }
  Property names whose values are replaced with "[redacted]" as events arrive, on every
  ingestion path (docs/redaction.md). Empty is the shipped state and means nothing is
  redacted. Readable by any session.

PUT /api/settings/redaction
  Body: { "properties": ["Password", " token "] }
  Saves the list, trimmed, lowercased and deduplicated — matching is case-insensitive and
  takes i, I, İ and ı as one letter, so two entries differing only in that are one rule. A letter and its
  combining mark match the composed letter (Unicode NFC), but both spellings are kept when both are
  sent. An empty list redacts nothing. 400 when `properties` is missing, null or holds a null, there are more than 50 names,
  a name is longer than 64 characters, or one holds a character that cannot be seen (control, zero-width and direction
  characters, variation selectors, fillers) or a space other than U+0020; the answer names the entry
  with that character written out (`pass\u200bword`). Admin only, like every mutation.
  200: the saved settings, in the same shape as the GET.

GET /api/stats/property-values
  Query: also property (required, [A-Za-z0-9_.] only -> else 400), limit? default 20
  Top values of one structured property among matching events.
  200: { "values": [ { value, count } ] }

GET /api/stats/traffic
  Query: from, to, project?, stop?, buckets (1..500, default 30)
  Every traced request of the window merged into one map, with its figures. Spans only
  (POST /v1/traces); a service that sends nothing but logs is not here.
  A request is one trace. It belongs to the window its entry span started in, and its
  name, durationMs and failed are the entry span's: a failed call it recovered from shows
  in stops/links and not in requests.failed.
  stop keeps the requests that passed through that service, database or third party, whole.
  project keeps the requests that touched a service of that project (service.namespace), whole,
  so a request between two projects is in both. project= with nothing after it means the
  services that name none; leave it out for all. stop is looked for among what project keeps.
  projects lists the ones seen in the window (100 at most, the busiest first in line, by name)
  whatever is chosen and however few spans were read, with ""
  for services without one. applications lists the services that reported a span in the window
  (busiest 100, by name), those of the project alone when one is chosen, whatever stop says.
  Two projects with a service of the same name share one stop until one of them is chosen.
  calls are arrivals at a stop; a service's internal spans are not counted. external: named
  only by its caller (peer.service, db.system.name, db.system, messaging.system).
  recovered: some calls failed, the last of them more than 5 minutes before `to`, and a call has
  worked since. False while none failed, and while nothing has worked since the last failure.
  In a window of 5 minutes or less it is always false.
  Limits: the newest 20,000 spans are read, those of the project alone when one is chosen, so
  a busy project does not shorten a quiet one's window. Past that truncated is true and `from` is later
  than asked for; requests before it are left out whole, so a rate must divide by from..to
  of the answer. Past 40 stops or 120 links mapTooLarge is true and both lists are empty.
  recent holds the newest 20 requests, hops their links in the order they were reached;
  a hop is failed when any call over it was, which the request may have recovered from.
  Names are stripped of control and direction characters and cut to 100 characters.
  200: { "from", "to", "truncated", "projects": [ string ], "applications": [ string ],
         "requests": { total, failed, p95Ms },
         "buckets": [ { start, total, failed, p95Ms } ],
         "stops": [ { name, external, column, calls, failed, recovered } ],
         "links": [ { from, to, calls, failed, recovered } ], "mapTooLarge",
         "recent": [ { traceId, start, name, service, durationMs, failed,
                       hops: [ { from, to, failed } ] } ] }

GET /api/stats/slow-operations
  Query: also property? (default Elapsed, [A-Za-z0-9_.] only), minSamples? (default 20),
         floorMs? (default 50), factor? (default 2.0); both finite, otherwise 400
  Operation groups (by message_template) whose p95 of the numeric `property` in [from, to)
  is >= factor x the group's own baseline p95, most-regressed first. Guardrails: a group
  needs >= minSamples timed events in each window and a baseline p95 >= floorMs. No global
  threshold; each group is compared to itself.
  The baseline is [baselineFrom, from): four windows of history, never more than 24 hours,
  the same rule /api/stats/findings uses. It is not all of history — that version rescanned
  the whole database on every dashboard load and got slower every day the server ran, and it
  also meant a wider range was judged against *less* history, because the baseline ended
  where the window began.
  200: { "operations": [ { template, baselineP95, currentP95, count } ],
         "timedOperationCount": N,        // groups with >= 1 timed sample in [from, to)
         "comparableOperationCount": N,   // groups with >= minSamples in BOTH windows
         "baselineFrom": "ISO-8601" }     // where "usual" starts, so a UI can say so
  timedOperationCount is 0 when no event in the range carries the property; when it is
  non-zero but comparableOperationCount is 0, no group has enough history in the baseline to
  compare against (widen the range — the baseline scales with it up to the cap). The two
  counts let the UI explain an empty list.

GET /api/stats/findings
  Query: from, to, routeProperty? (default Path), methodProperty? (default Method).
         No filter: a findings scan asks what the server noticed, not what you were looking at.
  What the server noticed by itself, most urgent first — no rule, no threshold, no setup. Four
  detectors, all of them compositions of the aggregations above over data already stored:
    went_quiet         a service that logged steadily across the baseline and nothing at all in
                       the window. The one shape an alert rule structurally cannot express: a
                       rule counts what arrived, so it can say "too many" but never "none".
                       now = 0, baseline = events per window it used to send.
    new_exception      an exception type with no occurrence anywhere before the window (baseline
                       is all of history here — a crash last seen in March is a returning crash).
                       now = count = occurrences; baseline = 0.
    failing_route      a route whose share of failed requests rose >= 5 points over its own
                       recent normal, with >= 20 requests in each window. A share, not a count:
                       a route that doubled its traffic doubles its errors with nothing wrong.
                       now/baseline = percent failed; count = errors in the window.
    slower_than_usual  the slow-operations test at its own defaults, over the same trailing
                       baseline that endpoint now uses.
                       now/baseline = p95 in ms; count = samples.
                       Two passes: against the four windows before this one, then — only if that
                       found nothing — the window's own first half against its second. The second
                       pass is what catches an episode that began inside the range, which is the
                       usual case when somebody picks "last hour" and it broke forty minutes ago.
  Baseline for the rate detectors is the 4 windows immediately before [from, to), capped at 24 h
  however wide the window — the same rule as /api/stats/slow-operations, in one place in the code
  (Core/Analysis/Baseline.cs), because "usual" answering two different questions in one product is
  the bug. The cap is both a cost and a correctness bound: four windows of a 24 h
  range is four days, which measured 9.9 s on a 494k-event server — longer than the dashboard's
  10 s live tick, so the band could never settle — and "usual" meaning the last four days is a
  claim any midweek deploy already falsifies.
  At most two scans run at once on the whole server; further requests wait for their turn.
  200: { "findings": [ { kind, subject, filter, now, baseline, count } ] }, at most 12.
  `filter` opens exactly the events the finding came from, and is what "make this an alert"
  hands to a rule (which no longer needs a saved signal — see ALERTS).
  Nothing is stored: no table, no scan schedule, no dedupe, no acknowledgement. A finding is
  never an alarm — it does not fire a webhook and does not turn the dashboard red. An automatic
  detector produces false positives, and spending an alarm's credibility on them would cost more
  than the detector is worth.

GET /api/stats/services
  Query: limit? default 50
  Per-service RED numbers. Service identity is the "service.name" property (OTLP
  resources) falling back to "Service" (CLEF/Seq senders); events carrying neither
  are excluded. errorCount counts Error + Fatal levels; p95ElapsedMs is the p95 of
  the numeric Elapsed property, null when no event of the service carried Elapsed.
  Ordered by total descending.
  200: { "services": [ { service, total, errorCount, p95ElapsedMs } ] }

GET /api/stats/service-status
  Query: source? default "service-probe" (max 200 characters), staleMinutes? default 5 (1..1440),
         limit? default 100
  Up/down for the host's own services, from the events tools/service-probe sends
  (docs/service-status.md). Takes the newest reading per (host, service) — readings
  without both properties are excluded — and derives a status against `to`, not
  wall-clock now, so a historical range reads as how things stood then:
    down       fresh reading with up = 0
    stale      last reading older than staleMinutes (service, probe or host is gone)
    unhealthy  fresh, up = 1, health = "unhealthy"
    unknown    fresh reading with no `up` at all (the probe could not ask)
    up         fresh, up = 1
  Ordered worst first in exactly that order, then by host, then service. 400 when
  staleMinutes is out of range or source is too long.
  200: { "staleMinutes": N, "asOf": "<to>",
         "services": [ { host, kind, service, status, state, health, lastSeen,
                         secondsSinceLastSeen } ] }

GET /api/settings/ldap
  Admin only, unlike the other settings: it describes somebody else's infrastructure —
  directory host, base DN, and the name of the group that grants admin.
  200: { enabled, host, spareHosts, port, security, baseDn, upnSuffix, userDnPattern, adminGroup,
         viewerGroup, nestedGroups, allowInvalidCertificate, usesDnBind }
  spareHosts lists up to two more servers of the same directory, in the order they are asked.
  Holds no password by design: LogHarbor binds as the user signing in, so there is no
  service account and nothing secret to store (docs/ldap.md).

PUT /api/settings/ldap
  Admin only. Same body; validated only when enabled is true, because a half-filled card
  saved with the feature off is someone still typing. 400 when: neither upnSuffix nor
  userDnPattern is set (nothing to bind as), userDnPattern has no {0}, both group names
  are blank (no directory user could earn a role), or host is not exactly one DNS name, IPv4
  or IPv6 address (errors.host; no scheme, port, brackets, zone, final dot or list, docs/ldap.md).
  The entries of spareHosts are checked the same way, each under its own position as sent
  (errors["spareHosts[0]"], errors["spareHosts[1]"]), which is also where a name that is already
  above it is refused, ignoring case. Empty or null entries are dropped. Left out, spareHosts keeps what
  is stored, so that a client from before it existed does not drop it; [] removes all.
  Whether enabled or not, 400 when security is not ldaps/starttls/none, port is outside 1..65535 or
  spareHosts has more than two entries.
  Saving enabled=true turns authentication on for the whole server even with no local
  accounts, and takes effect without a restart. Turning it off is a 400 while there is no
  local admin: nothing else would keep authentication on, and the server would open.
  200: the saved settings. The CA certificate below is neither part of this body nor
  changed by it.

GET /api/settings/ldap/certificate
  Admin only, like everything under /api/settings/ldap. The CA certificate(s) the directory's
  own certificate is checked against (docs/ldap.md).
  200: { certificates: [ { subject, issuer, notBefore, notAfter, sha256 } ] }
  Empty list = none uploaded. Times are UTC; sha256 is the fingerprint in hex without colons.
  500 when the stored one is damaged; sign-in is refused until it is replaced or deleted.

PUT /api/settings/ldap/certificate
  Admin only. Body: the file's raw bytes, PEM or DER, at most 64 KB; no form, no file name.
  PEM may hold up to 5 certificates (a root and its intermediates), and each must pass.
  Replaces what was stored and takes effect on the next sign-in, without a restart.
  200: same shape as the GET. 400 with errors.certificate saying which: empty, too large,
  holds a private key (PEM key or PKCS#12), not a certificate, not a CA, expired, not valid
  yet, or too many certificates. A refused file leaves the stored one in place.

DELETE /api/settings/ldap/certificate
  Admin only. 204, also when there was none.

POST /api/settings/ldap/test
  Admin only. Body: { username, password, settings?, certificate? }. Asks the directory what it would
  say about these credentials and creates NO session. Uses `settings` when sent, so the
  Settings card can test what is on screen before saving; falls back to the stored ones.
  400 when `settings` names an unknown `security` or a port out of range, or when the server to test,
  sent or stored, is missing or not one a PUT would accept; nothing is sent then.
  `certificate` is a CA certificate file not uploaded yet, base64, checked like the PUT above
  (same 400) and not saved; without it the stored certificate is used, with `settings` or not.
  200: { bound, succeeded, role, groups, groupsOmitted, nestedGroupsProblem, detail,
         certificateVerified }
  `groups` is for reading, not for matching: control and direction characters are removed, a name is
  cut at 512 characters and the list at 1000, and `groupsOmitted` says how many more there were.
  `role` was decided before that, on the complete list as the directory sent it. `detail` is cleaned
  the same way and its length is capped.
  `nestedGroupsProblem` is null, or why not all nested groups could be read (refused, too late, more
  than 10 pages of 1000); `role` and `groups` then rest on the direct groups and the nested ones that
  did arrive. A directory that finds none is not a problem. Cleaned and capped like `detail`.
  `certificateVerified` belongs to `bound`: false beside bound=true means nothing checked the
  directory's certificate, so any CA would have passed. That is so for security "none", and for a
  server started with "accept an untrusted certificate" on, whatever `settings` says.
  When TLS fails over the certificate, `detail` says why (issuer, expiry, name, none shown); for
  that the server connects to the directory once more, without credentials and for at most 5 s.
  A directory that does not answer ends the request after about 10 s with that as its `detail`.
  With spareHosts (left out of `settings`, the stored ones count) the answer also has
  `servers`: [ { host, passwordWithheld, and every field above } ], one for each server in order, after at
  most 24 s. The fields above are then those of the server a sign-in would stop at. The password is not
  sent to any server after one that did not accept it: `passwordWithheld` true means that one was only
  connected to, and is ready.
  `detail` names the reason a sign-in would fail — safe here and nowhere else, because
  this endpoint is admin-only. The login path answers 401 with none of it.

GET /api/stats/operations
  Query: routeProperty? default Path, methodProperty? default Method,
         statusProperty? default StatusCode (all [A-Za-z0-9_.] only),
         limit? default 50, trendBuckets? default 0 (max 120)
  Per-operation RED numbers. An event is grouped as a route when it carries routeProperty
  AND says what happened to the request — either a verb in methodProperty, or a 4xx/5xx code
  in statusProperty. It comes back with route filled and template set to "GET /orders/{id}",
  or to the bare "/orders/{id}" where no verb was logged (method null); anything else falls
  back to its CLEF message_template (method and route null), so jobs and probes stay on the
  list. A request log writes one template for every route it serves, which is why the route
  properties decide the grouping and not the template.
  The outcome is what separates a request from a remark about a path. "Slow request {Path}
  took {Elapsed} ms" carries a 200 and a duration: it is about that path, not about its
  traffic, and grouping it as a route would add a second row under the same name whose p95
  was measured over a different set of events. A line carrying 502 and no verb is the
  opposite — that request ended, and badly — and requiring the verb dropped exactly the
  traffic an operator comes here for: an application logging its failures from an exception
  handler (ordinary in Laravel, Django and Express) put every 5xx in the product into one
  "Request failed {Path}" row while the successes kept their routes. Such rows carry no
  Elapsed, so folding them in cannot move any route's p95.
  Property names differ per sink: Path/Method/StatusCode here, RequestPath/RequestMethod
  under Serilog's ASP.NET middleware, http.route/http.request.method/
  http.response.status_code under OTel.
  Ids are folded out of the path before grouping, so an app that logs the raw path
  ("/api/orders/41973") groups as "/api/orders/{id}" instead of producing one group per
  request. A segment is an id when it is all digits, or a hex/uuid run of 16 characters or
  more; a path that carries no id is passed through byte for byte, which is why an install
  whose sink already logs route templates sees no difference. Measured on 200k events:
  126,267 groups became 12, and the busiest route in the app (59,980 requests, absent from
  the response entirely because each of its rows held one hit) became the top row.
  trendBuckets asks for each row's shape over the window: trend comes back as that many event
  counts, cut on the same bucket arithmetic as /api/stats/histogram, or null when it was not
  asked for. It exists so a table of trend strips costs no requests of its own — the Requests
  page drew one histogram per row, which at fifty rows was fifty round trips that could not
  start until this endpoint had answered. The counts respect `filter`, so a table narrowed to
  5xx gets 5xx-only strips.
  folded says the route holds {id} placeholders this server put there. No event carries that
  text, so a filter built from a folded row has to match the pattern — replace each {id} with
  % and use `like` — while an unfolded row still filters with `=`.
  errorCount counts Error + Fatal levels; p95ElapsedMs is the p95 of the numeric Elapsed
  property, null when no event of the group carried Elapsed. Ordered by total descending.
  200: { "operations": [ { template, total, errorCount, p95ElapsedMs, method, route,
                           folded } ] }

GET /api/stats/user-activity
  Query: property? default UserId ([A-Za-z0-9_.] only), limit? default 50,
         trendBuckets? default 0 (max 120)
  Per-value activity for one user-identifying property: total events, Error + Fatal
  count and last-seen timestamp, grouped by the property (events without it excluded),
  ordered by total descending.
  trendBuckets works exactly as it does on /api/stats/operations: that many event counts
  per row, cut on the same bucket arithmetic as /api/stats/histogram, or null when it was
  not asked for. The Users page draws fifty strips, which was fifty histogram requests
  that could not start until this endpoint had answered.
  200: { "users": [ { value, total, errorCount, lastSeen, trend } ] }

GET /api/stats/queries
  Query: property? default commandText, durationProperty? default elapsed,
         connectionProperty? default connection (all [A-Za-z0-9_.] only),
         limit? default 50
  Groups events carrying the query-text property (SQL string) and aggregates the
  duration property per group; connection is the connection property's value when
  present. Ordered by total duration descending (untimed groups last). 400 when a
  property name contains other characters.
  200: { "queries": [ { value, connection, calls, errorCount, totalMs, avgMs,
                        p95Ms, lastSeen } ] }

--- TRACES ---

GET /api/traces/{traceId}
  The spans of a trace, ordered by startTimestamp then id, for the waterfall on the
  trace page. Session-gated, read-only; an unknown id returns an empty list, not 404.
  Spans are ingested via POST /v1/traces, retained by RetentionDays, and never archived.
  200: { "spans": [ { traceId, spanId, parentSpanId, name, kind, service, startTimestamp,
                      durationMs, statusCode, statusMessage, attributes, project,
                      attributesOmitted } ],
         "hasMore": bool }
  At most the first 5000 spans, and hasMore says when later ones were left out. They share 16 MB
  of attributes; past that the largest are left out: attributes is null and attributesOmitted
  true on those spans.

GET /api/traces/{traceId}/events
  The trace's logs as the timeline draws them: the newest 1000, by id descending, hot and
  extracted days together. An unknown id returns an empty list, not 404.
  200: { "events": [ { id, timestamp, level, message, messageTemplate, service, spanId } ],
         "hasMore": bool }
  message, messageTemplate and service are cut to 1000 characters. service is "service.name",
  else "Service", when that is text. Properties and the exception are not sent, as 1000 events of
  MaxEventBytes each are 250 MB; GET /api/events/{id} has them.

--- ARCHIVE ---

GET  /api/archive/segments                200: [ { day, filePath, eventCount, sizeBytes,
                                                   uncompressedBytes, status, hydratedAt,
                                                   lastAccessedAt, fileMissing } ]  newest day first
                                          fileMissing: the row is there but its .br file is not
                                          (a database restored without its archive directory).
                                          Those events cannot be produced; the UI shows the day
                                          as missing rather than offering to extract it.
POST /api/archive/hydrate                 body { from, to } (both required, ISO-8601)
                                          202: { segments: [ { day, status } ] }
                                          claims cold segments in range, hydrates in background.
                                          A day stays cold while its rows are still being
                                          deleted from the database after archiving
GET  /api/archive/hydrate/status?from&to  200: { segments: [ { day, status } ] }
GET  /api/archive/forecast                200: { databaseBytes, maxDatabaseBytes, sampleCount,
                                                observedHours, dailyGrowthBytes, daysUntilFull,
                                                oldestDay, status }
                                          Where the database file is heading, fitted over the
                                          sizes the hourly maintenance pass records.
                                          status: measuring (too little history; growth null) |
                                          steady (flat or shrinking; no date) | growing |
                                          at-ceiling (the size cap is dropping days now).
                                          daysUntilFull is null without a ceiling or when not
                                          growing. oldestDay is the day the cap would drop
                                          first. Read-only: it never takes a reading of its
                                          own, so polling cannot change the series.
GET  /api/settings/archive                200: { compressAfterDays, hydrationKeepDays,
                                                retentionDays, maxDatabaseBytes }
                                          All are 0 when the stored row cannot be read; nothing
                                          is archived or deleted until valid values are saved.
PUT  /api/settings/archive                body same shape  200: saved settings | 400 validation
                                          The day counts go up to 36500; compressAfterDays
                                          may be 0 (off), the other two start at 1.
                                          maxDatabaseBytes is optional and omitting it keeps the
                                          stored value — it arrived after the other three, and a
                                          client that predates it must not switch off a ceiling
                                          someone set. 0 disables; anything positive must be at
                                          least 64 MB, since a smaller cap would delete history
                                          every pass and still never fit. A stored ceiling
                                          that small is not kept: omitting it is then a 400.
                                          A negative stored one means off and is saved as 0.
                                          When the stored row cannot be read, omitting it is a
                                          400 too: the ceiling it held is unknown.

Note: GET /api/events responses always include "archivedDays": [ "YYYY-MM-DD" ] — the
cold (non-hydrated) archive days the requested range touches; empty when none. The
Events page turns a non-empty list into a banner offering to extract them, so a range
whose data is all cold never renders as an unexplained empty result; /api/events/export
refuses such a range outright (409) rather than writing an incomplete file.

--- BACKUP (admin only) ---

GET /api/admin/backup    200: application/zip, named logharbor-backup-YYYYMMDD-HHmmss.zip,
                         holding logharbor.db (VACUUM INTO, safe while the server runs; WAL
                         folded in, output compacted) plus archive/<segment>.br for every
                         archive segment on disk. A segment that retention deletes while the zip is
                         being written is left out, with a warning in the server log; any other
                         segment that cannot be read fails the backup. Listed segments whose
                         files were already gone are counted in a warning.
                         500: the database lists segments and none of their files is there, as when
                         the archive volume is not mounted. The server log has the folder's path.
                         Both parts are required: the database stores only the segments' file
                         names, so a database-only backup restores an instance that lists days
                         it cannot produce. Segments are already Brotli-compressed and are
                         stored in the zip without deflating them again.
                         409: another backup is being prepared or downloaded. One at a time,
                         because each is a full copy of the data on disk until its download ends.
                         Copies left in the temp directory by a killed process are deleted at the
                         next start; a downloaded zip kept there is not touched. Neither are
                         copies left by versions that did not do this yet, named
                         logharbor-snapshot-<32 hex digits>.db and
                         logharbor-backup-<32 hex digits>.zip: delete those once by hand.
GET /api/admin/backup/check
                         200: { "canStart": true }. Starts nothing and keeps no turn, so the
                         download after it can still be refused. For the Settings page: a browser
                         does not show why a download was refused.
                         409 and 500 as above. 507: the temp directory has less free space than
                         the used part of the database and the archive segments together, which is
                         the least a backup needs. GET /api/admin/backup itself does not check this.
                         Everything under /api/admin is admin-only even for GET
                         (AuthPolicy.RequiresAdmin). Restore steps: docs/deployment.md "Backup & restore".

--- NOT FOUND ---

Unknown paths under /api and /hubs return 404 ProblemDetails, never the SPA shell;
all other unknown paths fall back to index.html so client-side routes deep link.

--- CROSS-ORIGIN REQUESTS ---

/api (except /api/events/raw, which a key authorizes) and /hubs answer 403 "Cross-origin request
refused" to a page of another origin, accounts or not: another application on the same host shares
the site, so its pages would send the session cookie. Sec-Fetch-Site decides where the browser sends
it, else Origin has to name the same host and port as Host. A client that sends neither is let in.
Browsers send Sec-Fetch-Site only over HTTPS and to localhost, and no Origin with an <img> or a
link. So over plain HTTP another application's page can still start GET /api/admin/backup; it
cannot read the answer.

--- QUERY VALIDATION ---

POST /api/query/validate
  body { filter }
  200: { "valid": true } | { "valid": false, "error": "message", "position": n }

--- REALTIME (SIGNALR) ---

Hub: /hubs/tail
Client -> server: Subscribe(filter?: string)
Server -> client: EventsArrived(events: Event[])
Only events matching the subscribed filter are pushed, shortly after the sender got its answer. A
tail more than 1000 batches behind skips the oldest; they are stored and a search finds them.
403 to a page of another origin, as on /api (CROSS-ORIGIN REQUESTS).
The session is checked again before every push. A connection whose account was deleted, whose
password changed, or that was opened before authentication was turned on is closed and gets
nothing more; one whose cookie reaches its expiry is closed at that moment. Signing out ends the
stream of the page that did it, not one another tab already has open: the server keeps no list
of sessions, so a sign-out only removes the cookie.

--- HEALTH ---

GET /healthz    No auth. 200 when the server can still store events, 503 when it cannot.
                With a session (or on an install with no accounts at all):
                { "status": "ok"|"degraded", "writable": bool, "roomForABatch": bool,
                  "lastWriteFailure": ts|null, "eventCount": n, "dbSizeBytes": n,
                  "freeDiskBytes": n|null }
                dbSizeBytes is page count times page size, not the file length: the file lags
                behind until SQLite checkpoints the -wal into it.
                With none: { "status": "ok"|"degraded" } and the same status code. The endpoint
                stays open because the container HEALTHCHECK calls it without a session, but
                event count, database size and free disk are capacity facts about someone's
                server and do not belong to whoever can reach the port. The status code is
                unchanged either way — it is what curl -f acts on.
                Degraded when any signal fires, because none is sufficient alone:
                  writable  a real insert inside a rolled-back transaction. Catches a
                            read-only mount or lost permissions. It is one small row, so on a
                            full disk SQLite still fits it in a free page and this stays true
                            while real batches fail — measured.
                  lastWriteFailure  the most recent write_failed rejection. Not a guess about
                            the next write but a write that already did not happen; counts
                            against health for 5 minutes, so a fixed disk recovers without a
                            restart and a broken one does not flap.
                  roomForABatch  free space is at least MaxBatchBytes. Covers the disk that
                            filled while nobody happened to be sending: the probe's one row
                            still fits and the last real failure ages out, so without this
                            the server would go back to reporting ok on a full disk.
                freeDiskBytes is for the volume holding the database, found by deepest mount
                point — asking for the path root reported the host filesystem while /data was
                full. Null where the platform will not report it.
                The Dockerfile HEALTHCHECK curls this with -f, so a degraded container stops
                claiming to be healthy.

--- SWAGGER (admin only) ---

GET /swagger    interactive API docs (Swashbuckle), every environment; requires an
                admin session — anonymous 401, viewer 403. The session cookie is
                already in the browser, so "Try it out" executes real requests.
