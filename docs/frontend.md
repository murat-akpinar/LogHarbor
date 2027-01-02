# LogHarbor Frontend

React 19 + TypeScript + Vite + Tailwind CSS. SPA served by the backend in production.

--- PAGES ---

/            Dashboard (home): a sectioned monitoring overview — a glance band of stat
             tiles, Activity (one timeline: volume, duration and requests as three
             lanes of a single time axis), Errors & performance (top errors, exceptions, slowest
             ops), Services & users, and an hour-of-day heatmap; a Live toggle
             auto-refreshes a rolling last-hour window. (/dashboard is an alias of /.)
/send        Send logs: how to get data in, as a choice rather than a manual — see
             SEND LOGS PAGE below
/events      Events page: filter chips and a box to type filters in, level chips, event
             list, live tail toggle, export (JSON/CSV)
/errors      Top errors (grouped by message template + level; rows deep-link to filtered
             Events), then the live exception feed (type, count, trend, first/last seen)
             with an inline context panel per row (latest occurrence + same-trace events)
/performance Two tabs (?tab=). Requests, the default: operations slower than their own
             baseline, the status-code chart, and the operations RED table (events/min,
             error %, p95 Elapsed, trend; sortable columns); rows deep-link to filtered Events.
             Queries (?tab=queries): split master-detail, left a sortable table (calls,
             total, avg, p95 per SQL text), right the selected query's detail
             (full SQL, stat tiles, connection, trend, recent occurrences,
             Events deep link); property names configurable (commandText/elapsed)
/services    The live map of all traced requests, then the host status board and the
             per-service RED table (event rate, error %, p95 Elapsed)
/users       Per-user activity (events, error %, last seen) for a chosen property
/alerts      Two tabs (?tab=). Alerts, the default: list, create, edit, delete alert rules
             (filter or signal + threshold -> webhook). Signals (?tab=signals): list, create,
             edit, delete signals
/settings    API key management, archive/retention settings, backup download
             (admin only), user management (admin only), directory sign-in
             (LDAP, admin only), health status, sign out, own password (?tab=account)

The nav bar scrolls itself horizontally when eight links do not fit; the page below
never scrolls sideways with it.
From 1024 to 1300px the links are set smaller and closer; at full size they need about 1300px
in Turkish, the wider language.
An address the menu no longer has redirects, with its query, to the page that took it over
(MovedTo in App.tsx): /exceptions and /analysis -> /errors, /requests -> /performance,
/queries -> /performance?tab=queries, /signals -> /alerts?tab=signals.
Nav order: Dashboard (home, /), Events, Errors, Performance, Services,
Users, Alerts, Settings — every link carries a small inline
line icon (components/icons.tsx). (A grouped left sidebar shipped 2026-07-25 and
was reverted the same day by user preference — the classic top bar stays; the
lens pages it introduced remain.)

