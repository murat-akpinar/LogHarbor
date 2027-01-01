// @vitest-environment jsdom
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import type { ComponentType } from 'react'
import { act, cleanup, fireEvent, render, screen } from '@testing-library/react'
import { MemoryRouter } from 'react-router-dom'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { LanguageProvider } from '../i18n'
import { TimeRangeProvider } from '../hooks/TimeRangeProvider'
import { shouldRetry } from '../api/client'
import { DashboardPage } from './DashboardPage'
import { ErrorsPage } from './ErrorsPage'
import { PerformancePage } from './PerformancePage'
import { ServicesPage } from './ServicesPage'
import { UsersPage } from './UsersPage'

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
