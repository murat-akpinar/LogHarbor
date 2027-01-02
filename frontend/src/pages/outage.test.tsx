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
  return client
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

it('shows that a mini chart is on its way, instead of drawing a row with no activity', async () => {
  answer = answerWithException(neverAnswer)
  renderPage(ErrorsPage, '/errors')
  await pass(2)
  expect(areBarsShown()).toBe(false)
  const placeholder = document.querySelector('tbody td [data-skeleton]')
  expect([...(placeholder?.classList ?? [])]).toEqual(expect.arrayContaining(['h-5', 'w-24'])) // as the bars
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
    queries: [], projects: [], applications: [], stops: [], links: [], recent: [], requests: { total: 0, failed: 0, p95Ms: null },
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

const pressLive = () => fireEvent.click(screen.getByRole('button', { name: /live/i }))

// Pausing asks a new question, and the server has not answered since the old numbers.
it.each<[string, Answer]>([
  ['refuses', refuse],
  ['never answers', neverAnswer],
])('does not put old numbers back when the window is paused while the server %s', async (_, failing) => {
  answer = answerWithUser('alice')
  renderPage(UsersPage)
  await pass(5)
  answer = refuse
  await pass(14) // the window moves after five, and its retries take seven
  expect(isShown(SERVER_DOWN)).toBe(true)
  answer = failing
  await pass(3) // the window at 20 s is on its way
  pressLive()
  const reason = failing === refuse ? SERVER_DOWN : TIMED_OUT
  expect(await secondsWithout(() => !isShown('alice') && (isLoadingShown() || isShown(reason)))).toBe(0)
  expect(isShown(reason)).toBe(true)

  answer = answerWithUser('bob')
  fireEvent.click(screen.getByRole('button', { name: 'Try again' }))
  await pass(1)
  expect(isShown('bob')).toBe(true)
})

it('drops old numbers when a request from before the pause times out', async () => {
  answer = answerWithUser('alice')
  renderPage(UsersPage)
  await pass(5)
  answer = neverAnswer // the window at 10 s gives up at 40 s, the one held by the pause at 60 s
  await pass(34)
  pressLive()
  expect(isShown('alice')).toBe(true)
  await pass(3)
  expect(isShown('alice')).toBe(false)
  expect(isLoadingShown()).toBe(true)
})

it('keeps the numbers when the window is paused during a failure that a retry makes good', async () => {
  answer = answerWithUser('alice')
  renderPage(UsersPage)
  await pass(9)
  answer = refuse
  await pass(3)
  pressLive()
  const isUntouched = () => isShown('alice') && !isLoadingShown() && !isShown(SERVER_DOWN)
  expect(isUntouched()).toBe(true)
  await pass(2)
  expect(isUntouched()).toBe(true)
  answer = answerWithUser('alice')
  expect(await secondsWithout(isUntouched)).toBe(0)
})

/** The routes of every status come from `all`; those of 5xx always come. */
const answerWithRoutes = (all: Answer): Answer => (url, signal) => {
  const isRoutes = (asked: URL) => asked.pathname.endsWith('/operations')
  const isNarrowed = new URL(url, 'http://localhost').searchParams.has('filter')
  return answerAllBut(isRoutes, isNarrowed ? answerWithRoute('/only-5xx') : all)(url, signal)
}
const answerWithRoute = (route: string): Answer => async () =>
  Response.json({
    operations: [{ template: route, route, method: null, folded: false, total: 9, errorCount: 9, p95ElapsedMs: 5, trend: [] }],
  })
const press5xx = () => fireEvent.click(screen.getByRole('button', { name: /5xx/ }))

it('does not show the 5xx routes as all routes after the request for all of them timed out', async () => {
  answer = answerWithRoutes(neverAnswer)
  renderPage(PerformancePage, '/performance')
  pressLive() // the window stands still, so switching back asks the same request
  await pass(2)
  press5xx()
  await pass(2)
  expect(isShown('/only-5xx')).toBe(true)
  press5xx()
  await pass(28)
  expect(isShown(TIMED_OUT)).toBe(true)

  fireEvent.click(screen.getByRole('button', { name: 'Try again' }))
  expect(await secondsWithout(() => isShown(TIMED_OUT) && !isShown('/only-5xx'))).toBe(0)

  answer = answerWithRoutes(answerWithRoute('/every-route'))
  fireEvent.click(screen.getByRole('button', { name: 'Try again' }))
  await pass(1)
  expect(isShown('/every-route')).toBe(true)
  expect(isShown(TIMED_OUT)).toBe(false)
})

it('does not show the 5xx routes as all routes when the reader returns to a request that failed', async () => {
  answer = answerWithRoutes(refuse)
  renderPage(PerformancePage, '/performance')
  pressLive()
  await pass(9)
  expect(isShown(SERVER_DOWN)).toBe(true)
  press5xx()
  await pass(2)
  expect(isShown('/only-5xx')).toBe(true)

  press5xx()
  expect(await secondsWithout(() => !isShown('/only-5xx') && (isLoadingShown() || isShown(SERVER_DOWN)))).toBe(0)
  expect(isShown(SERVER_DOWN)).toBe(true)
})

const choosePreset = (name: string) => {
  fireEvent.click(screen.getByTitle('Time range'))
  fireEvent.click(screen.getByRole('button', { name }))
}
/** Answers, but not at once: a moved window is on its way for three of its ten seconds. */
const answerSlowly = (next: Answer): Answer => async (url, signal) => {
  await new Promise((resolve) => setTimeout(resolve, 3_000))
  return next(url, signal)
}
const answerAll = answerAllBut((url) => isBaselineOf('/top-errors')(url) || isBaselineOf('/top-exceptions')(url), answerNothingBefore)

// What the numbers of each page answer, and a text that only an answer puts on it.
const ANSWERED: [string, ComponentType, string, Answer, string][] = [
  ['Dashboard', DashboardPage, '/', answerAllBut(isPreviousSummary, answerHalf), 'vs previous period'],
  ['Errors', ErrorsPage, '/errors', answerAll, 'new'],
  ['Performance', PerformancePage, '/performance', answerWithRoutes(answerWithRoute('/every-route')), '/every-route'],
  ['Performance, queries', PerformancePage, '/performance?tab=queries', answerWithQuery(answerWithCall), '12 ms'],
  ['Users', UsersPage, '/users', answerWithUser('alice'), 'alice'],
]

it.each(ANSWERED)('%s keeps its numbers while the live window rolls', async (_, Page, entry, answers, mark) => {
  answer = answers
  renderPage(Page, entry)
  await pass(5)
  answer = answerSlowly(answers)
  const isUntouched = () => isShown(mark) && !isLoadingShown() && !isShown(/^Checking/)
  expect(await secondsWithout(isUntouched)).toBe(0)
})

it.each(ANSWERED)('%s does not show the numbers of one range as those of another', async (_, Page, entry, answers, mark) => {
  answer = answers
  renderPage(Page, entry)
  await pass(5)
  expect(isShown(mark)).toBe(true)

  answer = neverAnswer
  choosePreset('Last 6 hours')
  await pass(1)
  expect(isShown(mark)).toBe(false)
  expect(isLoadingShown()).toBe(true)

  answer = answers
  await pass(11)
  expect(isShown(mark)).toBe(true)
  expect(isLoadingShown()).toBe(false)
})

it.each([
  ['errors', '/top-errors'],
  ['exceptions', '/top-exceptions'],
])('says that it is checking which %s of another range are new', async (_, name) => {
  answer = answerAll
  renderPage(ErrorsPage, '/errors')
  await pass(5)
  expect(screen.getAllByText('new')).toHaveLength(2) // one error, one exception

  answer = answerAllBut(isBaselineOf(name), neverAnswer)
  choosePreset('Last 6 hours')
  await pass(1)
  expect(isShown('Order failed') && isShown('Boom')).toBe(true)
  expect(screen.getAllByText('Checking which ones are new…')).toHaveLength(1)
  expect(screen.getAllByText('new')).toHaveLength(1) // of the other table
})

it('shows that the change against the previous period is on its way after a range change', async () => {
  answer = answerAllBut(isPreviousSummary, answerHalf)
  renderPage(DashboardPage)
  await pass(5)
  expect(isShown('vs previous period')).toBe(true)
  expect(isLoadingShown()).toBe(false)

  answer = answerAllBut(isPreviousSummary, neverAnswer)
  choosePreset('Last 6 hours')
  await pass(1)
  expect(isShown('200')).toBe(true) // this period has answered
  expect(isShown('vs previous period')).toBe(false)
  expect(isLoadingShown()).toBe(true)
})

it('does not show one status code as another', async () => {
  const isOf500 = (url: URL) => url.pathname.endsWith('/histogram') && url.searchParams.get('filter') === 'StatusCode = 500'
  const answerBoth: Answer = async () => Response.json({ values: [{ value: '500', count: 2 }, { value: '502', count: 4 }] })
  const answerCodes = (of500: Answer) =>
    answerAllBut((url) => url.pathname.endsWith('/property-values') || isOf500(url), (url, signal) =>
      (url.includes('property-values') ? answerBoth : of500)(url, signal))
  answer = answerCodes(neverAnswer)
  renderPage(PerformancePage, '/performance')
  await pass(2)
  fireEvent.click(screen.getByRole('button', { name: /^502/ }))
  await pass(2)
  expect(isLoadingShown()).toBe(false)

  fireEvent.click(screen.getByRole('button', { name: /^500/ }))
  await pass(1)
  expect(isLoadingShown()).toBe(true)
  expect(screen.queryByTestId('time-axis')).not.toBeNull() // or the routes below jump
})

it('shows that the status codes of another range are on their way', async () => {
  const isCodes = (url: URL) => url.pathname.endsWith('/property-values')
  answer = answerAllBut(isCodes, answerWithCode)
  renderPage(PerformancePage, '/performance')
  await pass(5)
  expect(isShown('502')).toBe(true)

  answer = answerAllBut(isCodes, neverAnswer)
  choosePreset('Last 6 hours')
  await pass(1)
  expect(isShown('502')).toBe(false) // a missing row reads as no codes in the range
  expect(isLoadingShown()).toBe(true)
})

it('does not show the 5xx routes as all routes while the request for all of them runs', async () => {
  answer = answerWithRoutes(neverAnswer)
  renderPage(PerformancePage, '/performance?status=server')
  await pass(2)
  expect(isShown('/only-5xx')).toBe(true)
  press5xx()
  await pass(1)
  expect(isShown('/only-5xx')).toBe(false)
  expect(isLoadingShown()).toBe(true)
})

it('starts from a loading state when a window paused long ago rolls again', async () => {
  answer = answerWithUser('alice')
  renderPage(UsersPage)
  await pass(5)
  pressLive()
  await pass(60)
  expect(isShown('alice')).toBe(true)
  answer = neverAnswer
  pressLive()
  await pass(1)
  expect(isShown('alice')).toBe(false)
  expect(isLoadingShown()).toBe(true)
})

const isCalledClear = () => isShown(/^No .*(range|window)/)

it.each(PAGES)('%s does not say "none" in a paused range once a refresh has failed', async (_, Page, entry) => {
  const answers = answerAllBut((url) => /\/top-(errors|exceptions)$/.test(url.pathname), answerNothingBefore)
  answer = answers
  renderPage(Page, entry)
  await pass(2)
  pressLive()
  await pass(2)
  expect(isCalledClear()).toBe(true)

  answer = refuse
  act(() => { window.dispatchEvent(new Event('visibilitychange')) })
  await pass(1)
  expect(await secondsWithout(() => !isCalledClear() && (isLoadingShown() || isShown(SERVER_DOWN)))).toBe(0)
  expect(isShown(SERVER_DOWN)).toBe(true)

  answer = answers
  act(() => { window.dispatchEvent(new Event('visibilitychange')) })
  await pass(2)
  expect(isCalledClear()).toBe(true)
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

it('holds the place of the events chart while the one of another range is on its way', async () => {
  answer = answerAllButPath('', refuse)
  renderPage(EventsPage, '/events')
  await pass(2)
  expect(screen.queryByLabelText(/5 events/)).not.toBeNull()

  answer = answerAllButPath('/api/stats/histogram', neverAnswer)
  choosePreset('Last 6 hours')
  await pass(1)
  expect(screen.queryByLabelText(/5 events/)).toBeNull()
  expect(isLoadingShown()).toBe(true)
})

it('does not dim the events chart each time the window moves', async () => {
  answer = answerSlowly(answerAllButPath('', refuse))
  renderPage(EventsPage, '/events')
  await pass(5)
  const dimmed = () => screen.getByLabelText(/5 events/).closest('.opacity-60') !== null
  expect(await secondsWithout(() => !dimmed())).toBe(0)
})

it('does not dim the dashboard charts each time the window moves', async () => {
  const answers: Answer = async (url, signal) =>
    url.includes('/heatmap') ? Response.json({ cells: [] }) : answerAllButPath('', refuse)(url, signal)
  answer = async (url, signal) => (/histogram|heatmap/.test(url) ? answers : refuse)(url, signal)
  renderPage(DashboardPage)
  await pass(5)
  answer = answerSlowly(answer)
  const isDimmed = () => document.querySelector('div.opacity-60') !== null
  expect(screen.queryByLabelText(/5 events/)).not.toBeNull()
  expect(await secondsWithout(() => !isDimmed())).toBe(0)
})

it('says above the rows of a paused dashboard panel that they could not be read again', async () => {
  answer = async (url, signal) => (url.includes('user-activity') ? answerWithUser('alice') : neverAnswer)(url, signal)
  renderPage(DashboardPage)
  await pass(2)
  pressLive()
  await pass(2)
  expect(isShown('alice')).toBe(true)

  answer = async (url, signal) => (url.includes('user-activity') ? refuse : neverAnswer)(url, signal)
  act(() => { window.dispatchEvent(new Event('visibilitychange')) })
  await pass(9)
  expect(isShown(SERVER_DOWN)).toBe(true)
  expect(isShown('alice')).toBe(true)

  answer = async (url, signal) => (url.includes('user-activity') ? answerWithUser('alice') : neverAnswer)(url, signal)
  fireEvent.click(screen.getByRole('button', { name: 'Try again' }))
  await pass(1)
  expect(isShown(SERVER_DOWN)).toBe(false)
  expect(isShown('alice')).toBe(true)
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

const OTHER_RULE = { ...RULE, id: 2, title: 'Other rule' }
const KEY = { id: 3, title: 'billing', createdAt: CALL.timestamp, isActive: true }
const SIGNAL_2 = { id: 5, title: 'Other signal', filter: '@Level = 1' }
const TOKEN = 'not-a-real-token'

const press = (name: string, index = 0) => fireEvent.click(screen.getAllByRole('button', { name })[index])
const type = (field: HTMLElement, value: string) => fireEvent.change(field, { target: { value } })
const isBefore = (first: string, second: string) =>
  Boolean(screen.getByText(first).compareDocumentPosition(screen.getByText(second)) & Node.DOCUMENT_POSITION_FOLLOWING)

/** A server that makes one change, answers it with `reply`, and cannot read `path` from then on. */
async function changeUnread(
  Page: ComponentType, entry: string, path: string, list: unknown[], reply: unknown, change: () => void,
) {
  let isChanged = false
  vi.stubGlobal('confirm', () => true)
  const readable = answerAllButPath(path, async () => Response.json(list))
  vi.stubGlobal('fetch', async (url: string, init: RequestInit) => {
    const { pathname } = new URL(url, 'http://localhost')
    if (pathname === '/api/query/validate') return Response.json({ valid: true })
    if (init.method) {
      isChanged = true
      return reply === undefined ? new Response(null, { status: 204 }) : Response.json(reply)
    }
    return (isChanged && pathname === path ? refuse : readable)(url, init.signal!)
  })
  const client = renderPage(Page, entry)
  await pass(2)
  change()
  await pass(1)
  expect(isChanged).toBe(true)
  return client
}

/** The list cannot be read again, and says so next to what the change left in it. */
async function expectUnread() {
  await pass(9) // three retries take seven
  expect(isShown(SERVER_DOWN)).toBe(true)
}

// The change was made; the old list, under an error or without one, reads as if it had not been.
it('lists a created alert rule, in its place, when the list cannot be read again', async () => {
  await changeUnread(AlertsPage, '/alerts', '/api/alerts', [RULE], { ...OTHER_RULE, lastTriggeredAt: null }, () => {
    type(screen.getByPlaceholderText('Title'), 'Other rule')
    type(screen.getByPlaceholderText("@Level = 'Error'"), '@Level = 1')
    type(screen.getByPlaceholderText('https://example.com/webhook'), RULE.webhookUrl)
    press('Create')
  })
  expect(isShown('Other rule')).toBe(true)
  expect(isBefore('Other rule', 'Too slow')).toBe(true)
  await expectUnread()
  expect(isShown('Other rule')).toBe(true)
})

it('shows an edited alert rule when the list cannot be read again', async () => {
  await changeUnread(AlertsPage, '/alerts', '/api/alerts', [RULE, OTHER_RULE], { ...RULE, title: 'A new name' }, () => {
    press('Edit')
    type(screen.getByDisplayValue('Too slow'), 'A new name')
    press('Save')
  })
  await expectUnread()
  expect(isShown('Too slow')).toBe(false)
  expect(isShown('A new name')).toBe(true)
  expect(isShown('Other rule')).toBe(true)
  expect(isBefore('A new name', 'Other rule')).toBe(true)
})

it('drops a deleted alert rule when the list cannot be read again', async () => {
  await changeUnread(AlertsPage, '/alerts', '/api/alerts', [OTHER_RULE, RULE], undefined, () => press('Delete', 1))
  await expectUnread()
  expect(isShown('Too slow')).toBe(false)
  expect(isShown('Other rule')).toBe(true)
})

it('shows a silenced alert rule as silenced when the list cannot be read again', async () => {
  const silenced = { ...RULE, acknowledgedUntil: '2027-01-02T12:00:00.000Z', acknowledgedBy: 'admin' }
  await changeUnread(AlertsPage, '/alerts', '/api/alerts', [RULE], silenced, () =>
    fireEvent.click(screen.getAllByRole('button', { name: /^Acknowledge|^Silence/ })[0]))
  await expectUnread()
  expect(screen.queryByRole('button', { name: 'Resume' })).not.toBeNull()
})

it('lists a created signal, in its place, when the list cannot be read again', async () => {
  await changeUnread(AlertsPage, '/alerts?tab=signals', '/api/signals', [SIGNAL], SIGNAL_2, () => {
    type(screen.getByPlaceholderText('Title'), SIGNAL_2.title)
    type(screen.getByPlaceholderText("@Level = 'Error'"), SIGNAL_2.filter)
    press('Create')
  })
  await expectUnread()
  expect(isShown('Other signal')).toBe(true)
  expect(isBefore('Other signal', 'Slow orders')).toBe(true)
})

it('shows an edited signal when the list cannot be read again', async () => {
  await changeUnread(AlertsPage, '/alerts?tab=signals', '/api/signals', [SIGNAL], { ...SIGNAL, title: 'A new name' }, () => {
    press('Edit')
    type(screen.getByDisplayValue('Slow orders'), 'A new name')
    press('Save')
  })
  await expectUnread()
  expect(isShown('Slow orders')).toBe(false)
  expect(isShown('A new name')).toBe(true)
})

it('drops a deleted signal when the list cannot be read again', async () => {
  await changeUnread(AlertsPage, '/alerts?tab=signals', '/api/signals', [SIGNAL_2, SIGNAL], undefined, () => press('Delete', 1))
  await expectUnread()
  expect(isShown('Slow orders')).toBe(false)
  expect(isShown('Other signal')).toBe(true)
})

it('lists a created API key when the list cannot be read again, and keeps its token out of the list', async () => {
  const created = { id: 4, title: 'orders', createdAt: CALL.timestamp, token: TOKEN }
  const client = await changeUnread(SettingsPage, '/settings?tab=ingestion', '/api/apikeys', [KEY], created, () =>
    press('Create key'))
  expect(isShown(TOKEN)).toBe(true)
  await expectUnread()
  expect(isShown('orders')).toBe(true)
  expect(screen.getAllByRole('button', { name: 'Revoke' })).toHaveLength(2)
  expect(JSON.stringify(client.getQueryCache().getAll().map((query) => query.state.data))).not.toContain(TOKEN)
  press('Dismiss')
  expect(isShown(TOKEN)).toBe(false)
  await pass(1)
  expect(JSON.stringify(client.getMutationCache().getAll().map((mutation) => mutation.state.data) ?? [])).not.toContain(TOKEN)
})

it('shows a revoked API key as revoked when the list cannot be read again', async () => {
  await changeUnread(SettingsPage, '/settings?tab=ingestion', '/api/apikeys', [KEY], undefined, () => press('Revoke'))
  await expectUnread()
  expect(isShown('billing')).toBe(true)
  expect(isShown('Revoked')).toBe(true)
  expect(screen.queryByRole('button', { name: 'Revoke' })).toBeNull()
})

it('shows an extracted day as searchable once the server says so, when the days cannot be read again', async () => {
  let status = 'hydrating'
  const statusPath = '/api/archive/hydrate/status'
  const older = { ...SEGMENT, day: '2026-11-30' }
  const statuses = () => Response.json({ segments: [{ day: SEGMENT.day, status }] })
  let isStarted = false
  vi.stubGlobal('fetch', async (url: string, init: RequestInit) => {
    const { pathname } = new URL(url, 'http://localhost')
    if (init.method) {
      isStarted = true
      return statuses()
    }
    if (pathname === statusPath) return statuses()
    if (pathname !== '/api/archive/segments') return answerAllButPath('', refuse)(url, init.signal!)
    return isStarted ? refuse(url, init.signal!) : Response.json([SEGMENT, older])
  })
  renderPage(SettingsPage, '/settings?tab=storage')
  await pass(2)
  press('Extract')
  await pass(4)
  expect(isStarted).toBe(true)
  expect(isShown('Searchable')).toBe(false)

  status = 'hydrated'
  await pass(2)
  await expectUnread()
  expect(screen.getAllByText('Searchable')).toHaveLength(1)
  expect(screen.getAllByText('Archived')).toHaveLength(1) // the other day
})

it('offers a day again whose extraction failed, when the days cannot be read again', async () => {
  let status = 'hydrating'
  let list: Answer = async () => Response.json([SEGMENT])
  const statuses = () => Response.json({ segments: [{ day: SEGMENT.day, status }] })
  vi.stubGlobal('fetch', async (url: string, init: RequestInit) => {
    const { pathname } = new URL(url, 'http://localhost')
    if (init.method || pathname === '/api/archive/hydrate/status') return statuses()
    return answerAllButPath('/api/archive/segments', list)(url, init.signal!)
  })
  renderPage(SettingsPage, '/settings?tab=storage')
  await pass(2)
  press('Extract')
  list = async () => Response.json([{ ...SEGMENT, status }])
  act(() => { window.dispatchEvent(new Event('visibilitychange')) })
  await pass(2)
  expect(screen.queryByRole('button', { name: 'Extract' })).toBeNull()

  list = refuse
  status = 'cold'
  await pass(2)
  await expectUnread()
  expect(isShown('Archived')).toBe(true)
  expect(screen.getByRole<HTMLButtonElement>('button', { name: 'Extract' }).disabled).toBe(false)
})

const HEALTH_PATH = '/healthz'

it('keeps the last health numbers but not the "ok" when the server cannot be reached, until a retry', async () => {
  answer = answerAllButPath('', refuse)
  renderPage(SettingsPage, '/settings')
  await pass(2)
  expect(isShown('Healthy')).toBe(true)

  answer = answerAllButPath(HEALTH_PATH, refuse)
  act(() => { window.dispatchEvent(new Event('visibilitychange')) })
  await pass(1) // the first answer fails at once; the retries take seven more
  expect(await secondsWithout(() => !isShown('Healthy') && isShown('5'))).toBe(0)
  expect(isShown(SERVER_DOWN)).toBe(true)

  answer = answerAllButPath('', refuse)
  press('Try again')
  await pass(1)
  expect(isShown('Healthy')).toBe(true)
  expect(isShown(SERVER_DOWN)).toBe(false)
})

it('asks for the health again by itself, and says so when the server has died', async () => {
  answer = answerAllButPath('', refuse)
  renderPage(SettingsPage, '/settings')
  await pass(2)
  expect(isShown('Healthy')).toBe(true)

  answer = answerAllButPath(HEALTH_PATH, refuse)
  await pass(31)
  expect(isShown('Healthy')).toBe(false)
  await pass(8)
  expect(isShown(SERVER_DOWN)).toBe(true)
  expect(isShown('5')).toBe(true)

  answer = answerAllButPath('', refuse)
  await pass(31)
  expect(isShown('Healthy')).toBe(true)
  expect(isShown(SERVER_DOWN)).toBe(false)
})

it('keeps the status while a health poll is on its way, and drops it when the poll times out', async () => {
  answer = answerAllButPath('', refuse)
  renderPage(SettingsPage, '/settings')
  await pass(2)
  let polls = 0
  answer = answerAllButPath(HEALTH_PATH, (url, signal) => (polls++, neverAnswer(url, signal)))
  await pass(40)
  expect(polls).toBe(1)
  expect(isShown('Healthy')).toBe(true)
  await pass(22)
  expect(isShown('Healthy')).toBe(false)
  expect(isShown(TIMED_OUT)).toBe(true)
})

// a hidden tab does not poll, so what it shows on return can be hours old
it('does not show an old "ok" while it asks again', async () => {
  answer = answerAllButPath('', refuse)
  renderPage(SettingsPage, '/settings')
  await pass(2)
  answer = answerAllButPath(HEALTH_PATH, neverAnswer)
  vi.setSystemTime('2027-01-02T13:00:00Z')
  act(() => { window.dispatchEvent(new Event('visibilitychange')) })
  await pass(1)
  expect(isShown('Healthy')).toBe(false)
  expect(isShown('5')).toBe(true)
})

// what HealthEndpoints.cs sends with a 503; signed out it is the status alone
it.each([
  ['a database it cannot write to', { writable: false }, 'The server cannot write to its database.'],
  ['a full disk', { roomForABatch: false }, 'The disk is too full to store new events.'],
  ['both', { writable: false, roomForABatch: false },
    'The server cannot write to its database. The disk is too full to store new events.'],
  ['a write that failed', { lastWriteFailure: '2027-01-02T09:59:00.000Z' },
    'The server recently failed to store events.'],
  ['nothing more', { writable: undefined, roomForABatch: undefined }, 'Request failed: 503'],
])('says on the health card why the server is not healthy: %s', async (_, found, reason) => {
  const health = {
    status: 'degraded', writable: true, roomForABatch: true, lastWriteFailure: null,
    eventCount: 5, dbSizeBytes: 1, freeDiskBytes: 1, ...found,
  }
  answer = answerAllButPath(HEALTH_PATH, async () => Response.json(health, { status: 503 }))
  renderPage(SettingsPage, '/settings')
  await pass(9) // three retries take seven
  expect(isShown(reason)).toBe(true)
  expect(isShown('Healthy')).toBe(false)
})

// A window that stands still keeps what it shows, so only the error tells that it was asked again.
it.each<[string, ComponentType, string, (url: string) => boolean]>([
  ['the heatmap', DashboardPage, '/', (url) => url.includes('/heatmap')],
  ['the status codes', DashboardPage, '/', (url) => url.includes('/histogram') && url.includes('StatusCode')],
  ['the host status', ServicesPage, '/services', (url) => url.includes('/service-status')],
])('says in a paused window that %s could not be read again', async (_, Page, entry, isRefused) => {
  answer = answerAll
  renderPage(Page, entry)
  await pass(2)
  pressLive()
  await pass(2)
  expect(isShown(SERVER_DOWN)).toBe(false)

  answer = (url, signal) => (isRefused(url) ? refuse : answerAll)(url, signal)
  act(() => { window.dispatchEvent(new Event('visibilitychange')) })
  await pass(9)
  expect(screen.getAllByText(SERVER_DOWN)).toHaveLength(1)

  answer = answerAll
  fireEvent.click(screen.getByRole('button', { name: 'Try again' }))
  await pass(1)
  expect(isShown(SERVER_DOWN)).toBe(false)
})

it('keeps the requests chart of a paused dashboard under the error of its refresh', async () => {
  answer = answerAll
  renderPage(DashboardPage)
  await pass(2)
  pressLive()
  await pass(2)
  const chips = () => screen.getAllByRole('button', { name: /^5xx/ }).map((chip) => chip.textContent)
  const answered = chips()
  expect(answered.join()).toContain('5')

  answer = (url, signal) => (url.includes('StatusCode') ? refuse : answerAll)(url, signal)
  act(() => { window.dispatchEvent(new Event('visibilitychange')) })
  await pass(9)
  expect(isShown(SERVER_DOWN)).toBe(true)
  expect(chips()).toEqual(answered)
})

/** The storage settings, on a server whose one archived day somebody else is having extracted. */
function openDuringExtraction() {
  const server = { status: 'hydrating', canSayStatus: true, starts: 0 }
  vi.stubGlobal('fetch', async (url: string, init: RequestInit) => {
    const { pathname } = new URL(url, 'http://localhost')
    const statuses = () => Response.json({ segments: [{ day: SEGMENT.day, status: server.status }] })
    if (init.method) {
      server.starts++
      return statuses()
    }
    if (pathname === '/api/archive/hydrate/status') return server.canSayStatus ? statuses() : refuse(url, init.signal!)
    return answerAllButPath('/api/archive/segments', async () =>
      Response.json([{ ...SEGMENT, status: server.status }]))(url, init.signal!)
  })
  renderPage(SettingsPage, '/settings?tab=storage')
  return server
}

it('follows an extraction that was already running when the page was opened', async () => {
  const server = openDuringExtraction()
  await pass(3)
  expect(isShown('Extracting…')).toBe(true)
  server.status = 'hydrated'
  await pass(3)
  expect(isShown('Searchable')).toBe(true)
  expect(server.starts).toBe(0)
})

it('offers the day again when an extraction that somebody else started fails', async () => {
  const server = openDuringExtraction()
  await pass(3)
  server.status = 'cold'
  await pass(3)
  expect(isShown(/^Extraction failed/)).toBe(true)
  expect(screen.queryByRole('button', { name: 'Extract' })).not.toBeNull()
})

it('says that an extraction cannot be followed, and follows it again after a retry', async () => {
  const server = openDuringExtraction()
  await pass(1)
  server.canSayStatus = false
  await pass(12) // three retries take seven
  expect(isShown(SERVER_DOWN)).toBe(true)

  server.canSayStatus = true
  server.status = 'hydrated'
  fireEvent.click(screen.getByRole('button', { name: 'Try again' }))
  await pass(1)
  expect(isShown('Searchable')).toBe(true)
  expect(isShown(SERVER_DOWN)).toBe(false)
})

it('says so when the server gave the day back before it answered the start', async () => {
  vi.stubGlobal('fetch', async (url: string, init: RequestInit) =>
    init.method
      ? Response.json({ segments: [{ day: SEGMENT.day, status: 'cold' }] })
      : answerAllButPath('', refuse)(url, init.signal!))
  renderPage(SettingsPage, '/settings?tab=storage')
  await pass(2)
  press('Extract')
  await pass(1)
  expect(isShown(/^Extraction failed/)).toBe(true)
})