Auth is enabled automatically once at least one user account exists (LOGHARBOR_ADMIN_PASSWORD
seeds the first admin on startup) OR once directory sign-in is turned on — an LDAP-only install
has no local accounts, and counting them alone left the whole server open. While enabled, a
login screen gates the whole SPA until the session cookie is issued (GET /api/auth/status
drives this, and its ldapEnabled decides whether the login page's LDAP tab is usable).
The gate asks once. When the session ends while a page is open, any request answered with 401 makes
it ask again (onSessionEnded in api/client.ts, set in App.tsx), so the sign-in form comes up
instead of "Authentication required" in every panel; a 401 is never retried. While the server does
not say who is signed in, the gate shows that error with a retry and not the app. When another
account is signed in than before in the same tab, the page goes to / and the cache is emptied
first: the address can hold the last reader's filter.
The login card carries a Standard / LDAP segmented control; the choice is remembered in
localStorage, and a remembered LDAP choice falls back to Standard when the directory is
switched off. A directory user has no row in the users table, so the Users page lists local
accounts only (docs/ldap.md).
Viewers see every page but mutating controls (create/edit/delete forms, API key and
archive-setting changes) are hidden; the Users section under Settings is admin-only.
Deleting a signal, an alert rule or a user, and revoking an API key, asks first (window.confirm)
and names the item. Saving archive settings asks too when they delete more than the stored ones:
a shorter retention, a lower or newly set database size ceiling, or later or no compression
while a ceiling is set. It compares what is sent with a fresh read, not with what the page loaded,
and reads once more after a yes: if the question has changed by then, it asks again.
Saving an alert rule, a signal or the archive settings reads the stored one again and sends it with
only the edited fields changed (lib/edits.ts for the first two), so what another admin changed
meanwhile stays; a field both changed gets the value saved last. If that read fails, nothing is sent.
In an alert rule some fields count as one, and editing any sends them all as they were on screen:
signal and filter; condition, count and window; webhook address and payload format.
API key names, usernames and the rejected-ingestion banner are shown without control and direction
characters. In the snippets on /send a key name also loses everything but letters, digits, spaces
and . _ : / - because they are pasted into a terminal, and zsh runs what follows a # comment.

--- FOLDER STRUCTURE ---

frontend/src/
  api/          typed API client (fetch wrappers per resource: events.ts, signals.ts, ...). client.ts
                gives up on a request after 30 seconds and says so; a timed-out query is not retried,
                nor is a refused one (4xx, except 408 and 429)
                Events and the stats pages keep the error of a failed request on screen until the server
                answers or the reader picks another filter or window; a rolling window is a new query
                every 10 seconds, and the error would leave with the old one (useStandingError). On the
                stats pages it takes the place of the numbers, and on Events of the rows, once the retries are
                over or the window moves on, so old ones do not pass for current ones (isOutdated in
                useStandingError). Numbers and rows of the last window fill in only while the same question rolls on, or is paused, and nothing has
                failed since the last answer. Another range, filter, status, property or project starts
                from a skeleton, and so does Live after a pause, whose window may be hours old. The
                last calls of a query and the latest occurrence of an exception do the same (useLatestEvents).
                A row's sparkline says "Not loaded" in the space of its bars, with the reason in its title,
                and holds a skeleton there until its first answer.
                A chart is not dimmed while the next window is on its way: it would blink every 10 seconds
  components/   reusable UI (EventRow, EventDetail, LevelBadge, SearchBar, TimeRangePicker)
  pages/        EventsPage, DashboardPage, ErrorsPage, PerformancePage, AlertsPage,
                SettingsPage, ...
  hooks/        useLiveTail (SignalR), useEventSearch and useStats (React Query), useLiveRange
  i18n/         typed TR/EN dictionaries (en.ts source of truth, tr.ts typed as Messages) + LanguageProvider/useI18n
  lib/          formatting helpers (dates, levels, status classes, colors, suggestContext)
  types/        Event, Signal, AlertRule, User, ApiKey, shared DTO types

--- LANGUAGES ---

The UI ships in English and Turkish. Language is detected from the browser on
first load (navigator.language startswith 'tr' -> Turkish), and an explicit
choice via the NavBar TR/EN toggle is persisted to localStorage
('logharbor-lang') and wins thereafter. Dates and numbers format with the
active language (Intl APIs). Not translated: log event data, level names,
query-language syntax and operator labels, and backend API messages.
Dictionaries live in src/i18n/ (en.ts is the source; tr.ts is typed as
Messages = typeof en, so a missing key is a compile error).

--- EVENTS PAGE ---

Search bar: filter expression input, validate on submit via /api/query/validate
Filter bar (components/FilterBar.tsx): chips, "+ Add filter", and a box that is always open
  (SearchBar.tsx; "/" focuses it). Enter turns the text into a chip beside the others. Words
  on their own are text to look for in the message; anything with a comparison, a quote or
  Has( is a query (typedFilter in lib/filterChips.ts). What chips cannot show, such as `or`,
  switches the bar to one line of text with the chips in front of it: `chips and (typed)`.
  The server checks the text first; a mistake is named under the box and the text stays. An
  answer that arrives after the box was replaced is dropped.
  A chip keeps a value as it was written, so `X = true` does not become `X = 'true'`.
  The boxes that take a filter or a value (ui/FilterInput.tsx) hold several lines: Enter applies,
  Shift+Enter starts a line. An edit leaves the other line breaks as they were sent, \r\n or \n
  (lib/lineBreaks.ts), because the filter compares exactly, and spaces at
  the ends of a value stay too. Chips and lists show a line break as a space.
Autocomplete: the field, then the operator, then the value, by where the cursor is
  (lib/suggestContext.ts). Inside an open quoted text only that text is completed: anything
  else would close it, and an event's value would run as a condition. For the same reason it
  is completed only at its end, with nothing or its closing quote after the cursor. A filter over
  10,000 characters gets no suggestions: the server refuses it anyway. Built-in fields,
  operators and levels come from lib/suggestions.ts, the rest from /api/search/suggest. Names
  the query language cannot read are left out: they come from events and could spell a
  condition of their own. When suggestions cannot be loaded, the chip editor drops the old ones and says so;
  a value typed by hand still works. Arrow keys pick, Enter takes a picked one and otherwise applies
  the filter, Escape closes the list and keeps the text. Values come as literals and
  go into the filter as such; the quotes are shown only where they tell the text '42' from
  the number 42. After = and <> a picked value replaces the quotes that are already typed, so the
  number goes in without it; like and contains take a text only. Values, earlier filters
  and chips are shown without control and direction characters (displayValue in
  lib/serviceMap.ts), and a chip is one line of at most 1000 of them; the filter uses the
  exact value.
Export: JSON/CSV links next to the time range picker build a GET /api/events/export
  URL from the current filter/range; the browser handles the download natively
  via the response's Content-Disposition header, no fetch/blob code needed
Level chips: quick toggles appended to the filter (@Level = 'Error'). They share the
  SeriesChip shape every legend on every other page uses (pill, hue dot, pressed
  state); they were bare words until 2026-07-31, which is what a label looks like,
  not a control. The dot takes the level's own hue, not the chart neutral — a chip
  that says "Information" names a level rather than drawing it.
Search history: last 10 committed filters (localStorage, per account) shown as a dropdown when
  the bar is focused and empty; clicking one re-applies it without re-validation.
  Applying a filter closes it, or it would cover the level chips, until the bar is
  clicked or typed in again
Volume chart (2026-07-31): a Histogram over the page's OWN filter, in a well between
  the chips and the stream. The stream says what happened, the chart says when — and
  it carries the filter, so narrowing the search reshapes it, which is why it belongs
  here rather than being a second copy of the dashboard's. Clicking a bar narrows the
  range to it and dragging across bars zooms, the same two gestures the dashboard
  timeline answers to; both leave live mode, because a chosen slice contradicts it.
  It carries no legend: the level chips directly above it are already its colour key.
  With no range picked the window is the last 24 hours, anchored on the newest
  matching event when that is older than 24h — otherwise a server that stopped
  receiving on Friday draws an empty chart over a full list, which reads as a broken
  chart rather than as an idle server. Anchored on the search results and not the live
  tail, or in live mode the window would slide out from under the reader every few
  seconds. The block renders nothing when no bucket has anything in it.
Event list: virtualized, newest first, infinite scroll via afterId keyset paging.
  Full-bleed, alone among the pages: a stream is read by scanning it and has to fill
  the window, so it takes no section plate. ROW_HEIGHT is 32px (was 40 until
  2026-07-31, which spent a quarter of every screen on air).
  One scrollbar, and it is the page's (2026-08-04): the filter bar and the chart scroll
  away with the rows instead of holding their own bands while a strip in the middle
  moved. VirtualizedEventList is therefore not its own scroller — it is handed the
  page's (scrollRef) and measures its window off that one: how far the rows have passed
  the scroller's top edge, and how much of them the viewport holds. Both ends are
  watched with a ResizeObserver, because the header above the rows grows and shrinks
  (a chart appearing, a banner, chips wrapping) and that moves the window with no
  scroll event to announce it. Two things stay put while the page moves under them: the
  column header (sticky, once the filter bar is gone) and the "N new events" bar, which
  is the way back to the live head and used to scroll out of reach.
  "At the top" — what pauses the live tail — is the page's scroll position now, so
  scrolling down to read pauses the stream whatever is on screen above the rows.
  While the live window rolls the rows stay until its answer comes, and that answer goes on
  top of them: loaded pages are not asked for again, and rows older than the window leave. At
  the top the list keeps its length. A reader who has scrolled keeps every loaded row and stays
  on the one at the top of the screen; a gap of more than a page is filled first, up to 5,000
  events, beyond which the list starts over. The "N new events" bar takes no height, or it
  would push the rows when it appears. Another filter, level, signal or range, and Live after
  a pause, start at the top from the loading state.
Event row: timestamp, level badge (color-coded), rendered message
Custom columns: "Columns" picker adds event properties as extra list columns
  (localStorage, rendered client-side from each event's properties JSON)
Timestamps: toggle between absolute and relative ("2 min ago",
  Intl.RelativeTimeFormat, localStorage; relative view re-renders every 30s)
Keyboard shortcuts: / focuses search, j/k move the selection, Esc closes the
  detail panel, ? toggles a shortcut help overlay
Search term highlight: quoted free-text terms and contains values from the active
  filter are wrapped in <mark> (amber background) inside message and exception text;
  terms extracted client-side from the filter string, no backend involvement. A term over
  1000 characters is searched for but not marked, and only the first 1000 matches in one
  text (10 in a source line of a stack trace) are: more of either could freeze the tab
Row click: expands EventDetail with a syntax-highlighted property tree (nested
  objects/arrays collapse via native details/summary; React text nodes only,
  log content is untrusted) + raw JSON. It is a 28rem drawer, at most the width of the
  screen, down the whole right side of the page (2026-08-04), outside the page's scroller so it holds still while
  the page moves: the filter bar and the chart pass behind it rather than pushing it
  down to whatever height was left under them. The list is padded by the drawer's
  width while it is open, so no row is read through it. It sits on surface-float, not
  the 6%-alpha plate surface it used while it was part of the row: the moment it
  floats over the histogram, a plate you can read the chart through is a plate you
  cannot read.
Beside the StatusCode chip stands what a known 4xx or 5xx means (statusMeaning in i18n); an
  unknown code and one that did not fail get nothing.
When the event carries a trace id, EventDetail shows it with a "View trace" button
  that goes to the trace's own address, /events?filter=@TraceId = '<id>' (all events of that
  request), the one Services and Errors link to (traceUrl in lib/trace.ts): the drawer closes and
  level chips and signals are cleared, so a trace looks the same wherever it was opened. Each
  visit to /events starts the page afresh, so the menu entry leaves a trace.
The address holds what the list shows: ?filter= and ?level=Error,Fatal, rewritten in place as
  they change, so a reload, a shared link and the back button bring the same events. Left out on
  purpose: the time window (see the shared window below; the from/to a link came with stay until
  another window is chosen) and signals, whose id in an old link may no longer exist.
Trace timeline: when the search text is exactly @TraceId = '...' (what "View trace"
  applies), a waterfall panel renders above the list. Level chips and active signals
  keep narrowing the list underneath it but do not close the panel — they are AND-ed
  into the query, not into the question of which trace is open, and matching them too
  meant a signal left "View trace" drawing nothing. The panel always shows the whole
  trace; the list below it is what the filter says. When the trace has real spans
  (GET /api/traces/{id}, ingested via OTLP /v1/traces) it draws a real parent/child
  waterfall: rows nested by parent_span_id (orphans and cross-service parents treated
  as roots; spans that name each other as parent are opened at one of them), bars from each span's actual start + duration, error-status spans tinted
  red, and the trace's log events overlaid as dots on the matching span (spanless ones
  on a trailing "(no span)" row). Clicking a span opens its detail (service, kind,
  status + message, attributes JSON); clicking a dot fetches that event whole
  (GET /api/events/{id}) and opens its detail, unless another one was opened or closed meanwhile.
  When the trace has NO spans (log-only senders), it falls back to a waterfall inferred
  from log timestamps: one row per span_id, bounds from the span's earliest/latest
  event (a lower bound on real duration), a dot per event. The logs come from
  GET /api/traces/{id}/events, without properties or exceptions; with or without spans, a
  note says so when there are more than the newest 1000 it returns, as the failure count
  covers only those. Another note says so when the trace has more than the first 5000 spans,
  as its figures leave out the later ones. Logs or spans that could not be loaded are
  reported in the panel with the reason and a retry, and whatever did load is still drawn.

  Restyled 2026-07-31 — reported as "zaman çizgisi vardı ama anlaşılmıyordu, katman
  katman yap". Four things were missing, and they were the four a trace is opened for:
    * WHICH CALL RAN INSIDE WHICH. Indentation at 12px is a convention the reader has
      to already know and could not see anyway. SpanTimeline draws rails now: one
      vertical rule per ancestor level plus a stub into the row's own label, the same
      drawing a file tree uses, for the same reason. The indent stops at 8 levels, where
      the names would start leaving their column; deeper rows carry their level as a number.
    * WHERE EACH CALL STARTED AND ENDED. The bar was an 8px translucent sliver at 40%
      opacity. It is drawn like every other bar in the app now (lib/series barFill),
      with a brighter cap at each end so both edges are marks rather than fades.
      The gridlines are one layer behind all rows, on the same columns as the axis, so a
      long trace does not grow with the zoom and a bar starts exactly at its time.
      The well sits on surface-read, because bars scroll under its pinned axis, names and
      durations, and a translucent surface let them show through the text.
      The axis corners are pinned sideways as well, so its labels slide under them. A
      label is shifted by its own position, not centred, to keep the first and last whole.
      The playhead slides under the axis and the columns too, and the mouse cursor is not
      drawn over a column, because the time behind it is out of sight.
    * WHERE IT WENT WRONG. Error spans take barGlow and error/fatal dots are lit, so
      the failure is findable before a label is read — the same "only trouble glows"
      rule the histograms follow.
    * WHAT THE WHOLE THING COST. The panel header names the root span's operation,
      then three chips: total duration, span count, and failures in red when there are
      any. Those are the numbers somebody opens a trace to find, before reading bars.
  Added 2026-12-31, on traces with real spans (components/SpanTrace.tsx):
    * WHERE THE REQUEST WENT. A service map above the waterfall (lib/serviceMap.ts for
      the stops, lib/serviceMapLayout.ts for where they stand). A stop is a service that
      reported a span, or the far end of a client/producer call that nothing answered,
      named by peer.service, db.system.name, db.system or messaging.system; those are
      drawn dashed. A line that skips a column gets a lane of its own there, because
      run behind a stop it reads as a call to it. No map when the trace never left one
      service.
    * WHY IT FAILED. When a top span failed, a line above the map names the step it failed in
      and that step's message (failedStep in lib/trace.ts): down through the failed child that
      ended last. The message is the span's status message, else its last Error/Fatal log. A
      failure the request recovered from is not named. "Open step" shows its detail.
    * REPLAY. One playhead for the map and the bars (hooks/usePlayback.ts), always six
      seconds long. A dot goes out and back over each running call. Nothing plays until
      asked, and opening another trace starts over.
    * WHAT TO FIX FIRST. The step with the most time of its own, children subtracted;
      the longest span is always the root and says nothing.
    * Each service has one colour in the map and in its bars (STOP_COLORS), in the order
      the request reached them; the seventh and later are grey. Failed is always red.
    * LIMITS. Past 500 spans, 40 stops or 120 links there is no map and no replay, and a
      note says so: spans come from outside, and one crafted trace could freeze the tab.
      A span whose attributes the server left out (attributesOmitted) says so in its detail.
  LABEL_W and DURATION_W are exported because the cursor test does the same pixel maths;
  a copy of the number in the test went stale the moment the label column grew.
Live tail: the shared Live control connects to /hubs/tail with the current filter (its dot
  carries the socket state: green connected, amber connecting, red dropped); new events prepend
  with a highlight. The search brings the same events every 10 s; the page lists each id once,
  newest id first
Time range: the picker beside it sets from/to and drops out of live, as everywhere else
Archived range: no notice on this page — the archived-day list and its Extract
  button live on the Settings page (search silently covers hot + hydrated data)
First-run onboarding: when the server has no events at all (empty result with no
  filter, level chips, signals or time range active), the list area shows a
  "send your first log" panel instead of an empty table — inline API key creation
  (admins; viewers are told to ask one), copy-paste curl / Serilog / OTel snippets
  with the origin and created key filled in, and a 5 s poll on the events query so
  the panel replaces itself with the list the moment the first event arrives

--- LIVE + TIME RANGE (EVERY TIME-RANGED PAGE) ---

One control group, top right of the page header, in the same place on Dashboard, Events,
Errors, Performance, Services and Users: [Live] | [time range].
Both stay visible in both states — picking a range leaves live mode rather than making the
picker appear, so the row never shifts under the cursor.

components/LiveRangeControls.tsx composes it; hooks/TimeRangeProvider.tsx owns one window and one
live flag for the whole app (mounted inside LoginGate, read through hooks/useLiveRange.ts), so narrowing the
window on one page and clicking through to another keeps it. Nothing polls: `now` advances
every 10 s while the window rolls, the range is part of every query key, and React Query
refetches because the key changed.

The window is one of two shapes, and live is a separate flag:
  * rolling — a width that follows now, carrying the preset that named it. Every page opens
    here, on the last hour, live: whoever has set nothing gets that, every sign-in and every
    reload — a log viewer that shows nothing moving until it is switched on reads as broken.
    The presets set this shape, so "Last 6 hours" still means the last six hours ten
    minutes later, and every page's picker prints the same name rather than two dates.
    They are 5m, 15m, 1h, 3h, 6h, 12h and 24h (lib/timeRange.ts). A week is deliberately
    not among them: this is a log reader's ladder, and it stops where a window nobody
    scrolls through starts — a longer stretch is two dates, typed.
    Picking a preset does not leave live — a rolling window *is* "now", only wider.
  * fixed — two ends that hold still: typed into the picker, brushed out of a chart, arrived
    in a ?from=&to= deep link, or frozen by pressing Live off. This shape does leave live.
Pressing Live off freezes the window that was on screen, not one pinned at sign-in; pressing
Live again rolls at the width it was paused on, so a paused six-hour window resumes as six
hours. A ?from=&to= deep link opens paused on those two ends — that window was picked.

Events is the exception in kind, not in placement: its Live also subscribes to /hubs/tail.
It has no h1, so the group sits at the right of the search-bar row — that row is the header.

--- SECTIONS AND WELLS ---

Every page is built from the same two pieces. A SectionBlock (components/ui/SectionBlock.tsx)
is the plate: a border, a small icon square, the section's name, an optional one-word fact
beside it (a count, "2 not up") and an optional pill linking to the page that holds the whole
of what it samples. A Panel (components/ui/Panel.tsx) is a well sunk into that plate — no
frame of its own, just a change of surface.

The frame belongs to the section and nowhere inside it. A page of individually framed cards
reads as a pile of boxes with nothing saying which belong together; a page of named sections
reads as answers. Dashboard, Errors, Performance's Requests, Services and the settings tabs name
their sections; Users and Queries take the plate with no header, because repeating the
page's own h1 or tab over its only table names nothing. Tables live in a well with
`overflow-x-auto`, charts in a padded well, and figures inside a well go one surface lighter
again (the query detail's tiles) rather than taking a border.

--- STACK TRACES (lib/stackTrace.ts + detail/StackTrace.tsx) ---

The exception panel reads the trace instead of printing it. What an operator wants
from sixty lines is the first one that belongs to their own code; everything else
is context they open only if that is not enough.

lib/stackTrace.ts parses the raw text into frames. The runtime is decided by
counting, not sniffing: each of the five readers (.NET, Node/V8, Python, PHP,
Java) is run over every line and whichever recognises the most wrote it — a
first-line guess misreads a .NET trace whose top frame carries no file. Each frame
is classified app / vendor / internal from the file path alone (/vendor/,
node_modules, site-packages, .nuget, .m2, gradle caches...), with package prefixes
(System., Microsoft., org.springframework., Illuminate) as the fallback for frames
that carry no path at all. There is no per-application namespace setting to fill
in: the path markers answer it, and a form nobody fills in answers nothing.

Parsing is lossless — every input line comes back as header, frame, frame detail
or trailer, and a test asserts the count per runtime. A viewer that might be
dropping lines is one nobody can trust, which is also why the raw text stays one
click away under "Raw trace".

The viewer marks the culprit (the topmost app frame) with an accent rule, keeps
app frames open, and collapses runs of more than two non-app frames into one
"N frames elsewhere" row. A trace no reader recognises is drawn exactly as before,
as text under the old path:line pill (lib/exceptionLocation.ts, which the backend
mirrors for the Errors page's Source column). Either way a long one scrolls in a box of
its own that takes a tab stop (detail/LongText.tsx), the opened raw trace inside it.

--- SETTINGS: HEALTH CARD ---

Settings -> Server (components/settings/HealthCard.tsx) answers whether LogHarbor itself is well, whether it
can store events and how much room is left: a verdict in words with a mark, over three figures (free disk,
database size, events). It asks /healthz every 30 s while the tab is visible. The verdict is one of:

  healthy             status "ok" in an answer of this or the last poll
  problem             a 503 with a health body: what its fields say is wrong (healthReason), from the first such
                      answer on and not after the retries, and with the figures of that answer
  could not be read   no health answer, after the retries: the reason, and the last figures, greyed and dated
                      (also an answer that is not LogHarbor's, lib/health.ts, and a failed one that says "ok")
  out of date         the last answer is over a minute old, or a poll is being retried; figures as above
  the raw status      a status the page does not know, with a neutral mark, never as healthy

The last failed write is named whenever the server reports one, also when it is healthy again. There is no
percentage of the disk: the API gives the free space, not the size of the disk. Free space the server does not
report says so. The figures are wells inside the section (ui/Figure.tsx, also on Storage); StatTile is the
plate for figures that stand on the canvas.

--- SETTINGS: REDACTION CARD ---

Settings -> Ingestion -> Redaction (components/settings/RedactionCard.tsx) edits
the property deny-list from docs/redaction.md. Deliberately a list of chips rather
than a text area: every entry permanently destroys data on the way in, so each one
is its own object, added on purpose and removable on sight. The usual names are
offered as one-click suggestions, nothing is saved until Save (typing must not
start deleting data), and a viewer sees the list without the controls. A name typed with
İ is listed with a plain i, and one that differs from a listed name only in case or in the
form of an i is not added: the server matches them as one. The card then names the entry that is
already there and keeps what was typed.
Characters in a listed name that nobody sees, and unusual spaces, are spelled out (`pass\u200bword`,
spellOutName in lib/visibleText.ts, the same set as on the server): dropped, the entry would read as a name it does not match. The server refuses a
list with such a name, and the card shows its message.
The card keeps only the names added and removed. Save reads the list again and applies
them to it, so a name another admin added meanwhile stays; if that read fails, nothing
is sent.
The card ends with what redaction does not reach — already-stored events, free
text, exception stack traces — because a card that reads as "secrets cannot be
here" would stop people looking where it cannot clean.
A redacted value draws in the warning colour wherever an event is read
(detail/PropertyRows.tsx, JsonTree.tsx and the identity chips in EventDetail.tsx), and
neither that row nor that chip offers a filter action: every redacted value is the
same placeholder, so filtering by it would select the redactions rather than anything
about the event. A property whose name the filter language cannot spell (`Order-Id`, `A
= 1 or B`) has no filter action either (isFieldName in lib/filterChips.ts): written into
a filter, the name would be read as a condition or refused.

--- SETTINGS: MY ACCOUNT ---

Settings -> My account (?tab=account, the last tab) is offered to every signed-in account while
authentication is on. Which view it shows follows source of GET /api/auth/status: the password form for
"local", one sentence for "ldap", neither for anything else. The form is components/PasswordForm.tsx, the same
one the login gate shows for a seeded password. What the client can know (length, same as before, repeated
wrongly, a 401 or a 429) it says itself in the reader's language.
A 401 here means a wrong current password or a session that is gone. The client asks for the status after
every 401, and its answer decides whether the login gate takes the form away.
The passwords are in the form's own state and nowhere else: useChangePassword is not a mutation, because
React Query keeps the variables of one in its cache.
A sign-out waits for a change that is under way (same file): the answer to the change carries a new session
cookie, which would sign the user back in. That covers one browser tab, not a sign-out in another.

--- SETTINGS: DIRECTORY SERVERS ---

The card has three server fields over two settings: host, and spareHosts for the second and third. A gap
is sent as it is and closed by the server. A 400 about one of them is shown under its field (fieldErrors in
api/client.ts reads the server's errors, by field name) until one of the three is edited; beside the
button it only says to check them, together with what is wrong elsewhere. With more than one server the Test
result is a list with one entry each (LdapTestOutcome.tsx), also for one that was not sent the password.

--- SETTINGS: DIRECTORY CA CERTIFICATE ---

Settings -> Access -> Directory sign-in (components/settings/LdapCard.tsx) holds the
CA certificate in an area of its own (LdapCertificate.tsx), beside the form from 1280px and
below it on narrower screens, and outside it: it is stored by its own request, so "Save directory settings" must not look as if
it included the file. A chosen file is only held in the card until Upload; the card says
so, and Test sends it along. With the connection set to plain it is neither offered nor
sent. Deleting, and uploading over a stored one, ask first (window.confirm); both work for a
stored one that cannot be read. A Test result is shown only while the inputs it was given
for are unchanged. A success over LDAPS or StartTLS whose certificate nobody checked
(certificateVerified false) carries a warning.

--- LOADING, EMPTY AND FAILED (components/ui/States.tsx) ---

Three shapes, shared by every panel that fetches; the words stay per page.

ErrorState   the message (the server's own ProblemDetails detail wherever there is
             one) plus a "Try again" wired to that query's refetch. A failed panel
             used to print its message and stay dead until the reader guessed to
             reload the page. A message without spaces breaks anywhere, here and in
             the one-line errors under a form, so its end stays on screen.
EmptyState   title, optional description, optional page icon and action slot,
             centred in the space the data would have filled — an empty well with
             one sentence in its top-left corner reads as a table that failed.
TableSkeletonBody / Skeleton
             the shape of what is coming. The table keeps its header and swaps its
             whole <tbody>, so nothing jumps when rows land.
HeldSpace    keeps the height of the last answer while the next is on its way, so what is below
             does not jump and come back after another range, status code or box. It keeps the
             height only, never the old numbers. Used on Dashboard, the Requests tab and Traffic.

The skeleton is the one that fixes a real defect rather than tidying: a pending
table and an empty table were both nothing at all, and React Query holds "pending"
for seconds while it retries a failed request — so "still loading" and "nothing
here" looked identical. The pulse lives on the one <tbody>, not on each cell,
because test/perf-check counts how many elements animate at once.

A number nobody has given yet is not 0. Until the first answer, and after a failure, a
section's count and a tile read "—", a chart's chips carry no number, a tile compares
nothing with the previous window, and a chart holds a skeleton as tall as its plot, over its time axis. What is
silent when there is nothing to say shows that it is still asked for: a bar in the place of a
tile's change and of the status codes, "Checking which ones are new…" in the header of both
tables on Errors. The
status stacks (dashboard and Requests tab) wait for every class they draw: a stack missing
one reads as a complete one.

--- LEVEL COLORS ---

Colors come from theme tokens, not per-component Tailwind classes: --color-level-fatal,
--color-level-error, --color-level-warning, --color-level-information, --color-level-debug,
--color-level-verbose, defined once in src/index.css (see DESIGN TOKENS below) and consumed
via lib/levels.ts (LEVEL_TEXT for text, LEVEL_BAR for bars/badges, LEVEL_HEX for chart fills,
which can't read a CSS variable back).

Every level owns a hue, so severity is readable from color alone: Verbose violet, Debug cyan,
Information blue, Warning amber, Error red, Fatal magenta.

Fatal was a rose next to Error's red until 2026-07-31, and the two were not tellable apart —
CIEDE2000 5.8, which is close enough to read as one colour in a stacked bar or a three-letter
code. Magenta #ff4d9e is 16.8 from Error and stays clear of the rest of the palette (59 from
Warning, 26 from Verbose, 22 from the p95 series). It is not a *darker* red because this canvas
is near black: "worse" cannot be expressed as "dimmer" here, and the deep crimson that was
measured against it fell to 4.1:1 contrast, under the 4.5:1 every level holds.

One palette, one meaning per hue, wherever a hue appears: blue reads, green creates, amber
changes, red destroys or fails. HTTP methods borrow the level hues on that rule (GET/HEAD blue,
POST the accent green, PUT/PATCH amber, DELETE red) rather than owning a palette of their own,
so a method beside a level chip is not a second colour language to learn.

Charts are the exception, and deliberately: LEVEL_CHART draws everything below Warning in one
neutral so color in a chart means trouble and nothing else. Method colors are never carried into
a chart - most events are not requests, and a red bar that might mean DELETE would stop meaning
failure, which is the only thing a chart color is there to say.
The low three are told apart by hue rather than by lightness. They were muted greys until
2026-07-25; distinguishing them at a glance beat keeping Information quiet.

--- SERIES COLORS (lib/series.ts) ---

Two chart rules run side by side, and they do not conflict because they apply to different
marks:

  BARS are neutral by default (LEVEL_CHART above). A histogram counts things; if every count
  had a hue, a busy hour and a broken hour would look equally loud.

  LINES are named. A lane holding an average and a p95 has to say which is which and two
  greys cannot, and a tile's sparkline has to say what it is the shape of. SERIES gives each
  measured series one hue it keeps everywhere it appears - the timeline lane, the tile
  sparkline and the chip all draw p95 in the same violet:
    SERIES.volume  green   how much arrived
    SERIES.avg     cyan    how long it took on average
    SERIES.p95     violet  how long the slow tail took
    SERIES.errors  red     how much failed

Two more helpers in the same file decide how a bar is *painted*, so every chart in the app is
drawn with one pen:

  barFill(color)  the colour at the cap fading to 58% of itself at the floor. A flat rectangle
                  was the last mark that still looked like a spreadsheet; the gradient reads as
                  light falling from above, the same direction the canvas is lit from, and it
                  is what makes a 4px column read as an object rather than a tick.
  barGlow(color)  the bloom under a bar, and ONLY for Warning and above (BarSegment.lit,
                  STATUS_SERIES.lit). In a healthy window nothing glows, so a bad hour is
                  findable from across the room. A chart where everything glows is a chart
                  where nothing does -- the Heatmap follows the same rule (cells below two
                  thirds of the peak get no bloom) and so does the service status board (only
                  down/unhealthy dots are lit).

A row sparkline takes the colour of what it counts: a route's, service's, user's or query's
traffic is volume green; an exception feed is errors red; an error template keeps its level's
chart colour. Colouring a route's whole traffic shape red because 6% of it failed was tried
and dropped on 2026-07-31 - the error % sits in the next column and says it with a number,
while the red shape only ever said "this row has some errors", which at a 10% error rate is
every row.

--- DASHBOARD PAGE ---

The home page (route /): a Nightwatch-style monitoring overview composed entirely
from the existing /api/stats/* endpoints (no dedicated endpoint), grouped into
labelled sections, each with a "view all" link to its full page.
"Worth a look" (components/dashboard/FindingsBand.tsx, GET /api/stats/findings): what
the server noticed by itself, no rule written for any of it — a service that went
quiet, an exception type never recorded before, a route whose failure share climbed,
an operation past its own p95. One line each, said as a sentence, clicking opens the
events behind it with the filter the server derived (handed through untouched — the
band never rebuilds one from the subject text). A quiet service opens from before it stopped,
the window its strip draws, since the range itself holds nothing of it. It sits above the panels and below
the alarm deck, inside the dimmed block: while a real alarm is up, a guess is context
too. Deliberately quiet — no glow, no pulse, never turns the page red. An alarm is
something a person decided was worth waking up for and a finding is a guess; giving
the two the same voice would spend the alarm's credibility on the guess. Nothing is
stored or acknowledged, so it clears itself when the cause does.
Live toggle: a heartbeat control in the header, over the app's shared window (see
LIVE + TIME RANGE above). It opens live on a rolling last hour, and the
window still refreshes every 10 s as its end ticks (React Query refetch;
the numbers of the last window stay until the new ones arrive, so nothing flashes). Pressing Live pauses/resumes; pausing
(or brushing a histogram) freezes on the current window, going live again rolls.
Section "Activity" (-> Events): one chart, components/dashboard/ActivityTimeline.tsx.
Three lanes share a single time axis, a single hover and a single brush: EVENTS
(volume, stacked by severity — errors are the red part of the volume bars, not a
second chart), DURATION (avg and p95 as two lines on one scale) and REQUESTS
(1/2/3xx / 4xx / 5xx stacked, the class chips isolating one in the lane exactly as
they do on the Requests tab). They were four cards with four axes until 2026-07-31,
which left the reader measuring across the page to line a latency spike up with the
errors that caused it. Each lane's chips are its colour key, its readout and its
control: clicking one isolates that series in its lane and rescales the lane to it
(forty errors under a thousand info lines are a flat smear until drawn against their
own maximum). Pointing at a column lights the same column in all three lanes and
opens one card with every lane's numbers for that instant, over the lane the pointer
is in. Clicking a column opens Events at that slice; dragging across columns
freezes+zooms all three lanes.
TIMELINE_BUCKETS is 120 with 1px gaps, twice the density of a chart in a half-width
card, because this one is as wide as the page. Bars are drawn against lib/plotScale
plotMax — the plain maximum plus a sliver, not a rounded one: no lane carries a
y-axis, so rounding 22 up to 50 would buy no readable number and spend half the plot
on air (the Events histogram and the Requests status chart use it for the same
reason). The duration lane is filled under its lines so it carries weight between two
sets of bars.
One TimeAxis under all three lanes, and the same component under the Events histogram
and the Requests status chart. Until 2026-07-31 those carried only the window's two
ends, on the argument that a reader can place a bar between them; at 120 columns over
an arbitrary window that is arithmetic nobody should be doing, and the owner asked for
ticks. Still no gridlines and still no y-axis — a rule up the plot would have to cross
the bars to reach the reader, and the bars are what is being read. lib/timeAxis picks
the step off a ladder (1m ... 28d) so a one-hour window ticks every ten minutes and a
fortnight ticks every two days, and the strip measures its own width to decide how
many labels fit, so the same chart is legible at 420px and at 1600px. Ticks land on
round LOCAL boundaries, not on multiples of the epoch: sub-day steps divide the day
evenly, so the two agree wherever the UTC offset is a whole number of hours and
disagree in India and Nepal. A tick on midnight (and every tick once the step is a day
or more) is labelled with its date instead of a clock time and set brighter, because
on a week-long window that is the only label saying where you are.
Every series is fetched at ActivityTimeline's TIMELINE_BUCKETS width so the lanes
land on the same columns; the error series is read out of the volume buckets rather
than queried again. The glance band above (StatTile x5: events, error rate, avg, p95,
active services) carries the headline figures and the comparison against the previous
window, so the chart repeats none of it.
A tile's shape is its floor, not an ornament: the sparkline is drawn full-bleed edge to
edge along the bottom of the tile in the series' own colour with the wash under it, so the
number sits over its own history rather than beside a thumbnail of it. TREND_HEIGHT and
TREND_CLEARANCE have to stay the same number -- the shape is absolutely positioned, so
nothing reflows around it and a floor taller than the padding runs under the delta. The
hairline along the top edge carries the same colour and is drawn even for a figure with no
shape (active services), so that tile still reads as part of the band. Queries' detail
tiles take the same treatment, which is why p95 is violet there too.
Section "Errors & performance" (-> Errors): compact top-5 panels — top errors, top exceptions,
Routes (busiest operations by /api/stats/operations, message template + p95 latency)
and slowest operations. Error, route and slow-op rows deep-link to filtered Events;
exception rows don't (no @ExceptionType builtin). A route row the server folded
(operation.folded — the {id} in it is the server's, not the app's) deep-links with
`Path like '/api/orders/%' and not Path like '%/%/%/%/%'` instead of `=`, because no event
carries the folded text and % alone runs on into /api/orders/7/items. A sibling such as
/api/orders/new still matches. A route logged without a verb asks for
`Method = null and StatusCode >= 400`, because without a verb the server counts only failures
as the route's traffic; lib/operations.ts builds both forms.
Section "Services & users": Service health (per-service error %, -> Services) and
Users (top UserId values by event count, -> Users); rows deep-link to filtered Events.
Heatmap: hour-of-day x day-of-week density grid (/api/stats/heatmap, UTC),
single-hue cells scaled by count, per-cell native title tooltip.
Empty state: with zero events in range, a card links to the Events onboarding.

--- SERVICES PAGE ---

One page, no tabs (2027-01-01): Traffic (below) on top, because the map shows at a glance what is
failing, then what it cannot know, since it sees only applications that send traces. An old
?tab= link still opens the page. Under the map are two sections: "Host services" (the probe board, below) and "Application
services", the per-service RED table (/api/stats/services): event rate (events/min from
total over the selected range), error % (Error+Fatal share, tinted red when
non-zero), p95 Elapsed (em dash when the service carries no Elapsed), and a
24-bucket sparkline (/api/stats/histogram filtered to the service, red when
the service has errors). Service identity is service.name (OTLP) falling back
to Service (CLEF/Seq); events with neither stay off the page.
Row click: navigates to Events with (service.name = 'x' or Service = 'x')
and the range as from/to — the filter matches both spellings.

Above the table, the host status board (components/ServiceStatusBoard.tsx over
/api/stats/service-status): the host's own services (systemd units, Docker
containers) as tools/service-probe last reported them — one section per host,
one tile per service, worst first, each with a status dot, the raw state word
and the reading's age. Filled dot = the probe got an answer (up / down /
unhealthy), hollow = it did not (no heartbeat / unknown); the status word sits
next to it, so colour never carries the meaning alone. Tile click: Events
filtered to Source = 'service-probe' and that host + service. The board renders
nothing at all when no probe reported in the range, so an install without one
sees the page unchanged. Two service vocabularies share the page on purpose:
the table is what application services are doing, the board is whether host
services are alive (docs/service-status.md).

Traffic (components/traffic/, /api/stats/traffic): every traced request of the shared time
range on one map, for watching rather than searching.
  * The application picker and the boxes on the map set the same choice (?app=); clicking the
    chosen box lets it go. The server draws the map from the requests of that choice, so until they
    come the boxes stay, with the focus, but without counts, red or thickness; the rest is a skeleton. A database can be chosen by its box, so the picker lists the
    current choice even when it is not an application.
  * The project list comes before the application list and is there only once a sender names a
    project (service.namespace). Both live in the URL (?project=&app=); an empty project= is
    "No project". Choosing a project drops the application, which belonged to the last one.
  * Three StatTiles: requests/min, failed %, p95. The rate divides by the window the server
    answered for, which is shorter than the one asked for when `truncated`.
  * TrafficMap draws with the trace map's layout and boxes (lib/serviceMapLayout.ts,
    StopFrame). Thickness is calls relative to the busiest link; red means calls are
    failing now, and the box has a red ✕. What failed earlier and has `recovered` (docs/api.md)
    keeps its own colour; its box has a green ✓ and the tooltips say so.
    Colours go by the application list, so they differ from the ones inside a single trace.
    MapLegend under it says so in words: only red and the green ✓ are a judgement.
  * While Live is on, a request that was not in the previous answer travels its hops as a dot
    (hooks/useArrivals.ts, .traffic-dot). On a hop whose call failed it is red and stops short
    (.traffic-dot-failed), whether or not the request recovered; its other hops stay plain. Changing application, range or Live starts over
    with none, and so does another project. With reduced motion there are no dots, only the row's flash.
  * A row in the list opens the trace page. Its link carries no from/to, because those would
    pin the shared range and switch Live off for the way back.

--- USERS PAGE ---

Per-user activity table (/api/stats/user-activity): groups events by one
user-identifying property (a text input picks it, default UserId) — total events,
error % (Error+Fatal share, tinted red when non-zero), last seen, and a
value-filtered sparkline. Events without the property stay off the page.
Row click: navigates to Events filtered by that user for the range. A row counts an id sent
as a number and the same id sent as text together, so a numeric one is filtered as both,
`(UserId = 42 or UserId = '42')`; anything else as text, `UserId = 'user-42'`. The dashboard's
users panel and the Queries tab do the same (propertyEqualsText in lib/filter.ts).

Detail panel (right side, on row click): level badge + relative timestamp
(absolute in the title, and again under it in full), identity chips for the
well-known properties (Service/service.name, StatusCode, Method, Path, UserId,
connection) that filter the list on click by the value in the type it was sent with
(`Flag = true`, `Id = '42'` for text; propertyEquals in lib/filter.ts; a number too
large for the browser to read has no filter; an integer above 2^53 keeps every digit, here
and in the list's columns, through lib/json.ts), the message and exception with copy
buttons plus the exception's parsed source location (path:line), the trace
section with "View trace", per-property rows with filter/copy actions (nested
values keep the JSON tree), an "events around this" control that narrows the
range to ±2 minutes, and the raw JSON collapsed behind a disclosure.

Event text (message, exception, properties, service) is shown without control and direction
characters in the list, the detail and the trace (lib/visibleText.ts); line breaks and tabs stay.
The names in the summaries (Errors, Queries, Requests, Services, Users and the
dashboard panels) are shown the same way, and so are saved signals and alert rules. Their edit
boxes keep the exact text: cleaned there, saving would change what the filter matches.
A name in a summary row is cut to 1000 characters and shortened on screen (visibleLine), because
whoever holds an ingestion key chooses its length; the tooltip shows the cut text. A query row
is cut there too, its "Full" view included, and ends in "…"; the detail beside the list holds the
whole statement. An identity chip in the event detail and the message of an exception's latest
occurrence are cut the same way (visibleStart); the chip is one line, and the property row under it
holds the whole value. In the detail a long message, property value or nested value is never cut: it
scrolls in a box of limited height that the keyboard can reach (detail/LongText.tsx). A nested name
is shortened, with the whole of it in its tooltip. The filter editor shortens a field name to 100 characters and filters by all of it.
Filters and copy buttons use the exact value, and the raw JSON spells the characters out (\u202e).

Restyled 2026-07-31, having been skipped by the visual pass on the grounds that
the reference's two-column layout does not fit 28rem without losing the
click-to-filter rows. It did not need that layout, it needed the app's own:
  * a hairline of the level's hue along the very top edge, so which kind of
    event this is lands before a word of it is read, and LevelBadge grew a
    `pill` variant tinted in that hue. The list keeps the bare-text badge —
    ten thousand rows would be ten thousand plates.
  * a fixed header over a scrolling body. On an event with forty properties
    the level, the time and the way out are exactly what you still want when
    you are at the bottom of the list.
  * the plate-and-well rhythm the pages use, at 28rem scale: the message gets
    the first well because it is what the reader clicked for, then a section
    per block with an eyebrow, a count and its own well. It was flat text
    under bare small-caps headings, which made a stack trace and a property
    list look like the same kind of thing.
  * a stack trace draws its first 1000 lines as frames (source lines under a frame count
    too) and says how many more are only in the raw trace below it: one event can hold
    tens of thousands, and drawing them all held the tab for about a second.
  * the two header actions became real targets with drawn icons instead of ⇕
    and ✕ sitting loose in the text.
  * a property row lights up under the pointer, which is what says its filter
    and copy actions are there at all; they stay hidden otherwise, because
    forty rows times two glyphs is noise rather than affordance.

--- SEND LOGS PAGE ---

/send answers "how do I get data in", and does it as a choice: two named options
(OpenTelemetry, Serilog) plus a raw-HTTP fallback, each with its snippet and — the
part that makes it a page rather than a link to the docs — a list of what actually
arrives if you pick it: level, message, message template, properties, trace id,
service name. Those lists are records of a measurement, not a reading of the docs;
lib/sendSnippets holds both the snippets and the facts so they cannot drift apart.

The key section lists the instance's keys by title and can mint a new one inline. It
can never fill an existing key's token into a snippet, because a token exists in
plaintext exactly once, at creation, and is stored as a SHA-256 hash afterwards —
picking an existing key names it in a comment above the snippet and leaves
<your-api-key> standing. A viewer is told to ask an admin instead of being shown a
create form that would 403.

Reached from the Settings -> Ingestion tab (one click from the key they just made),
the first-run onboarding panel, the dashboard's "no events yet" card, and the nav.

It was kept OUT of the nav at first, on the reasoning that the eleven lenses of the time did
not fit under ~1200px and this is a setup task rather than a lens. That was wrong
against the item's own requirement, and the owner reported it the same day: a page
nobody can see is not a page. It is in the bar now, but not as one more page tab —
the bar became two zones, a lane the page tabs scroll inside and a pinned group at
the right edge that never scrolls. That also fixed a bug nobody had reported: the
language switch and the sign-out button used to scroll off the end with the last tab
at ~1200px, because the whole bar was one scrolling row.

--- PERFORMANCE PAGE ---

Two tabs (ui/Tabs, kept in ?tab=): Requests, the default, and Queries. Changing the tab drops
?status=, so the requests open unfiltered on the way back. The time controls sit in the page
header and hold for both; each tab carries its own property boxes.

--- PERFORMANCE: REQUESTS TAB ---

Slower than usual (components/requests/SlowerThanUsual.tsx), on top:
  /api/stats/slow-operations lists operation groups whose p95 of the Elapsed property in the range is >= factor x the group's own baseline
  p95 — adaptive, no fixed threshold; columns are usual p95, now p95, x slower, count
  and a template-filtered sparkline. A footnote under the table names what "usual" was
  measured over ("the 4 hours before this range"), computed from the response's
  baselineFrom: the server bounds the baseline and the reader cannot see that in a number.
  When the list is empty the card reads timedOperationCount/comparableOperationCount from
  the response to say which case it is: no event carries an Elapsed duration, no group has
  enough baseline history to compare against (widen the range — the baseline scales with it
  up to a day), or nothing regressed.
Row click: navigates to Events with @MessageTemplate = '...' and the range as from/to

Status-codes chart: stacked per-bucket histogram of events carrying a
StatusCode property, split into 1/2/3xx / 4xx / 5xx classes (three filtered
/api/stats/histogram calls; Information/Warning/Error level colors) with a
value axis, hour labels and a per-bucket hover tooltip; a hint replaces it
when no event carries StatusCode. The legend chips are toggles: pressing one
isolates that class — the chart drops the other series and the operations
table, its sparklines and its Events deep links all inherit the class filter
(StatusCode < 400 / >= 400 and < 500 / >= 500). Pressing it again restores all.
Under the chart, the same window broken down by exact code: one chip per
distinct StatusCode value with its count, ascending, from
/api/stats/property-values (limit 24), each coloured by the class it falls in.
A class cannot answer "which 5xx" — 500, 502 and 503 are the application
throwing, the upstream being gone and the service shedding load — so picking a
code isolates it exactly as a class does, and the chart redraws as that one
code's shape over the window (one extra /api/stats/histogram, filtered
StatusCode = N). The row is absent when nothing in the range carries the
property. Selection is one thing (lib/status.ts StatusSelection): a class or a
code, never both, and ?status= accepts either spelling (server, 502).
Live toggle: the tab shares the app's window and live flag — the rolling last
hour, live until the reader pauses it — same as Errors and Queries.

Operations RED table as its own lens (Nightwatch's "Requests" view):
/api/stats/operations (limit 50), per-operation RED grouped by route where
the events carry one and by message template otherwise — events/min, error %
(tinted red when non-zero), p95 Elapsed (em dash when the operation carries
no Elapsed) and a filtered sparkline. A row that carries a route but no method
is a request the application logged from an exception handler — the path and
the status, no verb — and it draws as the bare path, with no verb invented for
it. The route and method property names are inputs above the table (Path/Method by
default, RequestPath/RequestMethod under Serilog's ASP.NET middleware,
http.route under OTel); blank falls back to template grouping. The numeric column headers re-sort the table client-side
(descending). Row click: navigates to Events with the range as from/to and
the filter the row was grouped on — the route and method properties, `like`
with % where the server folded ids out of the path, or @MessageTemplate for
a template group (lib/operations.ts).

--- ERRORS PAGE ---

Top errors table: /api/stats/top-errors grouped by (message template, level);
  a "new" badge marks groups that never occurred before the selected range
  (checked against a baseline top-errors query ending at the range start); when that query
  fails, a line above the rows says it could not be checked, in both tables of the page;
  each row shows a 24-bucket sparkline (/api/stats/histogram filtered to the
  row's template + level, colored by level). Row click: navigates to Events with
  the same template + level (errorGroupFilter in lib/filter.ts) and the range as from/to; EventsPage reads the ?filter=
  deep link on mount

Exceptions, under it: one row per exception group (type, count, trend
sparkline filtered by @Exception like 'Type%', first/last seen) from
/api/stats/top-exceptions over the app's rolling last-hour window, refreshed
every 10 s — the shared Live toggle; pausing holds that window still.
A narrative headline sums the groups ("152 exceptions in this range.").
Row click expands an inline context panel: the group's latest occurrence
(message + exception text, via /api/events with the same like-filter) and,
when that event carries a trace id, the same-trace events in time order (/api/traces/{id}/events)
with the latest occurrence highlighted and a "View full trace" link to
Events filtered by @TraceId (which renders the trace waterfall).
The panel never widens the table around it (contain-inline-size), however long a line in it is.

--- ALERTS PAGE ---

Two tabs (ui/Tabs, kept in ?tab=): Alerts, the default, and Signals (components/SignalsTab.tsx).

The Alerts tab: list, create, edit, delete alert rules: title, what it watches, threshold count, window
(minutes), webhook URL, payload format (generic / Slack / Discord), enabled toggle.
Shows last-fired time and last error inline.
What it watches is one select: "Filter" (the default) or a saved signal, grouped under
"Saved signals" and absent entirely when the install has none. Filter opens a mono box
next to it and the rule carries its own expression — the whole point being that a
condition nobody wants to read events through should not have to become a signal first,
and a fresh install with no signals can still create an alert. The expression is checked
against /api/query/validate on submit, the same call SignalForm makes, so a typo is a red
line under the form rather than a rule that quietly never fires. The row names the signal
where there is one and the filter text otherwise — matching what the webhook message says.
Condition selector: "at least N events" (threshold) or "silent for N minutes" (dead
man's switch). Choosing silence hides the threshold field (sent as 0) and relabels the
window as the silence period; the rule row summary reads "fires when silent for Nmin".
Read-only for viewers (list only; the create form and edit/delete buttons are admin-only).

--- FAILED REQUESTS ---

A request that failed is never drawn as an empty answer: "No errors" and 0.0% are claims about the
logs. An empty answer that was there before goes at the first failed refresh (`isEmpty` in useStats):
a skeleton through the retries, then the error. Dashboard panels take the query behind them (PulsePanel `query`) and show its error with a
retry, or a skeleton until the first answer; in a window that stands still the rows stay, and the error
stands above them, as it does for the heatmap, the status codes of the timeline and the host status of
Services. Tiles without an answer show a dash. What shows
nothing when all is well (alarm deck, findings, rejections, lag), and the previous period behind the
tiles' change, report their failure in the banner on top. The status codes of the Requests tab say it
in the row of their chips, and so do the saved signals of Events; its chart, the archived days and the
storage forecast say it where they would be drawn. Alert rules say it above the list and the alarm deck
under its rules when the signals they name are missing; a rule's form then shows the signal as #4, never
as "Filter". The archive, directory and redaction settings show what the save answered instead of reading
it again, so a read that fails later stands above the form and never in its place, and what was typed
stays. The lists of users, API keys, alert rules, signals and archived days take in what the server
answered to a change before they are read again (hooks/useListChange.ts), so a read that fails then does
not look like a failed change, and a day whose extraction failed can be asked for again; the token of a new
API key never goes into that list, wherever the key is made (hooks/useApiKeys.ts), and leaves React Query's
memory when the reader dismisses it or leaves the page. A key list that cannot be read says so on /send, and
"no API keys yet" only once the server has answered that. An archived day that is being extracted is followed
until it ends, whoever started it (ArchiveSegments.tsx asks /api/archive/hydrate/status); when that cannot be
read, the error stands above the days with a retry. The banner over the events (ArchivedDaysBanner.tsx) follows
the days of the range on screen in the same way, and says so when one comes back cold: its extraction failed. Download backup asks /api/admin/backup/check first and
shows its reason on the card; only then does the browser download the file, which the page never holds. What
fails after the check is not shown. An answer that comes
after the account has changed is not put into the cache, neither there nor in the directory settings: the
next account may not be allowed to see it. What the health card says without an answer: SETTINGS: HEALTH CARD.
A failed sign-out is an alert(), since its button
has no room for a message.

The reason shown is the server's or a proxy's own text. It is cleaned of control and direction
characters and cut to 1000 (visibleReason in lib/visibleText.ts) where it enters: api/client.ts for
every request, api/events.ts for the filter check, whose reason comes with a 200, and hooks/useLiveTail.ts
for the live tail. What shows an error does not clean it again.
Where there is no such text, api/client.ts writes its own in the reader's language: no connection, no
answer in 30 seconds, an answer that is not JSON (an empty 204 to a GET too), or the bare status. Events says in that language that the
live tail could not start, and puts the reason after it as it came.

Requests are sent and retried also while the browser reports being offline (`networkMode` in App.tsx):
the server is usually on the local network, which that report says nothing about. Going back online still
reads again what is old or failed.

--- NUMBERS ---

One measurement reads the same on every page, in the reader's language: durations, shares and
"n times" go through lib/duration.ts (formatDuration, formatPercent, formatFactor), sizes through
lib/bytes.ts. Never toFixed() in a component: it writes a point where Turkish has a comma. Inside
a trace the bars and the playhead stay in milliseconds, where the difference between them counts.

--- DASHBOARD: ALARM STATE ---

When a rule is firing the dashboard stops being a dashboard. A deck rises above
everything (components/dashboard/AlarmDeck.tsx) naming what is firing, what it
watches, when it last fired and the error the webhook returned if there was one;
everything below it drops to opacity-60 saturate-50. A page read top to bottom for
context is the wrong answer when something is actually wrong — one card is.

Firing is derived, not stored (lib/alerts.ts): a rule is alarming when it is
enabled, is not acknowledged, and last triggered within its own window plus one
scheduler tick. The extra tick is what makes it exact and self-clearing — once the
rule has had a pass in which it could have re-fired and did not, the condition has
cleared. Nothing to write down, nothing to expire server-side, and every browser
agrees because they all read the same three columns against their own clock. The
clock it uses is the page's own rolling `to`, so the deck appears and clears on
the tick the rest of the page already moves with; /api/alerts is polled once a
minute, which is how often the server evaluates.

The deck carries the two things anybody does at that moment: open the watched
filter's events (the rule's own, or the signal's — either way there is one, so the
button never goes missing) over the window the rule counted when it last fired (a silence
counted nothing, so it opens the page's range), or silence it for 1h / 4h / 24h — the same durations the Alerts page
offers, from lib/alertDurations.ts so the two can never drift. Acknowledging from
the deck makes it disappear and the page brighten, which is how the reader knows
the click landed. Viewers get the deck and the link, not the durations.
One thing on that page keeps moving: the alarm dot (animate-pulse-dot-error). An
alarm that sits still reads as a screenshot of an alarm.

--- ALERTS PAGE: ACKNOWLEDGING ---

A firing rule re-fires every window for as long as the condition holds, and the
only lever used to be "disable the rule" — which is a switch somebody has to
remember to put back. Each row now carries three durations (1h / 4h / 24h): one
click silences the rule for that long (POST /api/alerts/{id}/acknowledge).

While it is silenced the row says so in the warning colour, with the instant it
comes back and who took it, and the durations are replaced by one Resume button —
one lever at a time. The rule stays *enabled* throughout; the server skips it
until the acknowledgement expires and then evaluates it again as if nothing had
happened. An acknowledgedUntil in the past is treated as none, by the page as well
as by the server, so a row cannot go on claiming a silence that has run out.
Viewers see the state and none of the controls, like every other mutation.

--- NOT FOUND ---

Unknown client routes render a "Page not found" view with a link back to Events
(the server serves index.html for any non-/api path — docs/api.md NOT FOUND —
so the SPA router owns the error state).

--- DESIGN TOKENS ---

src/index.css is the single source of truth for color, radius, shadow, motion and fonts.
Custom properties (--logharbor-*) hold the raw values; @theme maps them into the Tailwind
utility names components actually use (bg-surface, text-fg, text-level-error, rounded-card,
shadow-card, font-sans, font-mono, ...). Components name a role, never a raw palette color
(bg-slate-100, text-red-600, and so on) -- changing the palette means editing this one file,
nothing else. The only exception is lib/levels.ts's LEVEL_HEX map and lib/series.ts's
SERIES map, which name the same tokens for chart fills set as inline styles.

--- FONTS ---

One family for everything: CaskaydiaMono NF, self-hosted at two weights (Cascadia ships
no 500, so SemiBold covers font-medium through font-bold). src/assets/fonts/fonts.css
declares them.

@font-face loads the *-Subset.woff2 files, not the upstream Nerd Fonts sitting beside
them. The upstream pair is 2.4 MB, of which almost all is Private Use Area icon glyphs;
the UI draws none of them (every icon is an SVG component), so those bytes were 81% of a
cold load and never rendered a pixel. scripts/subset-fonts.py cuts each weight to ~29 KB,
keeping Latin, Latin Extended-A (Turkish), punctuation, arrows, math, box drawing and
dingbats -- whole blocks rather than only the characters the UI hard-codes, because log
content is arbitrary text and should not drop to the fallback font mid-line.

Re-run it after replacing an upstream file. It refuses to finish if the cut lost a
character the UI's own source uses, and lists the five (arrow, magnifier, cross, resize,
copy) that the upstream font never had and that already render in the browser's fallback.
src/assets/fonts/fonts.test.ts keeps @font-face pointed at the subsets: swapping a URL
back to a neighbouring original would look identical and silently cost 2.3 MB again.

Licence: the OFL permits subsetting. Its Reserved Font Name is "Cascadia Code", which is
exactly why the Nerd Fonts build is called Caskaydia -- keep that name and clause 3 is
satisfied, rename toward "Cascadia" and it is not. Clause 2 wants the notice to travel
with every copy, so the subset keeps name IDs 13 and 14 (licence and URL) that pyftsubset
drops by default; the .woff2 is the only copy a browser ever sees, since the LICENSE file
beside it stays in the repo. That metadata costs ~1.5 KB a weight.

--- THEME: ONE, AND IT IS DARK ---

There is no theme switch. The light theme was cut on 2026-07-31 (owner's call) rather than
kept as a plainer twin: the palette is built out of translucent whites over a lit canvas,
and every one of those surfaces turns to mud on white. A theme that cannot carry the design
is not a second theme, it is a second design.

The canvas is not flat black. <html> paints three fixed radial washes (green key light top
left, indigo fill top right, a green floor glow) over a gradient, and body::after lays fractal
noise at 5.5% opacity on top -- that grain kills the banding a large gradient shows on 8-bit
displays and gives the glass something to sit on. Every translucent surface in the app is
transparent *to this*; drop the washes and the whole palette collapses to flat grey.

Surfaces are white at low alpha, and depth is alpha rather than lightness:
    surface        a plate, lifted off the canvas          rgb(255 255 255 / 0.06)
    surface-inset  a well, cut into a plate                rgb(0 0 0 / 0.3)
    surface-raised a selected row or an active tab         rgb(255 255 255 / 0.12)
    surface-float  a dropdown, a popover, the event drawer rgb(17 22 24 / 0.985)
    surface-read   the event stream's flat bed             #0a0e10, opaque
                   (also anything pinned that content scrolls under: the trace timeline,
                   the Queries table header)

The last two are where the glass deliberately stops. A menu you can read the page through is
a menu you cannot read; and ten thousand rows scrolling over a radial wash make every row a
slightly different colour from the one above it, which is exactly what a reading surface must
not do. Card / Panel / SectionBlock / NavBar apply the `.glass` class (backdrop-blur +
saturate) so one place decides how much the app sees through itself.

Card names which of those it is rather than taking a pile of booleans:
    plate   a free-standing object on the canvas (the default)
    lifted  the same bed, heavier shadow — the one card a screen is built around (login)
    float   surface-float + heavy shadow: tooltips and popovers
Every hover readout over a chart is `float`. They were `plate` until the owner reported on
2026-07-31 that the numbers were hard to read through them — the dropdowns had already been
moved to the opaque bed for exactly that reason and the chart readouts had been missed.

--- MOTION ---

Keyframes live in index.css and are entrance-only: a dashboard that re-animates while you are
reading it is a dashboard you stop reading.

    .animate-rise   a plate arriving, up and in. --delay staggers a row or a column of them
    .animate-grow   a bar growing out of the floor, with lib/plotScale sweep() giving each
                    column its share of a 380ms left-to-right sweep -- capped as a whole, so
                    a 120-column chart takes the same time to arrive as a 30-column one
    .animate-draw   a line drawing itself in. The path carries pathLength={1}, so one dash
                    covers the whole curve whatever its real length and nothing has to be
                    measured out of the DOM
    .animate-wash   the gradient under a line, fading in behind it

Charts key their columns by position, never by bucket timestamp: live mode moves the window
every ten seconds, and keying on the start would remount every bar and replay its entrance
over and over while somebody is reading it. Height changes are a CSS transition instead.
Under prefers-reduced-motion the entrances (.animate-rise, .animate-line-in) keep their stagger
but cross-fade in place instead of sliding: the request is about things moving, not about things
arriving, and an environment with animations off — a remote desktop session, usually — otherwise
got the page fully drawn with no entrance at all. A live-tail row (.animate-tail-in) keeps its
accent flash and drops the 0.25rem slide, and .animate-tick was never movement to begin with, so
the live pages read as live there too. Only .animate-pulse-dot, which never stops, is switched
off.

--- STATE RULES ---

Server state: React Query (queries keyed by [resource, params])
UI state: useState/useReducer inside pages
Live tail buffer: capped at 500 events in memory, oldest dropped

--- DEV SETUP ---

Vite dev server proxies /api and /hubs to http://localhost:5000
npm run dev in frontend/, the backend beside it (README "Running from source")
