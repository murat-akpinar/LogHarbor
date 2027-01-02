// @vitest-environment jsdom
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import type { ComponentType } from 'react'
import { act, cleanup, fireEvent, render, screen } from '@testing-library/react'
import { MemoryRouter } from 'react-router-dom'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { LanguageProvider } from '../i18n'
import { TimeRangeProvider } from '../hooks/TimeRangeProvider'
import { shouldRetry } from '../api/client'
import { AlertsPage } from './AlertsPage'
import { DashboardPage } from './DashboardPage'
import { ErrorsPage } from './ErrorsPage'
import { EventsPage } from './EventsPage'
import { PerformancePage } from './PerformancePage'
import { ServicesPage } from './ServicesPage'
import { SettingsPage } from './SettingsPage'
import { UsersPage } from './UsersPage'

// SignalR opens its own connection, which the fetch stub below does not reach
vi.mock('../hooks/useLiveTail', () => ({
  useLiveTail: () => ({ events: [], pendingCount: 0, status: 'disconnected', error: null, flush: () => {} }),
}))

const SERVER_DOWN = 'Request failed: 502'
const TIMED_OUT = /30 seconds/

type Answer = (url: string, signal: AbortSignal) => Promise<Response>

const refuse: Answer = async () => new Response('', { status: 502 })
const neverAnswer: Answer = (_, signal) =>
  new Promise((_resolve, reject) => signal.addEventListener('abort', () => reject(signal.reason)))
const answerWithUser = (name: string): Answer => async () =>
  Response.json({ users: [{ value: name, total: 33, errorCount: 3, lastSeen: '2027-01-02T09:59:00.000Z', trend: [] }] })

let answer: Answer

beforeEach(() => {
  vi.useFakeTimers()
  // the start of a window, so a test knows when the next one comes
  vi.setSystemTime('2027-01-02T10:00:00Z')
  vi.stubGlobal('fetch', (url: string, init: RequestInit) => answer(url, init.signal!))
  // jsdom has none, and the event list needs one to mount
  vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} })
  // the real one runs on a clock that fake timers do not move
  vi.spyOn(AbortSignal, 'timeout').mockImplementation((ms) => {
    const controller = new AbortController()
    setTimeout(() => controller.abort(new DOMException('timed out', 'TimeoutError')), ms)
    return controller.signal
  })
})

afterEach(() => {
  cleanup()
  vi.useRealTimers()
  vi.unstubAllGlobals()
  vi.restoreAllMocks()
  localStorage.clear()
})

function renderPage(Page: ComponentType, entry = '/') {
  localStorage.setItem('logharbor-lang', 'en')
  const client = new QueryClient({ defaultOptions: { queries: { retry: shouldRetry } } })
  render(
    <QueryClientProvider client={client}>
      <LanguageProvider>
        <TimeRangeProvider>
          <MemoryRouter initialEntries={[entry]}><Page /></MemoryRouter>
        </TimeRangeProvider>
      </LanguageProvider>
    </QueryClientProvider>,
  )
}

/** In steps, because nothing renders inside one act: a window that came and went would never be asked for. */
async function pass(seconds: number) {
  for (let second = 0; second < seconds; second++) await act(() => vi.advanceTimersByTimeAsync(1_000))
}

/** How many of the next 30 seconds did not look like this. */
async function secondsWithout(isAsExpected: () => boolean) {
  let missed = 0
  for (let second = 0; second < 30; second++) {
    if (!isAsExpected()) missed++
    await pass(1)
  }
  return missed
}

const isShown = (text: string | RegExp) => screen.queryAllByText(text).length > 0
const isLoadingShown = () => document.querySelector('[data-skeleton]') !== null

/** "No events in the selected range" and a count of 0 are answers, and there was none. */
const isCalledEmpty = () =>
  isShown(/^No .* range/) || isShown('0') || isShown(/StatusCode property/) || isShown(/Elapsed property/)

