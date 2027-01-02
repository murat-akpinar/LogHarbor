# The web UI, page by page

What each page shows and what you can do on it. How the UI is built is in
[frontend.md](frontend.md).

*[Türkçesi](web-ui_TR.md)*

Everything sits behind the login gate. The top bar is two zones: the page tabs, which scroll
among themselves on a narrow window, and a pinned group at the right edge that never scrolls —
**Send logs**, the EN/TR language toggle and sign out. There is one theme and it is dark; see
[docs/frontend.md](frontend.md) for why.

**Two controls behave the same on every page that has a time dimension** (Dashboard, Events,
Errors, Performance, Services, Users), top right:

```
[ ● Live ]  |  [ Last hour ▾ ]
```

- **Live** keeps a rolling window and refreshes every 10 s. It is on by default over the last
  hour, and the window you pick on one page stays on the next. On Events, Live is a real socket
  subscription (SignalR) and the dot
  shows the connection: green connected, amber connecting, red dropped.
- **Time range** picks a preset or a custom from/to. Choosing one leaves Live — an explicit
  window and "now" contradict each other — so the pair never shifts under your cursor.

Level colour is consistent everywhere, in badges, charts and chips: Verbose violet, Debug cyan,
Information blue, Warning amber, Error red, Fatal rose.

## Dashboard (`/`)

The page to leave open on a second monitor. A row of figures (events, error rate, average and p95
latency, active services), then four sections: **Activity** (volume, duration and requests on one
time axis), **Errors & performance** (top errors, top exceptions, busiest routes, slowest
operations), **Services & users**, and an **hour-of-day × day-of-week
heatmap** that shows when your system is actually busy.

Click a histogram bar to open Events for that slice; drag across the histogram to zoom into a
narrower window (that also pauses Live). Every card links to the page it summarises.

Two panels appear at the top only when they have something to say. **Worth a look** names what
changed without any rule asking for it: an operation that got slower, a service that went quiet.
**Ingestion rejected** counts requests LogHarbor turned away in the last 7 days. Those events are not in any chart below —
they were never stored — so this is the one place they show up.

## Events (`/events`)

The stream itself, and where you end up from every deep link.

- **Filter box** (press `/`): type a word like `timeout`, or the [filter language](query-language.md)
  like `StatusCode >= 500`, and Enter adds it as a chip beside the others. It suggests fields,
  operators and values as you type and remembers your last 10 filters. **+ Add filter** builds the
  same chips by clicking. Ready-made examples: [filter guide](filter-guide.md).
- **Level chips** narrow to one or more levels. Everything right of the `|` is your saved
  **Signals** — toggling them ANDs them into the filter.
- **The list** is virtualised and pages by keyset, so scrolling stays smooth at any depth.
  With Live on, new events prepend with a highlight; scrolling down pauses the prepend and a
  banner counts what is waiting.
- **Click a row** for the detail panel: identity chips that filter on click, a property tree
  (nested values collapse) with per-property filter/copy, the exception with its source
  location, "events around this" (±2 min), and the raw JSON collapsed at the bottom.
  If the event carries a trace id, **View trace** replaces the filter with `@TraceId = '…'` and
  draws the request as a waterfall — real OTLP spans when you send them, inferred from log
  timestamps when you don't.
- **Columns** adds any property as a list column, **Time** switches absolute/relative stamps,
  **Export** downloads the current filter + range as JSON or CSV.
- **Keyboard**: `/` focus search, `j`/`k` move the selection, `Esc` close the panel, `?` help.

## Errors (`/errors`)

What is failing, in two tables with a `new` badge on anything first seen inside the range:

- **Top errors** grouped by message template, so `Order {OrderId} failed` is one row no matter
  how many order ids it rendered. Click one to open its events.
- **Exceptions** grouped by type: count, trend, first and last seen, and **Source** — the
  `path:line` parsed out of the latest stack trace (.NET, PHP, Python and Node formats). Expand a
  row and the latest occurrence opens inline, together with the other events of its trace, so you
  read the failure in context instead of hunting for it.

## Performance (`/performance`)

What is slow, in two tabs: **Requests** and **Queries**. The open tab stays in the address.

**Slower than usual** tops the Requests tab: operations whose p95 in this window regressed past
their own baseline from before it. This is the one that finds a slowdown nobody reported yet.

**Requests** — HTTP endpoints as a RED table: events/min, error %, p95 `Elapsed` and a trend
sparkline per operation, sortable by any of them. Above it, a stacked **status-code chart**
(1/2/3xx, 4xx, 5xx) with an hour axis and a hover tooltip; clicking a legend chip isolates one class and
narrows the table with it. Rows deep-link to the matching Events search.

Feed it by logging `StatusCode` and `Elapsed` on your request-completed event — ASP.NET Core
and most frameworks do this out of the box.

Rows are grouped by route, and ids are folded out of the path first, so an app that logs
`/api/orders/41973` still reads as one `/api/orders/{id}` row rather than one row per order.
That matters more than it sounds: without it the busiest route in an application disappears
from the table entirely, shattered across thousands of one-hit rows, while its p95 is measured
over the two or three requests that happened to share an id.

**Queries** — your database work, grouped by SQL text: calls, total time, average and p95
per statement on the left; pick one and the right pane shows the full SQL, stat tiles, the connection, its
trend and recent occurrences, with a link into Events.

It reads EF Core's `Executed DbCommand` shape by default; if your logger names things
differently, change the property names (`commandText` / `elapsed`) at the top of the tab.

## Services (`/services`)

