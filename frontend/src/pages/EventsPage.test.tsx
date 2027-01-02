// @vitest-environment jsdom
import { afterEach, expect, it, vi } from 'vitest'
import { act, cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { Link, MemoryRouter, useLocation } from 'react-router-dom'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { LanguageProvider } from '../i18n'
import { TimeRangeProvider } from '../hooks/TimeRangeProvider'
import { getEvent, getEvents, validateFilter } from '../api/events'
import { getTraceEvents } from '../api/traces'
import { startHydration } from '../api/archive'
import { getHealth } from '../api/settings'
import type { Event } from '../types'
import { shouldRetry } from '../api/client'
import { EventsPage } from './EventsPage'

vi.mock('../api/events', () => ({
  getEvents: vi.fn(async () => ({ events: [], hasMore: false, archivedDays: [] })),
  getEvent: vi.fn(),
  validateFilter: vi.fn(async () => ({ valid: true })),
  suggest: vi.fn(async () => ({ suggestions: [] })),
  buildExportUrl: () => '/api/events/export',
}))
vi.mock('../api/settings', () => ({
  getAuthStatus: vi.fn(async () => ({
    authRequired: true,
    authenticated: true,
    username: 'admin',
    role: 'admin',
  })),
  createApiKey: vi.fn(),
  // the onboarding panel asks the server how many events it holds in total; zero is a first run
  getHealth: vi.fn(async () => ({ status: 'ok', eventCount: 0, dbSizeBytes: 0, freeDiskBytes: 0 })),
}))
// a plain function, so that resetAllMocks leaves it: unanswered, the chart puts an error on the page
vi.mock('../api/stats', async (original) => ({
  ...(await original<typeof import('../api/stats')>()),
  getHistogram: async () => ({ buckets: [] }),
}))
let signals: { id: number; title: string; filter: string }[] = []
vi.mock('../hooks/useSignals', () => ({
  useSignals: () => ({ data: signals }),
}))
vi.mock('../api/traces', () => ({
  getTrace: vi.fn(async () => ({ spans: [], hasMore: false })),
  getTraceEvents: vi.fn(async () => ({ events: [], hasMore: false })),
}))
vi.mock('../api/archive', () => ({
  startHydration: vi.fn(async () => ({ segments: [] })),
  getHydrationStatus: vi.fn(async () => ({ segments: [{ day: '2026-07-23', status: 'hydrated' }] })),
}))
// spied rather than stubbed: the point of the tests below is *what the page asks for*,
// specifically whether the tail is enabled, so the argument has to be recorded
const useLiveTailSpy = vi.fn((_params: { filter: string; enabled: boolean; paused: boolean }) => ({
  events: [] as never[],
  pendingCount: 0,
  status: 'disconnected' as const,
  error: null as string | null,
  flush: () => {},
}))
vi.mock('../hooks/useLiveTail', () => ({
  useLiveTail: (params: { filter: string; enabled: boolean; paused: boolean }) => useLiveTailSpy(params),
}))

// jsdom has no ResizeObserver; VirtualizedEventList needs one to mount
class ResizeObserverStub {
  observe() {}
  unobserve() {}
  disconnect() {}
}
;(globalThis as { ResizeObserver?: unknown }).ResizeObserver ??= ResizeObserverStub

const SAMPLE_EVENT: Event = {
  id: 1,
  timestamp: '2026-07-17T10:00:00.0000000Z',
  level: 'Information',
  message: 'hello there',
  messageTemplate: null,
  properties: null,
  exception: null,
  ingestedAt: '2026-07-17T10:00:00.0000000Z',
  traceId: null,
  spanId: null,
}

afterEach(() => {
  cleanup()
  vi.useRealTimers()
  localStorage.clear()
  // resetAllMocks, not clearAllMocks: clear wipes recorded calls but leaves an
  // implementation an earlier test installed, which then answers every test after it
  // (found 2026-08-01 by running the suite with --sequence.shuffle)
  vi.resetAllMocks()
  signals = []
})

/** The address bar, and the menu entry of this page. */
function Browser() {
  const { pathname, search } = useLocation()
  return (
    <>
      <Link to="/events">Menu</Link>
      <output data-testid="address">{pathname + search}</output>
    </>
  )
}

function renderPage(initialEntry = '/', retry: false | typeof shouldRetry = false, lang = 'en') {
  localStorage.setItem('logharbor-lang', lang)
  const queryClient = new QueryClient({ defaultOptions: { queries: { retry } } })
  render(
    <QueryClientProvider client={queryClient}>
      <LanguageProvider>
        <TimeRangeProvider>
        <MemoryRouter initialEntries={[initialEntry]}>
          <Browser />
          <EventsPage />
        </MemoryRouter>
      </TimeRangeProvider>
      </LanguageProvider>
    </QueryClientProvider>,
  )
}

it('shows the onboarding panel when the server has no events and nothing is filtered', async () => {
  renderPage()
  expect(await screen.findByText('Send your first log')).toBeDefined()
})

it('shows the event list, not the panel, once events exist', async () => {
  vi.mocked(getEvents).mockResolvedValue({ events: [SAMPLE_EVENT], hasMore: false, archivedDays: [] })
  renderPage()

  expect(await screen.findByText('hello there')).toBeDefined()
  expect(screen.queryByText('Send your first log')).toBeNull()
})

it('keeps the normal empty state when a filter is active', async () => {
  vi.mocked(getEvents).mockResolvedValue({ events: [], hasMore: false, archivedDays: [] })
  renderPage('/?filter=' + encodeURIComponent("@Level = 'Error'"))

  expect(await screen.findByText('No events match this filter.')).toBeDefined()
  expect(screen.queryByText('Send your first log')).toBeNull()
})

it('does not say that nothing matches when the search failed', async () => {
  vi.mocked(getEvents).mockRejectedValue(new Error('Request failed: 414'))
  renderPage('/?filter=' + encodeURIComponent("@Level = 'Error'"))

  expect(await screen.findByText('Request failed: 414')).toBeDefined()
  expect(screen.queryByText('No events match this filter.')).toBeNull()
})

const isLoadingShown = () => document.querySelector('.animate-pulse') !== null
/** In steps, because nothing renders inside one act: a window that came and went would never be asked for. */
async function pass(ms: number) {
  for (let left = ms; left > 0; left -= 1_000) {
    await act(() => vi.advanceTimersByTimeAsync(Math.min(left, 1_000)))
  }
}
const failAfter = (ms: number, message: string) => () =>
  new Promise<never>((_, reject) => setTimeout(() => reject(new Error(message)), ms))
const SERVER_DOWN = 'Request failed: 502'

// The live window moves every 10 seconds and each move is a new search. Its three retries took
// seven of them, so a server that was down looked like one that was loading.
it.each([
  ['refuses at once', 50, 1_000],
  // longer than a window lasts: every failure belongs to a window already left behind
  ['never answers', 30_000, 31_000],
])('keeps the error on screen while the server %s', async (_, failsAfter, shownFrom) => {
  vi.useFakeTimers()
  vi.mocked(getEvents).mockImplementation(failAfter(failsAfter, SERVER_DOWN))
  renderPage('/', shouldRetry)
  await pass(shownFrom)

  const moments = []
  for (let second = 0; second < 30; second++) {
    moments.push(screen.queryByText(SERVER_DOWN) !== null && !isLoadingShown())
    await pass(1_000)
  }
  expect(moments.filter((isErrorShown) => !isErrorShown)).toHaveLength(0)
})

it('drops the error once the server answers, whatever an older window still reports', async () => {
  vi.useFakeTimers()
  vi.mocked(getEvents)
    .mockImplementationOnce(failAfter(50, SERVER_DOWN))
    .mockImplementationOnce(failAfter(30_000, 'too late to matter'))
    .mockResolvedValue({ events: [SAMPLE_EVENT], hasMore: false, archivedDays: [] })
  renderPage('/', shouldRetry)
  await pass(500)
  expect(screen.queryByText(SERVER_DOWN)).not.toBeNull()

  await pass(10_500)
  expect(screen.queryByText(SERVER_DOWN)).toBeNull()

  // the window after the late failure is still waiting: that is not failed, so the rows stay
  await pass(21_000)
  vi.mocked(getEvents).mockImplementation(() => new Promise(() => {}))
  await pass(10_000)
  expect(screen.queryByText('too late to matter')).toBeNull()
  expect(screen.queryByText('hello there')).not.toBeNull()
})

it.each([
  ['level', () => fireEvent.click(screen.getByRole('button', { name: 'Error' }))],
  ['window', () => fireEvent.click(screen.getByRole('button', { name: /live/i }))],
])('does not carry the error over to a search with another %s', async (_, change) => {
  vi.useFakeTimers()
  vi.setSystemTime('2027-01-02T10:00:03Z')
  vi.mocked(getEvents).mockImplementation(failAfter(50, SERVER_DOWN))
  renderPage('/', shouldRetry)
  await pass(500)
  expect(screen.queryByText(SERVER_DOWN)).not.toBeNull()

  vi.mocked(getEvents).mockImplementation(() => new Promise(() => {}))
  await pass(10_000)
  expect(screen.queryByText(SERVER_DOWN)).not.toBeNull()
  change()
  await pass(100)
  expect(screen.queryByText(SERVER_DOWN)).toBeNull()
  expect(isLoadingShown()).toBe(true)
})

// regression: the API reports which days of the range are in cold storage and the page
// dropped the field, rendering an empty list with no explanation
it('shows the archived-day banner instead of an unexplained empty list', async () => {
  vi.mocked(getEvents).mockResolvedValue({ events: [], hasMore: false, archivedDays: ['2026-07-23'] })
  renderPage()

  expect(await screen.findByText(/1 day in this range is archived/)).toBeDefined()
  expect(screen.getByText('2026-07-23')).toBeDefined()
  // not the "no events yet, send your first log" story — the events exist
  expect(screen.queryByText('Send your first log')).toBeNull()
})

it('extracts the archived range on demand', async () => {
  vi.mocked(getEvents).mockResolvedValue({
    events: [],
    hasMore: false,
    archivedDays: ['2026-07-23', '2026-07-21'],
  })
  renderPage()

  fireEvent.click(await screen.findByRole('button', { name: 'Extract them' }))

  await waitFor(() =>
    // bounds come from the days themselves, so an open-ended range still works
    expect(startHydration).toHaveBeenCalledWith('2026-07-21T00:00:00Z', '2026-07-23T23:59:59Z'),
  )
})

it('keeps the banner hidden when the whole range is hot', async () => {
  vi.mocked(getEvents).mockResolvedValue({ events: [SAMPLE_EVENT], hasMore: false, archivedDays: [] })
  renderPage()

  expect(await screen.findByText('hello there')).toBeDefined()
  expect(screen.queryByText(/archived/)).toBeNull()
})

const TRACE = '0af7651916cd43dd8448eb211c80319c'
// the timeline labels its row with the template, so the message alone finds the row of the list
const TRACED: Event = {
  ...SAMPLE_EVENT, id: 2, messageTemplate: 'hello {Who}', traceId: TRACE, spanId: 'b7ad6b7169203331',
}

/** The list holds one event of the trace; the timeline holds it and one the list has not loaded. */
function mockTrace() {
  const { id, timestamp, level, message, messageTemplate, spanId } = TRACED
  const dot = { id, timestamp, level, message, messageTemplate, service: null, spanId }
  vi.mocked(getEvents).mockResolvedValue({ events: [TRACED], hasMore: false, archivedDays: [] })
  vi.mocked(getTraceEvents).mockResolvedValue({
    events: [{ ...dot, id: 3, level: 'Error', message: 'boom' }, dot],
    hasMore: false,
  })
}

const openTrace = () => renderPage('/?filter=' + encodeURIComponent(`@TraceId = '${TRACE}'`))
const WHOLE: Event = { ...TRACED, id: 3, level: 'Error', message: 'boom', exception: 'Boom: only in the whole event' }

it('shows the trace timeline panel when the filter is exactly a trace filter', async () => {
  mockTrace()
  openTrace()

  expect(await screen.findByText('Trace timeline')).toBeDefined()
})

// regression: "View trace" sets the search text, but level chips and active signals are
// AND-ed into the same string — and the panel was matched against that combined string, so
// turning a signal on made the timeline disappear until it was turned off again. The panel
// answers "which trace am I looking at", which is the search text's question alone.
it('keeps the trace timeline while a signal narrows the list', async () => {
  signals = [{ id: 1, title: 'Errors', filter: "@Level = 'Error'" }]
  mockTrace()
  openTrace()

  expect(await screen.findByText('Trace timeline')).toBeDefined()

  fireEvent.click(screen.getByText('Errors'))
  await waitFor(() => expect(screen.getByText('Trace timeline')).toBeDefined())
})

it('keeps the trace panel hidden for non-trace filters', async () => {
  vi.mocked(getEvents).mockResolvedValue({ events: [SAMPLE_EVENT], hasMore: false, archivedDays: [] })
  renderPage('/?filter=' + encodeURIComponent("@Level = 'Error'"))

  expect(await screen.findByText('hello there')).toBeDefined()
  expect(screen.queryByText('Trace timeline')).toBeNull()
})

// Events used to keep a private live flag, so the button in the same corner meant the rolling
// window on every other page and the tail here — and turning it on threw the chosen range away
// and showed "All time". One flag now: live rolls the window and streams into it.
// It opens on, like every other page: a reader who has just opened a log viewer came for the
// stream, and a reload used to put them back in front of a page with nothing moving on it.
it('opens live and streaming, and stops once it is turned off', async () => {
  renderPage()

  const toggle = await screen.findByRole('button', { name: /Live/ })
  expect(toggle.getAttribute('aria-pressed')).toBe('true')
  expect(useLiveTailSpy.mock.calls.at(-1)?.[0]).toMatchObject({ enabled: true })

  toggle.click()

  // the tail follows the same flag rather than a private one
  await waitFor(() =>
    expect(useLiveTailSpy.mock.calls.at(-1)?.[0]).toMatchObject({ enabled: false }),
  )
  expect(toggle.getAttribute('aria-pressed')).toBe('false')
})

it('keeps a bounded window while paused, instead of falling back to all time', async () => {
  renderPage()
  ;(await screen.findByRole('button', { name: /Live/ })).click()

  // pausing holds the hour that was on screen; it does not widen to everything ever logged
  await waitFor(() => expect(screen.queryByText('All time')).toBeNull())
  expect(vi.mocked(getEvents).mock.calls.at(-1)?.[0]).toEqual(
    expect.objectContaining({ from: expect.any(String), to: expect.any(String) }),
  )
})

// A preset is deliberately not this case: it rolls, so it *is* "now" and the tail keeps
// streaming into it. Two ends typed by hand are the window that contradicts live.
it('stops the tail when a fixed window is typed, since that window is not "now"', async () => {
  renderPage()
  const toggle = await screen.findByRole('button', { name: /Live/ })
  expect(toggle.getAttribute('aria-pressed')).toBe('true')

  screen.getByTitle('Time range').click()
  fireEvent.change(await screen.findByLabelText('To'), { target: { value: '2026-07-24T10:00' } })

  await waitFor(() => expect(toggle.getAttribute('aria-pressed')).toBe('false'))
  expect(useLiveTailSpy.mock.calls.at(-1)?.[0]).toMatchObject({ enabled: false })
})

// the preset half of the same rule, which is what makes "Last 15 minutes" survive a page change
it('keeps streaming when a preset is picked, and narrows the window to it', async () => {
  renderPage()
  const toggle = await screen.findByRole('button', { name: /Live/ })
  expect(toggle.getAttribute('aria-pressed')).toBe('true')

  screen.getByTitle('Time range').click()
  ;(await screen.findByText('Last 15 minutes')).click()

  await waitFor(() => {
    const asked = vi.mocked(getEvents).mock.calls.at(-1)?.[0] as { from: string; to: string }
    const width = new Date(asked.to).getTime() - new Date(asked.from).getTime()
    expect(width).toBe(15 * 60 * 1000)
  })
  expect(toggle.getAttribute('aria-pressed')).toBe('true')
  expect(useLiveTailSpy.mock.calls.at(-1)?.[0]).toMatchObject({ enabled: true })
})

// the timeline is sent without properties and exceptions, so the clicked event is asked for alone
it('opens the whole event when its dot on the timeline is clicked', async () => {
  mockTrace()
  vi.mocked(getEvent).mockResolvedValue(WHOLE)
  openTrace()

  fireEvent.click(await screen.findByRole('button', { name: 'Error: boom' }))

  expect(await screen.findByText(/^Boom: only/, { selector: 'pre' })).toBeDefined()
  expect(vi.mocked(getEvent).mock.calls.map(([id]) => id)).toEqual([3])
})

it('says so when the event behind a dot cannot be loaded', async () => {
  mockTrace()
  vi.mocked(getEvent).mockRejectedValue(new Error('Event not found'))
  openTrace()

  fireEvent.click(await screen.findByRole('button', { name: 'Error: boom' }))
  expect((await screen.findByRole('alert')).textContent).toContain('Event not found')

  // opening something else answers the failure
  fireEvent.click(await screen.findByText('hello there'))
  await waitFor(() => expect(screen.queryByRole('alert')).toBeNull())
})

it.each([
  ['another event is opened', () => fireEvent.click(screen.getByText('hello there'))],
  ['the detail is closed', () => fireEvent.keyDown(document, { key: 'Escape' })],
  ['the trace is left', () => fireEvent.click(screen.getByRole('button', { name: 'Remove filter' }))],
])('drops a slow event once %s', async (_, leave) => {
  mockTrace()
  let answer: (event: Event) => void = () => {}
  vi.mocked(getEvent).mockReturnValue(new Promise((resolve) => { answer = resolve }))
  openTrace()

  await screen.findByText('hello there')
  fireEvent.click(await screen.findByRole('button', { name: 'Error: boom' }))
  await waitFor(() => expect(getEvent).toHaveBeenCalled())
  leave()
  await act(async () => answer(WHOLE))

  expect(screen.queryAllByText(/only in the whole event/)).toHaveLength(0)
})

const TRACE_ADDRESS = `/events?${new URLSearchParams({ filter: `@TraceId = '${TRACE}'` }).toString()}`

// the drawer covers the right half of the page: the step times, the totals and the Live button
it('opens a trace from an event just as a link from Services does', async () => {
  vi.mocked(getEvents).mockResolvedValue({
    events: [{ ...SAMPLE_EVENT, traceId: TRACE }], hasMore: false, archivedDays: [],
  })
  renderPage('/events')
  fireEvent.click(screen.getByRole('button', { name: 'Error' }))
  fireEvent.click(await screen.findByText('hello there'))
  fireEvent.click(await screen.findByRole('button', { name: 'View trace' }))

  await waitFor(() => expect(screen.getByTestId('address').textContent).toBe(TRACE_ADDRESS))
  expect(screen.queryByRole('button', { name: 'View trace' })).toBeNull()
  // the list under it is the whole trace, not what was being looked at before
  await waitFor(() => expect(vi.mocked(getEvents).mock.lastCall?.[0].filter).toBe(`(@TraceId = '${TRACE}')`))
})

it('leaves the trace when the menu entry is clicked', async () => {
  vi.mocked(getEvents).mockResolvedValue({ events: [SAMPLE_EVENT], hasMore: false, archivedDays: [] })
  renderPage(TRACE_ADDRESS)
  await waitFor(() => expect(vi.mocked(getEvents).mock.lastCall?.[0].filter).toContain(TRACE))
  fireEvent.click(screen.getByRole('link', { name: 'Menu' }))

  await waitFor(() => expect(vi.mocked(getEvents).mock.lastCall?.[0].filter ?? '').not.toContain(TRACE))
})

const address = () => new URLSearchParams(screen.getByTestId('address').textContent?.split('?')[1])
const lastFilter = () => vi.mocked(getEvents).mock.lastCall?.[0].filter

it('keeps the filter and the levels in the address, and opens with them', async () => {
  vi.mocked(getEvents).mockResolvedValue({ events: [SAMPLE_EVENT], hasMore: false, archivedDays: [] })
  vi.mocked(validateFilter).mockResolvedValue({ valid: true })
  renderPage('/events')
  const box = await screen.findByLabelText('Type a filter')
  fireEvent.change(box, { target: { value: 'StatusCode >= 500' } })
  fireEvent.submit(box.closest('form')!)
  await waitFor(() => expect(address().get('filter')).toBe('StatusCode >= 500'))
  fireEvent.click(screen.getByRole('button', { name: 'Error' }))
  fireEvent.click(screen.getByRole('button', { name: 'Fatal' }))
  await waitFor(() => expect(Object.fromEntries(address())).toEqual({
    filter: 'StatusCode >= 500', level: 'Error,Fatal',
  }))
  const asked = lastFilter()
  const kept = screen.getByTestId('address').textContent!

  cleanup()
  vi.mocked(getEvents).mockClear()
  renderPage(kept)
  await waitFor(() => expect(lastFilter()).toBe(asked))
  expect(asked).toContain("'Fatal'")
})

it('ignores a level in the address that does not exist', async () => {
  vi.mocked(getEvents).mockResolvedValue({ events: [SAMPLE_EVENT], hasMore: false, archivedDays: [] })
  renderPage('/events?level=Loud,Error')

  await waitFor(() => expect(lastFilter()).toContain("'Error'"))
  expect(lastFilter()).not.toContain('Loud')
})

// the reason comes from a proxy or from SignalR, which know one language
it.each([
  ['en', 'The live stream could not be started.'],
  ['tr', 'Canlı akış başlatılamadı.'],
])('says in the language of the page (%s) that the live tail failed, and leaves the reason as it is', async (lang, said) => {
  vi.mocked(getEvents).mockResolvedValue({ events: [SAMPLE_EVENT], hasMore: false, archivedDays: [] })
  useLiveTailSpy.mockReturnValue({
    events: [], pendingCount: 0, status: 'disconnected', error: 'Bad gateway', flush: () => {},
  })
  renderPage('/events', false, lang)

  expect(await screen.findByText(`${said} Bad gateway`)).toBeDefined()
})

// a reload would otherwise bring back a window the reader has left
it('drops the window of a link from the address once another is chosen', async () => {
  vi.mocked(getEvents).mockResolvedValue({ events: [SAMPLE_EVENT], hasMore: false, archivedDays: [] })
  renderPage('/events?from=2026-07-17T09:00:00.000Z&to=2026-07-17T11:00:00.000Z')
  await waitFor(() => expect(vi.mocked(getEvents).mock.lastCall?.[0].from).toBe('2026-07-17T09:00:00.000Z'))
  expect(address().get('from')).toBe('2026-07-17T09:00:00.000Z')
  fireEvent.click(screen.getByRole('button', { name: /^Live/ }))

  await waitFor(() => expect(address().get('from')).toBeNull())
})

// it took the whole app down: there is nothing above the page to catch it
it('opens with the usual window when a link names a time that is none', async () => {
  vi.mocked(getEvents).mockResolvedValue({ events: [SAMPLE_EVENT], hasMore: false, archivedDays: [] })
  renderPage('/events?from=yesterday&to=2026-13-45')

  expect(await screen.findByText('hello there')).toBeDefined()
  expect(vi.mocked(getEvents).mock.calls.map(([query]) => query.from)).not.toContain('yesterday')
})

// --- the window rolls on ---

const AT_TEN = '2027-01-02T10:00:03Z'
const eventAt = (id: number, timestamp = '2027-01-02T09:59:00.000Z'): Event => ({ ...SAMPLE_EVENT, id, timestamp, message: `event ${id}` })
const pageOf = (ids: number[], hasMore = false) => ({ events: ids.map((id) => eventAt(id)), hasMore, archivedDays: [] })
const waitForever = () => new Promise<never>(() => {})
const shownRows = () => screen.queryAllByText(/^event \d+$/, { selector: 'button *' }).map((row) => Number(row.textContent?.slice(6)))

/** A server with these events, newest first, that hands out three at a time unless asked for more than a page. */
function serve(ids: number[]) {
  vi.mocked(getEvents).mockImplementation(async ({ afterId = Infinity, count = 100 }) => {
    const left = ids.filter((id) => id < afterId)
    const size = count > 100 ? count : 3
    return pageOf(left.slice(0, size), left.length > size)
  })
}

/** The page's scrollbar; jsdom has no layout, so every row counts as on screen. */
const scroller = () => document.querySelector<HTMLElement>('.overflow-y-auto')!
function scrollTo(top: number) {
  scroller().scrollTop = top
  fireEvent.scroll(scroller())
}

async function openLive() {
  vi.useFakeTimers()
  vi.setSystemTime(AT_TEN)
  renderPage('/events', shouldRetry)
  await pass(1_000)
}

it('keeps the rows and the opened event while the next window is on its way', async () => {
  serve([2, 1])
  await openLive()
  fireEvent.click(screen.getByText('event 1'))
  expect(screen.getByRole('button', { name: 'Close' })).toBeDefined()

  vi.mocked(getEvents).mockClear()
  vi.mocked(getEvents).mockImplementation(waitForever)
  for (let second = 0; second < 30; second++) {
    await pass(1_000)
    expect(isLoadingShown()).toBe(false)
    expect(shownRows()).toEqual(expect.arrayContaining([2, 1]))
  }
  expect(getEvents).toHaveBeenCalledTimes(3)
  expect(screen.getByRole('button', { name: 'Close' })).toBeDefined()
})

it.each([
  ['a level is chosen', () => fireEvent.click(screen.getByRole('button', { name: 'Error' }))],
  ['another range is chosen', () => {
    fireEvent.click(screen.getByTitle('Time range'))
    fireEvent.click(screen.getByRole('button', { name: 'Last 6 hours' }))
  }],
])('starts from the loading state at the top when %s', async (_, change) => {
  serve([2, 1])
  await openLive()
  scrollTo(320)
  vi.mocked(getEvents).mockImplementation(waitForever)
  change()
  await pass(1_000)
  expect(isLoadingShown()).toBe(true)
  expect(shownRows()).toEqual([])
  expect(scroller().scrollTop).toBe(0)
})

it('keeps the rows when Live is paused, and loads when it is resumed', async () => {
  serve([2, 1])
  await openLive()
  await pass(5_000)
  scrollTo(320)
  vi.mocked(getEvents).mockImplementation(waitForever)
  vi.setSystemTime('2027-01-02T10:00:11Z') // the pause lands in a window nobody has asked for yet
  fireEvent.click(screen.getByRole('button', { name: /live/i }))
  await pass(1_000)
  expect(shownRows()).toEqual([2, 1])
  expect(scroller().scrollTop).toBe(320)

  vi.setSystemTime('2027-01-02T10:05:00Z')
  fireEvent.click(screen.getByRole('button', { name: /live/i }))
  await pass(1_000)
  expect(isLoadingShown()).toBe(true)
  expect(shownRows()).toEqual([])
})

it('keeps the older pages and the place of a reader who has scrolled down', async () => {
  serve([6, 5, 4, 3, 2, 1])
  await openLive()
  expect(shownRows()).toEqual([6, 5, 4, 3, 2, 1])
  scrollTo(320)

  serve([8, 7, 6, 5, 4, 3, 2, 1])
  await pass(10_000)
  expect(shownRows()).toEqual([8, 7, 6, 5, 4, 3, 2, 1])
  expect(scroller().scrollTop).toBe(320 + 2 * 32)
})

it('shows the new events to a reader who is at the top', async () => {
  serve([2, 1])
  await openLive()
  serve([3, 2, 1])
  await pass(10_000)
  expect(shownRows()).toEqual([3, 2, 1])
  expect(scroller().scrollTop).toBe(0)
})

it('leaves no gap when more events than a page came in above the reader', async () => {
  serve([3, 2, 1])
  await openLive()
  scrollTo(320)
  serve([12, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1])
  await pass(10_000)
  expect(shownRows()).toEqual([12, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1])
  expect(scroller().scrollTop).toBe(320 + 9 * 32)
})

it('drops a row once the window has left it behind', async () => {
  const old = eventAt(1, '2027-01-02T09:00:05.000Z')
  vi.mocked(getEvents).mockResolvedValue({ events: [eventAt(5), eventAt(4), old], hasMore: false, archivedDays: [] })
  await openLive()
  scrollTo(320)
  expect(shownRows()).toEqual([5, 4, 1])
  vi.mocked(getEvents).mockImplementation(async ({ afterId }) => pageOf(afterId ? [] : [6, 5], !afterId))
  await pass(10_000)
  expect(shownRows()).toEqual([6, 5, 4])
})

it('lists an event once and in its place when both the tail and the search bring it', async () => {
  const tail = { events: [eventAt(4), eventAt(3)] as never[], pendingCount: 0, status: 'disconnected' as const, error: null, flush: () => {} }
  useLiveTailSpy.mockReturnValue(tail)
  serve([6, 5, 4])
  await openLive()
  expect(shownRows()).toEqual([6, 5, 4, 3])
})

it('does not keep old rows once a refresh has failed', async () => {
  serve([2, 1])
  await openLive()
  vi.mocked(getEvents).mockImplementation(failAfter(50, SERVER_DOWN))
  await pass(20_000)
  expect(screen.queryByText(SERVER_DOWN)).not.toBeNull()
  expect(shownRows()).toEqual([])

  serve([3, 2, 1])
  await pass(10_000)
  expect(screen.queryByText(SERVER_DOWN)).toBeNull()
  expect(shownRows()).toEqual([3, 2, 1])
})

// "nothing matches" reads as an answer, and the server has just failed to give one
it('does not say that nothing matches once a refresh has failed, even before the retries are over', async () => {
  serve([])
  vi.mocked(getHealth).mockResolvedValue({ status: 'ok', eventCount: 9, dbSizeBytes: 0, freeDiskBytes: 0 } as never)
  await openLive()
  expect(screen.queryByText('No events match this filter.')).not.toBeNull()
  vi.mocked(getEvents).mockImplementation(failAfter(50, SERVER_DOWN))
  await pass(11_000)
  expect(screen.queryByText('No events match this filter.')).toBeNull()
  expect(screen.queryByText(SERVER_DOWN)).not.toBeNull()
})