const PAGES: [string, ComponentType, string][] = [
  ['Dashboard', DashboardPage, '/'],
  ['Errors', ErrorsPage, '/errors'],
  ['Performance, requests', PerformancePage, '/performance'],
  ['Performance, queries', PerformancePage, '/performance?tab=queries'],
  ['Services', ServicesPage, '/services'],
  ['Users', UsersPage, '/users'],
]

// The live window moves every 10 seconds and each move is a new query, which knows nothing of the
// error of the last one.
it.each(PAGES)('%s keeps the error on screen while the server refuses', async (_, Page, entry) => {
  answer = refuse
  renderPage(Page, entry)
  await pass(8) // three retries take seven
  expect(await secondsWithout(() => isShown(SERVER_DOWN) && !isLoadingShown() && !isCalledEmpty())).toBe(0)
})

it.each(PAGES)('%s calls nothing empty while the first answer is on its way', async (_, Page, entry) => {
  answer = neverAnswer
  renderPage(Page, entry)
  await pass(1)
  expect(isLoadingShown()).toBe(true)
  expect(isCalledEmpty()).toBe(false)
})

it.each(PAGES)('%s keeps the error on screen while the server never answers', async (_, Page, entry) => {
  answer = neverAnswer
  renderPage(Page, entry)
  await pass(31)
  expect(await secondsWithout(() => isShown(TIMED_OUT) && !isLoadingShown())).toBe(0)
})

it.each([
  ['Dashboard', DashboardPage],
  ['Users', UsersPage],
])('%s does not put the numbers from before the failure back on screen', async (_, Page) => {
  answer = (url, signal) => (url.includes('user-activity') ? answerWithUser('alice') : refuse)(url, signal)
  renderPage(Page)
  await pass(5)
  expect(isShown('alice')).toBe(true)

  answer = refuse
  await pass(14) // the window moves after five, and its retries take seven
  expect(await secondsWithout(() => isShown(SERVER_DOWN) && !isShown('alice'))).toBe(0)
})

const CALL = { id: 9, timestamp: '2027-01-02T09:59:00.000Z', level: 'Information', properties: '{"elapsed":12}' }

/** The list of queries always comes; `calls` answers for the calls of the one that is open. */
const answerWithQuery = (calls: Answer): Answer => async (url, signal) => {
  if (url.startsWith('/api/events')) return calls(url, signal)
  if (!url.includes('/queries')) return Response.json({ buckets: [] })
  const query = { connection: null, calls: 2, errorCount: 0, totalMs: 80, avgMs: 40, p95Ms: 50, lastSeen: CALL.timestamp }
  return Response.json({ queries: [{ ...query, value: 'SELECT 1' }, { ...query, value: 'SELECT 2' }] })
}
const answerWithCall: Answer = async () => Response.json({ events: [CALL], hasMore: false, archivedDays: [] })

it('says that the calls of a query could not be read, and does not put old ones back', async () => {
  answer = answerWithQuery(answerWithCall)
  renderPage(PerformancePage, '/performance?tab=queries')
  await pass(5)
  expect(isShown('12 ms')).toBe(true)

  answer = answerWithQuery(refuse)
  await pass(14) // the window moves after five, and its retries take seven
  expect(await secondsWithout(() => isShown(SERVER_DOWN) && !isShown('12 ms'))).toBe(0)

  answer = answerWithQuery(answerWithCall)
  await pass(11)
  expect(isShown('12 ms')).toBe(true)
  expect(isShown(SERVER_DOWN)).toBe(false)
})

it('keeps the error of an opened exception on screen', async () => {
  const exception = { type: 'Boom', count: 3, firstSeen: CALL.timestamp, lastSeen: CALL.timestamp }
  answer = async (url, signal) => {
    if (url.startsWith('/api/events')) return refuse(url, signal)
    if (url.includes('top-exceptions')) return Response.json({ exceptions: [exception] })
    return Response.json({ buckets: [], errors: [] })
  }
  renderPage(ErrorsPage, '/errors')
  await pass(2)
  fireEvent.click(screen.getByText('Boom'))
  await pass(8)
  expect(await secondsWithout(() => isShown(SERVER_DOWN) && !isShown('Loading…'))).toBe(0)
})