One row per service, identified by `service.name` (OTLP) or `Service` (CLEF/Seq): event rate,
error %, p95 `Elapsed`, trend. The quickest answer to "which service is having a bad day".

Above the table, a **status board** for the host's own services — systemd units and Docker containers —
if you installed [`tools/service-probe`](service-status.md) on a machine. One tile per
service: green up, red down, amber unhealthy or no heartbeat, grey "the probe could not tell".
Click one to read that service's whole up/down timeline in Events. No probe, no board.

At the top of the page, **Traffic** shows every request that sends OpenTelemetry traces on one live map: requests
per minute, failed share and p95 above it, the latest requests below. Busy calls are thick, failing
ones red until they have worked for five minutes (then marked with a green ✓), and new requests travel the lines, stopping short in red where a call failed. Pick an application, or click its box, to see only the
requests that pass through it; click a request to replay it; a failed one names the step it failed in and the error. A legend under the map explains the
colours: only red means trouble, a green ✓ means it works again, the others tell applications apart.

With several projects on one server, give each application its project and the page lists projects
before applications: `OTEL_RESOURCE_ATTRIBUTES=service.namespace=my-project`. Applications that set
none are under "No project".

## Users (`/users`)

This page is about the people appearing *in your logs*, not the accounts that sign in to
LogHarbor — those live under Settings, and a directory user has no row there at all.

The same shape, per user: events, errors, last seen, trend. `UserId` is the default grouping
property — type another one (`TenantId`, `AccountId`, …) to regroup. Deep links handle numeric
and string ids correctly.

## Alerts (`/alerts`)

A rule is a filter, its own or a saved signal's, plus a condition and a webhook, evaluated once a minute:

- **at-least** — fire when the filter matches N events within the window.
- **silence** (dead man's switch) — fire when a filter that *was* alive produces nothing for a
  whole window. This is what watches heartbeats: a service that stops logging, a probe that
  dies, a host that goes away.

Payload format is Slack, Discord or generic JSON — paste an incoming-webhook URL and pick the
matching one. After firing, a rule cools down for one window, so a broken webhook is not
hammered every minute.

The **Signals** tab holds saved filters, validated when you save them. They are toggles on
the Events page and the input to alert rules — anything you can type in the search bar can
become one.

## Settings (`/settings`)

The first tab says whether LogHarbor itself is healthy and can store events, and if not, why. Under that
are the free disk space, the database size and the number of events, and the last failed write if there
was one. When the server stops answering, the last figures stay, greyed and with their time.

The other tabs hold API keys (create, copy once, revoke), users and roles, and the archive section; a
one-click database backup is on the first tab. Archiving is how long before events are compressed, how long
extracted data is kept, when archives are deleted — plus the list of archived days with an
**Extract** button on each, which is how you bring a compressed day back into search.

Two derived lines sit under those fields. One spells out the time policy as a sentence
(`hot 0–1 d → compressed 1–7 d → deleted after 7 d`). The other turns the size ceiling into
a date: the hourly maintenance pass records the database size, and the page reports how fast
the file is growing and how many days of room are left before the oldest day starts being
dropped. A new install says it is still measuring rather than guessing from one reading.

**Worth setting a ceiling.** It ships at 0 (off), because a setting that deletes history
should not arrive unannounced — but the other three settings are all measured in *time*, and
time is the wrong unit for a disk. A chatty new service or a logging loop fills the volume long
before "delete after 365 days" comes due, and a LogHarbor that cannot write is worse than one
missing its oldest day.

Pick a number the server should never reach in normal running. Project the settled size first —
growth per day × days kept hot, plus the compressed tail, both of which the Settings page now
reports — then leave several times that as headroom, and check it is still comfortably under
the free disk. On the instance this was written against: 25 MB/day, hot for 90 days, so about
2.7 GB settled; the ceiling went to 10 GB, and the page answered "reaches the ceiling in about
396 days". That number being *past* the 365-day retention is the sign it is sized right — the
time policy still governs, and the ceiling only ever engages if something abnormal happens.

The last card on the Access tab is directory sign-in (LDAP / Active Directory): one to three servers, base DN, how the
username becomes a bind, and the two groups that map to admin and viewer. Nothing secret is
stored — LogHarbor binds as the person signing in — and a **Test** button asks the directory
about one username and password and shows the groups it returned and the role they earn,
without creating a session. With several servers it shows a result for each. Press it: a base DN one level too deep or a group spelled
differently in your domain is otherwise invisible until someone tries to sign in, and then it
is a 401 with no reason attached. Details in [docs/ldap.md](ldap.md).

The **My account** tab is there for everybody who is signed in, viewers included. A local account
changes its own password in it: the current one, then the new one twice, at least 8 characters.
That signs out the account's other sessions and keeps this one. An account that signed in through
the directory has no form here, because its password is kept and changed in the directory.

## Send logs (`/send`)

How to get data in, as a choice rather than a manual — reachable from the top bar at any time,
and linked from Settings, the first-run panel and the Dashboard's empty state.

Two named options (**OpenTelemetry**, **Serilog**) and a raw-HTTP fallback. Each carries its
snippet with this instance's own URL already in it, and — the part that makes it a page rather
than a link to these docs — **what actually arrives if you pick it**, field by field: level,
message, message template, properties, trace id, service name. Those lists are records of a
measurement against a live server, not a reading of the docs.

Pick a key from your list to have it named in the snippet, or mint one inline and the snippet
fills in the real token. It cannot fill in an *existing* key's token, and says so: a token is
shown once, at creation, and stored only as a hash afterwards.