/** One exception in the table; `trend` answers for the mini chart of its row. */
const answerWithException = (trend: Answer): Answer => async (url, signal) => {
  if (url.includes('/histogram')) return trend(url, signal)
  const exception = { type: 'Boom', count: 3, firstSeen: CALL.timestamp, lastSeen: CALL.timestamp }
  return Response.json({ exceptions: [exception], errors: [] })
}
const answerWithCount = (Error: number): Answer => async () =>
  Response.json({
    buckets: [{ start: CALL.timestamp, counts: { Verbose: 0, Debug: 0, Information: 0, Warning: 0, Error, Fatal: 0 } }],
  })
const areBarsShown = () => document.querySelector('tbody [data-trend]') !== null

it('says that a mini chart could not be read, instead of drawing a row with no activity', async () => {
  answer = answerWithException(answerWithCount(3))
  renderPage(ErrorsPage, '/errors')
  await pass(5)
  expect(areBarsShown()).toBe(true)

  answer = answerWithException(refuse)
  await pass(14) // the window moves after five, and its retries take seven
  expect(await secondsWithout(() => isShown('Not loaded') && !areBarsShown())).toBe(0)
  expect(screen.getByText('Not loaded').title).toBe(SERVER_DOWN)

  answer = answerWithException(answerWithCount(0)) // no activity is an answer
  await pass(11)
  expect(isShown('Not loaded')).toBe(false)
  expect(areBarsShown()).toBe(true)
})

it('shows neither the calls nor the error of one query under another', async () => {
  answer = answerWithQuery(answerWithCall)
  renderPage(PerformancePage, '/performance?tab=queries')
  await pass(5)
  expect(isShown('12 ms')).toBe(true)

  answer = answerWithQuery(neverAnswer)
  fireEvent.click(screen.getByTitle('SELECT 2'))
  await pass(1)
  expect(isShown('12 ms')).toBe(false)

  answer = answerWithQuery(refuse)
  fireEvent.click(screen.getByTitle('SELECT 1'))
  await pass(14)
  expect(isShown(SERVER_DOWN)).toBe(true)

  answer = answerWithQuery(neverAnswer)
  fireEvent.click(screen.getByTitle('SELECT 2'))
  await pass(1)
  expect(isShown(SERVER_DOWN)).toBe(false)
})

it('keeps the numbers through a failure that a retry makes good', async () => {
  answer = answerWithUser('alice')
  renderPage(UsersPage)
  await pass(9)
  let refusals = 0
  answer = (url, signal) => (refusals++ === 0 ? refuse(url, signal) : answerWithUser('alice')(url, signal))
  expect(await secondsWithout(() => isShown('alice') && !isShown(SERVER_DOWN))).toBe(0)
  expect(refusals).toBeGreaterThan(1)
})

it('drops the error once the server answers, whatever an older window still reports', async () => {
  answer = refuse
  renderPage(UsersPage)
  await pass(9)
  expect(isShown(SERVER_DOWN)).toBe(true)

  answer = neverAnswer // the window at 10 s, which gives up at 40 s
  await pass(5)
  expect(isShown(SERVER_DOWN)).toBe(true)
  answer = answerWithUser('alice')
  await pass(8)
  expect(isShown('alice')).toBe(true)
  expect(isShown(SERVER_DOWN)).toBe(false)

  await pass(17)
  answer = neverAnswer // from the window at 40 s on: that is waiting, not failed
  expect(await secondsWithout(() => isShown('alice') && !isShown(TIMED_OUT))).toBe(0)
})

it.each([
  ['property', () => {
    const input = screen.getByLabelText('Group by property')
    fireEvent.change(input, { target: { value: 'Tenant' } })
    fireEvent.submit(input)
  }],
  ['window', () => fireEvent.click(screen.getByRole('button', { name: /live/i }))],
])('does not carry the error over to another %s', async (_, change) => {
  answer = refuse
  renderPage(UsersPage)
  await pass(9)
  answer = neverAnswer
  await pass(5)
  expect(isShown(SERVER_DOWN)).toBe(true)

  change()
  await pass(1)
  expect(isShown(SERVER_DOWN)).toBe(false)
  expect(isLoadingShown()).toBe(true)
})

const NO_COUNTS = { Verbose: 0, Debug: 0, Information: 0, Warning: 0, Error: 0, Fatal: 0 }
const SEEN = { count: 3, firstSeen: CALL.timestamp, lastSeen: CALL.timestamp }

/** Everything a stats page asks for, except that `helper` answers the requests `isHelper` picks. */
const answerAllBut = (isHelper: (url: URL) => boolean, helper: Answer): Answer => async (path, signal) => {
  const url = new URL(path, 'http://localhost')
  if (isHelper(url)) return helper(path, signal)
  if (url.pathname === '/api/alerts') return Response.json([])
  const isBaseline = url.searchParams.get('from')?.startsWith('2000')
  return Response.json({
    total: 200, byLevel: { ...NO_COUNTS, Information: 180, Error: 20 },
    buckets: [{ start: CALL.timestamp, counts: { ...NO_COUNTS, Information: 5 }, avgMs: 1, p95Ms: 2 }],
    errors: isBaseline ? [] : [{ template: 'Order failed', level: 'Error', ...SEEN }],
    exceptions: isBaseline ? [] : [{ type: 'Boom', ...SEEN }],
    values: [{ value: '502', count: 4 }],
    avgMs: 1, p95Ms: 2, sampled: 5,
    lateAfterSeconds: 60,
    lag: { total: 0, lateCount: 0, skewedCount: 0, p50Seconds: 0, p95Seconds: 0, maxSeconds: 0, worstTimestamp: null, worstIngestedAt: null },
    findings: [], rejections: [], totalRequests: 0, services: [], operations: [], users: [], cells: [],
    timedOperationCount: 0, comparableOperationCount: 0, baselineFrom: CALL.timestamp,
  })
}
const answerHalf: Answer = async () => Response.json({ total: 100, byLevel: { ...NO_COUNTS, Information: 90, Error: 10 } })
const answerWithCode: Answer = async () => Response.json({ values: [{ value: '502', count: 4 }] })
const answerNothingBefore: Answer = async () => Response.json({ errors: [], exceptions: [] })

const isBaselineOf = (name: string) => (url: URL) =>
  url.pathname.endsWith(name) && url.searchParams.get('from')!.startsWith('2000')
const isPreviousSummary = (url: URL) =>
  url.pathname.endsWith('/summary') && Date.parse(url.searchParams.get('to')!) < Date.now() - 5 * 60_000

// Each of these leaves a gap that is also an answer: no codes, nothing new, no change.
it.each<[string, ComponentType, string, (url: URL) => boolean, Answer, string, string]>([
  ['the status codes', PerformancePage, '/performance', (url) => url.pathname.endsWith('/property-values'), answerWithCode, '502', SERVER_DOWN],
  ['which errors are new', ErrorsPage, '/errors', isBaselineOf('/top-errors'), answerNothingBefore, 'new', `Could not check which ones are new. ${SERVER_DOWN}`],
  ['which exceptions are new', ErrorsPage, '/errors', isBaselineOf('/top-exceptions'), answerNothingBefore, 'new', `Could not check which ones are new. ${SERVER_DOWN}`],
  ['the previous period', DashboardPage, '/', isPreviousSummary, answerHalf, 'vs previous period', SERVER_DOWN],
])('says that %s could not be read, until an answer comes', async (_, Page, entry, isHelper, helper, mark, reason) => {
  answer = answerAllBut(isHelper, helper)
  renderPage(Page, entry)
  await pass(5)
  const marks = screen.getAllByText(mark).length
  expect(isShown(reason)).toBe(false)

  answer = answerAllBut(isHelper, refuse)
  await pass(14) // the window moves after five, and its retries take seven
  expect(await secondsWithout(() => isShown(reason) && screen.queryAllByText(mark).length < marks)).toBe(0)

  answer = answerAllBut(isHelper, helper)
  await pass(11)
  expect(screen.getAllByText(mark)).toHaveLength(marks)
  expect(isShown(reason)).toBe(false)
})

// A window that stands still is asked again in place, and the numbers of the one before it must not fill in.
it('keeps the error through a retry of a window that does not roll', async () => {
  const isHelper = isBaselineOf('/top-errors')
  answer = answerAllBut(isHelper, answerNothingBefore)
  vi.setSystemTime('2027-01-02T10:00:05Z') // mid-window, so that pausing at :11 holds the next one
  renderPage(ErrorsPage, '/errors')
  await pass(6)
  expect(screen.getAllByText('new')).toHaveLength(2) // one error, one exception

  answer = answerAllBut(isHelper, refuse)
  fireEvent.click(screen.getByRole('button', { name: /live/i }))
  await pass(9) // three retries take seven
  const isSaid = () => isShown(/^Could not check/) && screen.getAllByText('new').length === 1
  expect(isSaid()).toBe(true)

  fireEvent.click(screen.getByRole('button', { name: 'Try again' }))
  expect(await secondsWithout(isSaid)).toBe(0)

  answer = answerAllBut(isHelper, answerNothingBefore)
  fireEvent.click(screen.getByRole('button', { name: 'Try again' }))
  await pass(1)
  expect(isShown(/^Could not check/)).toBe(false)
  expect(screen.getAllByText('new')).toHaveLength(2)
})

it('keeps the error of a request that was on its way when the window was paused', async () => {
  const isHelper = isBaselineOf('/top-errors')
  answer = answerAllBut(isHelper, answerNothingBefore)
  renderPage(ErrorsPage, '/errors')
  await pass(9)
  answer = answerAllBut(isHelper, neverAnswer)
  await pass(2) // the window at 10 s asks, and pausing holds that same window
  fireEvent.click(screen.getByRole('button', { name: /live/i }))
  await pass(31)
  const isSaid = () => isShown(/^Could not check/) && screen.getAllByText('new').length === 1
  expect(isSaid()).toBe(true)

  fireEvent.click(screen.getByRole('button', { name: 'Try again' }))
  expect(await secondsWithout(isSaid)).toBe(0)
})

const SIGNAL = { id: 4, title: 'Slow orders', filter: "Service = 'orders'" }
const SEGMENT = {
  day: '2026-12-01', filePath: '2026-12-01.br', eventCount: 7, sizeBytes: 100, uncompressedBytes: 900,
  status: 'cold', hydratedAt: null, lastAccessedAt: null, fileMissing: false,
}
const FORECAST = {
  databaseBytes: 1_000_000, maxDatabaseBytes: 0, sampleCount: 48, observedHours: 48,
  dailyGrowthBytes: 1_000, daysUntilFull: null, oldestDay: null, status: 'growing',
}

const ARCHIVE = { compressAfterDays: 7, hydrationKeepDays: 1, retentionDays: 365, maxDatabaseBytes: 0 }

/** Everything Events and Settings ask for, except that `helper` answers for `path`. */
const answerAllButPath = (path: string, helper: Answer): Answer => async (url, signal) => {
  const { pathname } = new URL(url, 'http://localhost')
  if (pathname === path) return helper(url, signal)
  if (pathname === '/api/events')
    return Response.json({ events: [{ ...CALL, message: 'Order shipped' }], hasMore: false, archivedDays: [] })
  if (pathname === '/api/signals') return Response.json([SIGNAL])
  if (pathname === '/api/archive/segments') return Response.json([SEGMENT])
  if (pathname === '/api/archive/forecast') return Response.json(FORECAST)
  if (pathname === '/api/settings/archive')
    return Response.json(ARCHIVE)
  if (pathname === '/api/auth/status')
    return Response.json({ authRequired: true, authenticated: true, username: 'admin', role: 'admin' })
  if (pathname === '/healthz') return Response.json({ status: 'ok', eventCount: 5, dbSizeBytes: 1, freeDiskBytes: 1 })
  return Response.json({ buckets: [{ start: CALL.timestamp, counts: { ...NO_COUNTS, Information: 5 } }] })
}

const retentionField = () => screen.queryByLabelText<HTMLInputElement>(/^Delete archives older than/)

// No saved signals, no chart, no archived days, no forecast: each is also what a healthy server can show.
it.each<[string, ComponentType, string, string, () => boolean, string]>([
  ['the saved signals', EventsPage, '/events', '/api/signals', () => isShown('Slow orders'), SERVER_DOWN],
  ['the chart', EventsPage, '/events', '/api/stats/histogram', () => screen.queryByLabelText(/5 events/) !== null, `Could not load the chart. ${SERVER_DOWN}`],
  ['the archived days', SettingsPage, '/settings?tab=storage', '/api/archive/segments', () => isShown(SEGMENT.day), SERVER_DOWN],
  ['the storage forecast', SettingsPage, '/settings?tab=storage', '/api/archive/forecast', () => isShown(/^Growing/), `Could not load the storage forecast. ${SERVER_DOWN}`],
  ['the archive settings', SettingsPage, '/settings?tab=storage', '/api/settings/archive', () => retentionField()?.value === '365', SERVER_DOWN],
])('says that %s could not be read, and reads it on a retry', async (_, Page, entry, path, isRead, reason) => {
  answer = answerAllButPath(path, refuse)
  renderPage(Page, entry)
  await pass(1)
  expect(isShown('No archived days yet.')).toBe(false)
  await pass(8) // three retries take seven
  expect(isShown(reason)).toBe(true)
  expect(isRead()).toBe(false)
  expect(isShown('No archived days yet.')).toBe(false)

  fireEvent.click(screen.getByRole('button', { name: 'Try again' }))
  await pass(1)
  expect(isShown(reason) || isLoadingShown()).toBe(true) // a gap here would read as the answer

  answer = answerAllButPath(path, answerAllButPath('', refuse))
  await pass(12)
  expect(isRead()).toBe(true)
  expect(isShown(reason)).toBe(false)
})

it('keeps filtering by a chosen signal when the list of signals cannot be read again', async () => {
  const searched: string[] = []
  const record = (next: Answer): Answer => (url, signal) => {
    if (url.startsWith('/api/events')) searched.push(new URL(url, 'http://localhost').searchParams.get('filter') ?? '')
    return next(url, signal)
  }
  answer = record(answerAllButPath('', refuse))
  renderPage(EventsPage, '/events')
  await pass(2)
  fireEvent.click(screen.getByRole('button', { name: 'Slow orders' }))

  let refusals = 0
  answer = record(answerAllButPath('/api/signals', (url, signal) => (refusals++, refuse(url, signal))))
  searched.length = 0
  act(() => { window.dispatchEvent(new Event('visibilitychange')) })
  await pass(25)
  expect(refusals).toBe(4)
  expect(searched.length).toBeGreaterThan(1)
  expect(searched.filter((filter) => !filter.includes(SIGNAL.filter))).toEqual([])
  expect(isShown('Slow orders')).toBe(true)
})

// What is on screen stays, but a day that was just extracted would otherwise still read as archived.
it.each<[string, ComponentType, string, string, string, string]>([
  ['saved signals', EventsPage, '/events', '/api/signals', 'Slow orders', SERVER_DOWN],
  ['archived days', SettingsPage, '/settings?tab=storage', '/api/archive/segments', SEGMENT.day, SERVER_DOWN],
  ['storage forecast', SettingsPage, '/settings?tab=storage', '/api/archive/forecast', 'Growing 1,000 B/day over the last 2 days.', `Could not load the storage forecast. ${SERVER_DOWN}`],
])('keeps the %s and says that they could not be read again', async (_, Page, entry, path, shown, reason) => {
  answer = answerAllButPath('', refuse)
  renderPage(Page, entry)
  await pass(2)
  expect(isShown(shown)).toBe(true)
  expect(isShown(reason)).toBe(false)

  answer = answerAllButPath(path, refuse)
  act(() => { window.dispatchEvent(new Event('visibilitychange')) })
  await pass(9)
  expect(isShown(reason)).toBe(true)
  expect(isShown(shown)).toBe(true)
})

it('offers one retry for the events and their chart when both failed', async () => {
  answer = async (url, signal) => (/^\/api\/(events|stats)/.test(url) ? refuse : answerAllButPath('', refuse))(url, signal)
  renderPage(EventsPage, '/events')
  await pass(2)
  fireEvent.click(screen.getByRole('button', { name: /live/i })) // a window that stands still does not ask again
  await pass(9)
  expect(screen.getAllByText(new RegExp(SERVER_DOWN))).toHaveLength(1)

  answer = answerAllButPath('', refuse)
  fireEvent.click(screen.getByRole('button', { name: 'Try again' }))
  await pass(2)
  expect(isShown(new RegExp(SERVER_DOWN))).toBe(false)
  expect(screen.queryByLabelText(/5 events/)).not.toBeNull()
})

const RULE = {
  id: 1, title: 'Too slow', signalId: SIGNAL.id, filter: null, thresholdCount: 10, windowMinutes: 5,
  webhookUrl: 'https://example.com/hook', isEnabled: true, createdAt: CALL.timestamp, lastTriggeredAt: CALL.timestamp,
  lastError: null, payloadFormat: 'generic', condition: 'at-least', acknowledgedUntil: null, acknowledgedBy: null,
}
const SIGNALS_FAILED = `Signals: ${SERVER_DOWN}`

/** One rule that is firing and watches a signal; `signals` answers for the list its name comes from. */
const answerWithRule = (signals: Answer): Answer => async (url, signal) => {
  const { pathname } = new URL(url, 'http://localhost')
  if (pathname === '/api/alerts') return Response.json([RULE])
  if (pathname === '/api/signals') return signals(url, signal)
  if (pathname === '/api/auth/status') return answerAllButPath('', refuse)(url, signal)
  return answerAllBut(() => false, refuse)(url, signal)
}
const answerWithSignal: Answer = async () => Response.json([SIGNAL])

/** The dashboard has other skeletons, so this looks for the one in the place of the error. */
const isListLoading = () => document.querySelector('[data-signals-pending] [data-skeleton]') !== null

it('says why an alert rule has no signal name, and names it after a retry', async () => {
  answer = answerWithRule(refuse)
  renderPage(AlertsPage, '/alerts')
  await pass(9) // three retries take seven
  expect(isShown(SIGNALS_FAILED)).toBe(true)

  fireEvent.click(screen.getByRole('button', { name: 'Try again' }))
  await pass(1)
  expect(isShown(SIGNALS_FAILED) || isListLoading()).toBe(true)

  answer = answerWithRule(answerWithSignal)
  await pass(8)
  expect(isShown(/^Slow orders —/)).toBe(true)
  expect(isShown(SIGNALS_FAILED)).toBe(false)
})

// without an option for it the browser shows the first one, "Filter": another rule than the one saved
it.each<[string, Answer]>([
  ['the list failed', refuse],
  ['the signal is not in the list', async () => Response.json([])],
])('shows which signal an edited rule watches when %s', async (_, signals) => {
  answer = answerWithRule(signals)
  renderPage(AlertsPage, '/alerts')
  await pass(9)
  fireEvent.click(screen.getByRole('button', { name: 'Edit' }))
  const watches = screen.getAllByTitle<HTMLSelectElement>('What this rule watches').at(-1)!
  expect(watches.selectedOptions[0].text).toBe('#4')
})

it('says why an alarm cannot open its events, and can after a retry', async () => {
  answer = answerWithRule(refuse)
  renderPage(DashboardPage)
  await pass(9)
  expect(isShown('Too slow')).toBe(true)
  expect(isShown(SIGNALS_FAILED)).toBe(true)

  fireEvent.click(screen.getByRole('button', { name: 'Try again' }))
  await pass(1)
  expect(isShown(SIGNALS_FAILED) || isListLoading()).toBe(true)

  answer = answerWithRule(answerWithSignal)
  await pass(8)
  expect(screen.queryByRole('link', { name: 'Open events' })).not.toBeNull()
  expect(isShown(SIGNALS_FAILED)).toBe(false)
})

const SETTINGS_PATH = '/api/settings/archive'
const FORECAST_PATH = '/api/archive/forecast'

/** The storage tab on a server that takes the save; `afterSave` answers what is read from then on. */
async function saveRetention(days: string, afterSave: (path: string) => Answer, beforeSave = async () => {}) {
  let isSaved = false
  vi.stubGlobal('confirm', () => true)
  vi.stubGlobal('fetch', async (url: string, init: RequestInit) => {
    const { pathname } = new URL(url, 'http://localhost')
    if (init.method === 'PUT') {
      isSaved = true
      return Response.json(JSON.parse(String(init.body)))
    }
    return (isSaved ? afterSave(pathname) : answer)(url, init.signal!)
  })
  answer = answerAllButPath('', refuse)
  renderPage(SettingsPage, '/settings?tab=storage')
  await pass(2)
  expect(isShown(/^Growing/)).toBe(true)
  fireEvent.change(retentionField()!, { target: { value: days } })
  await beforeSave()
  fireEvent.click(screen.getByRole('button', { name: 'Save archive settings' }))
  await pass(1)
  expect(isSaved).toBe(true)
}

// the save went through; an error in its place reads as if it had not
it('says that archive settings were saved when nothing can be read after it', async () => {
  await saveRetention('400', (path) => answerAllButPath(path === SETTINGS_PATH ? path : '', refuse))
  await pass(9)
  expect(isShown('Saved')).toBe(true)
  expect(retentionField()?.value).toBe('400')
  expect(isShown(SERVER_DOWN)).toBe(false)
})

it('keeps saved archive settings when a read from before the save answers after it', async () => {
  const late: Answer = async () => {
    await new Promise((resolve) => setTimeout(resolve, 3_000))
    return Response.json(ARCHIVE)
  }
  await saveRetention('400', () => answerAllButPath('', refuse), async () => {
    answer = answerAllButPath(SETTINGS_PATH, late)
    act(() => { window.dispatchEvent(new Event('visibilitychange')) })
    await pass(1)
    answer = answerAllButPath('', refuse) // the save itself reads again, and is not held up
  })
  await pass(5)
  expect(isShown('Saved')).toBe(true)
  expect(retentionField()?.value).toBe('400')
})

// the forecast counts down to the ceiling, which the save may have changed
it('reads the storage forecast again after a save', async () => {
  await saveRetention('400', () =>
    answerAllButPath(FORECAST_PATH, async () => Response.json({ ...FORECAST, dailyGrowthBytes: 500 })))
  await pass(1)
  expect(isShown(/^Growing 500 B/)).toBe(true)
})

it('does not leave the forecast of the old settings when the new one cannot be read', async () => {
  await saveRetention('400', () => answerAllButPath(FORECAST_PATH, refuse))
  expect(isShown(/^Growing/)).toBe(false)
  await pass(9)
  expect(isShown(/^Growing/)).toBe(false)
  expect(isShown(`Could not load the storage forecast. ${SERVER_DOWN}`)).toBe(true)
})

it('keeps what was typed when the archive settings cannot be read again', async () => {
  answer = answerAllButPath('', refuse)
  renderPage(SettingsPage, '/settings?tab=storage')
  await pass(2)
  fireEvent.change(retentionField()!, { target: { value: '400' } })

  answer = answerAllButPath(SETTINGS_PATH, refuse)
  act(() => { window.dispatchEvent(new Event('visibilitychange')) })
  await pass(9)
  expect(isShown(SERVER_DOWN)).toBe(true)
  expect(retentionField()?.value).toBe('400')

  answer = answerAllButPath('', refuse)
  fireEvent.click(screen.getByRole('button', { name: 'Try again' }))
  await pass(2)
  expect(isShown(SERVER_DOWN)).toBe(false)
  expect(retentionField()?.value).toBe('400')
})
