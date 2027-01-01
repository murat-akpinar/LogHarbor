// @vitest-environment jsdom
import { afterEach, describe, expect, it, vi } from 'vitest'
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { MemoryRouter } from 'react-router-dom'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { LanguageProvider } from '../i18n'
import { TimeRangeProvider } from '../hooks/TimeRangeProvider'
import { DashboardPage } from './DashboardPage'
import * as stats from '../api/stats'
import * as alertsApi from '../api/alerts'

const FIFTEEN_MIN_MS = 15 * 60 * 1000
const HOUR_MS = 60 * 60 * 1000
const ISO = '2026-07-24T10:00:00.000Z'

const SUMMARY = {
  // Warning 57 can't collide with the heatmap's 0-23 hour axis labels
  total: 200,
  byLevel: { Verbose: 0, Debug: 0, Information: 133, Warning: 57, Error: 10, Fatal: 10 },
}
const BUCKET_START = '2026-07-24T10:00:00.000Z'
const NEXT_BUCKET = '2026-07-24T10:01:00.000Z'
// the same two columns every lane of the timeline is drawn on; the volume buckets add up to
// SUMMARY, because the chart and the summary are two readings of one window
const VOLUME = {
  buckets: [
    { start: BUCKET_START, counts: { Verbose: 0, Debug: 0, Information: 100, Warning: 40, Error: 6, Fatal: 4 } },
    { start: NEXT_BUCKET, counts: { Verbose: 0, Debug: 0, Information: 33, Warning: 17, Error: 4, Fatal: 6 } },
  ],
}
function statusBuckets(first: number, second: number) {
  const zero = { Verbose: 0, Debug: 0, Warning: 0, Error: 0, Fatal: 0 }
  return {
    buckets: [
      { start: BUCKET_START, counts: { ...zero, Information: first } },
      { start: NEXT_BUCKET, counts: { ...zero, Information: second } },
    ],
  }
}
const LATENCY = {
  avgMs: 24,
  p95Ms: 180,
  sampled: 200,
  buckets: [
    { start: BUCKET_START, avgMs: 22, p95Ms: 140 },
    { start: NEXT_BUCKET, avgMs: 26, p95Ms: 220 },
  ],
}
const TOP_ERRORS = {
  errors: [{ template: 'Order {OrderId} failed', level: 'Error', count: 42, firstSeen: ISO, lastSeen: ISO }],
}
const TOP_EXCEPTIONS = {
  exceptions: [{ type: 'System.NullReferenceException', count: 12, firstSeen: ISO, lastSeen: ISO }],
}
const SERVICES = { services: [{ service: 'OrderService', total: 120, errorCount: 6, p95ElapsedMs: 250 }] }
const SLOW = {
  operations: [{ template: 'GET /orders', baselineP95: 100, currentP95: 400, count: 30 }],
  timedOperationCount: 5,
  comparableOperationCount: 5,
}
const OPERATIONS = {
  operations: [
    { template: 'GET /articles', method: 'GET', route: '/articles', total: 90, errorCount: 2, p95ElapsedMs: 512, folded: false },
  ],
}
const USERS = { users: [{ value: 'user-7', total: 33, errorCount: 3, lastSeen: ISO }] }

const LAG = {
  lateAfterSeconds: 60,
  lag: {
    total: 200, lateCount: 3, skewedCount: 0,
    p50Seconds: 0.5, p95Seconds: 2, maxSeconds: 604800,
    worstTimestamp: '2026-07-18T13:10:37.0000000Z',
    worstIngestedAt: '2026-07-24T23:28:52.0000000Z',
  },
}

/**
 * Per-test answers, cleared in afterEach.
 *
 * Not mockResolvedValue on the mock itself: vi.resetAllMocks() clears recorded calls but keeps
 * implementations, so one test's stub silently answers every test that runs after it.
 */
const stub = vi.hoisted(() => ({
  histogram: null as { buckets: { start: string; counts: Record<string, number> }[] } | null,
  operations: null as { operations: unknown[] } | null,
  /** Answers the previous-period call only; null means both windows read the same summary. */
  previousSummary: null as { total: number; byLevel: Record<string, number> } | null,
  previousBefore: '',
  /** Alert rules as the server would answer them; empty is a quiet dashboard. */
  alerts: [] as Record<string, unknown>[],
}))

/** A rule that fired a minute ago and is not acknowledged: alarming. */
function firingRule(over: Record<string, unknown> = {}) {
  return {
    id: 1,
    title: 'checkout-errors',
    signalId: 7,
    thresholdCount: 10,
    windowMinutes: 5,
    webhookUrl: 'https://example.com/hook',
    isEnabled: true,
    createdAt: '2026-07-24T09:00:00.0000000Z',
    lastTriggeredAt: new Date(Date.now() - 60_000).toISOString(),
    lastError: null,
    payloadFormat: 'generic',
    condition: 'at-least',
    acknowledgedUntil: null,
    acknowledgedBy: null,
    ...over,
  }
}

vi.mock('../api/stats', () => ({
  getSummary: vi.fn(async (params: { to: string }) =>
    stub.previousSummary !== null && params.to < stub.previousBefore ? stub.previousSummary : SUMMARY,
  ),
  // one endpoint feeds four series: the volume lane unfiltered, the request lane per class
  getHistogram: vi.fn(async (params: { filter?: string }) => {
    if (params.filter?.includes('StatusCode >= 500')) return statusBuckets(2, 1)
    if (params.filter?.includes('StatusCode >= 400')) return statusBuckets(7, 5)
    if (params.filter?.includes('StatusCode < 400')) return statusBuckets(80, 40)
    return stub.histogram ?? VOLUME
  }),
  getLatency: vi.fn(async () => LATENCY),
  getHeatmap: vi.fn(async () => ({ cells: [] })),
  getIngestionLag: vi.fn(async () => LAG),
  getTopErrors: vi.fn(async () => TOP_ERRORS),
  getTopExceptions: vi.fn(async () => TOP_EXCEPTIONS),
  getServices: vi.fn(async () => SERVICES),
  getSlowOperations: vi.fn(async () => SLOW),
  getOperations: vi.fn(async () => stub.operations ?? OPERATIONS),
  getUserActivity: vi.fn(async () => USERS),
}))

vi.mock('../api/alerts', () => ({
  getAlerts: vi.fn(async () => stub.alerts),
  acknowledgeAlert: vi.fn(async () => stub.alerts[0]),
  resumeAlert: vi.fn(async () => stub.alerts[0]),
  createAlert: vi.fn(),
  updateAlert: vi.fn(),
  deleteAlert: vi.fn(),
}))

vi.mock('../api/signals', () => ({
  getSignals: vi.fn(async () => [
    { id: 7, title: 'checkout errors', filter: "@Level = 'Error'", createdAt: '2026-07-24T09:00:00.0000000Z' },
  ]),
  createSignal: vi.fn(),
  updateSignal: vi.fn(),
  deleteSignal: vi.fn(),
}))

vi.mock('../hooks/useAuth', () => ({ useIsAdmin: () => true }))

function renderPage() {
  localStorage.setItem('logharbor-lang', 'en')
  const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  return render(
    <QueryClientProvider client={queryClient}>
      <LanguageProvider>
        <TimeRangeProvider>
        <MemoryRouter>
          <DashboardPage />
        </MemoryRouter>
      </TimeRangeProvider>
      </LanguageProvider>
    </QueryClientProvider>,
  )
}

afterEach(() => {
  cleanup()
  localStorage.clear()
  // resetAllMocks, not clearAllMocks: clear wipes recorded calls but leaves an
  // implementation an earlier test installed, which then answers every test after it
  // (found 2026-08-01 by running the suite with --sequence.shuffle)
  vi.resetAllMocks()
  stub.histogram = null
  stub.operations = null
  stub.previousSummary = null
  stub.previousBefore = ''
  stub.alerts = []
})

describe('DashboardPage', () => {
  // "No errors" and 0.0% are answers; a server that could not be asked has given none
  it('does not read a failed request as nothing wrong', async () => {
    const gone = new Error('disk is gone')
    for (const ask of [
      stats.getSummary, stats.getTopErrors, stats.getTopExceptions, stats.getOperations, stats.getSlowOperations,
      stats.getServices, stats.getUserActivity, stats.getHeatmap,
    ]) vi.mocked(ask as () => Promise<unknown>).mockRejectedValue(gone)
    renderPage()

    // the banner for the summary, one for each of the six panels and one for the heatmap
    await waitFor(() => expect(screen.getAllByText('disk is gone')).toHaveLength(8))
    for (const calm of ['No errors in the selected range.', 'No exceptions in the selected range.', '0.0%', '0']) {
      expect(screen.queryByText(calm)).toBeNull()
    }
  })

  it('says so when only the requests of the timeline could not be read', async () => {
    vi.mocked(stats.getHistogram).mockImplementation(async ({ filter }) => {
      if (filter) throw new Error('status codes are out of reach')
      return VOLUME as Awaited<ReturnType<typeof stats.getHistogram>>
    })
    renderPage()

    expect(await screen.findByText('status codes are out of reach')).toBeDefined()
    expect(screen.queryByText(/StatusCode property/)).toBeNull()
  })

  it('does not call a panel empty while its answer is on the way', () => {
    vi.mocked(stats.getTopErrors).mockReturnValue(new Promise(() => {}))
    renderPage()

    expect(screen.queryByText('No errors in the selected range.')).toBeNull()
  })

  it('compares nothing with the window before while the current one is on its way', async () => {
    const cutoff = new Date(Date.now() - 30 * 60 * 1000).toISOString()
    vi.mocked(stats.getSummary).mockImplementation(({ to }) =>
      to < cutoff ? Promise.resolve(SUMMARY) : new Promise(() => {}))
    const { container } = renderPage()

    expect(await screen.findByText('Order {OrderId} failed')).toBeDefined()
    expect(container.textContent).not.toContain('vs previous period')

    screen.getAllByRole('button', { name: 'What is this?' })[1].focus()
    expect((await screen.findByRole('tooltip')).textContent).not.toContain('0 of 0 events')
  })

  it('reads no count off a column for the requests that are still on their way', async () => {
    vi.mocked(stats.getHistogram).mockImplementation(({ filter }) =>
      filter ? new Promise(() => {}) : Promise.resolve(VOLUME as Awaited<ReturnType<typeof stats.getHistogram>>))
    renderPage()

    fireEvent.mouseEnter((await screen.findAllByRole('button', { name: /events$/ }))[0])
    const readout = (await screen.findByText('Total')).closest('.w-52')!
    expect(readout.textContent).toContain('5xx—')
    expect(readout.textContent).toContain('Total150')
  })

  // the alarm deck shows nothing when all is well, so its silence has to be explained
  it('says so when the alert rules could not be read', async () => {
    vi.mocked(alertsApi.getAlerts).mockRejectedValue(new Error('alerts are out of reach'))
    renderPage()

    expect(await screen.findByText('alerts are out of reach')).toBeDefined()
  })

  it('shows the error rate and level breakdown from the summary', async () => {
    renderPage()
    // rate = (Error 10 + Fatal 10) / total 200 = 10.0%, and it reads once: the glance tile
    expect(await screen.findAllByText('10.0%')).toHaveLength(1)
    // the volume lane's legend is its readout, so the warning count is in it
    expect(screen.getByText('57')).toBeDefined()
  })

  // the other two lanes of the timeline have always explained an empty range; this one drew a
  // 200px hole instead, which is what a fresh install sees on the page it lands on
  it('says why the volume lane is empty instead of leaving a blank strip', async () => {
    stub.histogram = { buckets: [{ start: BUCKET_START, counts: { Verbose: 0, Debug: 0, Information: 0, Warning: 0, Error: 0, Fatal: 0 } }] }
    renderPage()

    expect(await screen.findByText('No events in the selected range.')).toBeDefined()
  })

  // isolating a level that has nothing in it is the same hole, reached from a populated range
  it('says which level is empty when one is isolated to nothing', async () => {
    stub.histogram = { buckets: [{ start: BUCKET_START, counts: { Verbose: 0, Debug: 0, Information: 133, Warning: 57, Error: 10, Fatal: 0 } }] }
    renderPage()
    const fatal = await screen.findByRole('button', { name: /Fatal/ })
    fatal.click()

    expect(await screen.findByText('No Fatal events in the selected range.')).toBeDefined()
  })

  // a headline number on its own says nothing about whether today is unusual; the tiles exist
  // for the comparison, so the comparison is what has to be right
  it('measures the headline figures against the window before them', async () => {
    // the rolling window is the last hour, so the previous window is the one ending before it
    const cutoff = new Date(Date.now() - 30 * 60 * 1000).toISOString()
    const PREVIOUS = {
      total: 100,
      byLevel: { Verbose: 0, Debug: 0, Information: 60, Warning: 0, Error: 20, Fatal: 20 },
    }
    stub.previousBefore = cutoff
    stub.previousSummary = PREVIOUS

    const { container } = renderPage()
    expect(await screen.findByText('Activity')).toBeDefined()

    // events 200 against 100, errors 20 against 40
    await waitFor(() => expect(container.textContent).toContain('↑ 100%'))
    expect(container.textContent).toContain('↓ 50%')
    expect(container.textContent).toContain('vs previous period')
  })

  it('leaves the comparison off when the previous window held nothing', async () => {
    const cutoff = new Date(Date.now() - 30 * 60 * 1000).toISOString()
    stub.previousBefore = cutoff
    stub.previousSummary = { total: 0, byLevel: { Verbose: 0, Debug: 0, Information: 0, Warning: 0, Error: 0, Fatal: 0 } }

    const { container } = renderPage()
    expect(await screen.findByText('Activity')).toBeDefined()

    await waitFor(() => expect(container.textContent).toContain('200'))
    expect(container.textContent).not.toContain('vs previous period')
  })

  // it looks like the filter it is on the Requests tab, so it has to behave like one here:
  // it used to navigate away on the first click, which made it feel broken
  it('isolates a status class in place instead of leaving the page', async () => {
    renderPage()

    const only5xx = await screen.findByRole('button', { name: /5xx/ })
    expect(only5xx.getAttribute('aria-pressed')).toBe('false')

    fireEvent.click(only5xx)

    await waitFor(() => expect(only5xx.getAttribute('aria-pressed')).toBe('true'))
    // and the way out carries the class the reader picked
    expect(screen.getAllByRole('link').map((a) => a.getAttribute('href'))).toContain(
      '/performance?status=server',
    )
  })

  // the request chips isolated their class from the start; a legend that reads the same on the
  // other two lanes has to behave the same, which the owner spotted immediately
  it('lets every lane isolate one of its series', async () => {
    renderPage()

    const warn = await screen.findByRole('button', { name: /^Warn/ })
    expect(warn.getAttribute('aria-pressed')).toBe('false')
    fireEvent.click(warn)
    await waitFor(() => expect(warn.getAttribute('aria-pressed')).toBe('true'))

    const avg = screen.getByRole('button', { name: /^Avg/ })
    fireEvent.click(avg)
    await waitFor(() => expect(avg.getAttribute('aria-pressed')).toBe('true'))

    // each lane is its own lens: picking a line does not clear the level above it
    expect(warn.getAttribute('aria-pressed')).toBe('true')
  })

  // four charts with four time axes made the reader measure across the page; one axis means a
  // slow minute and the errors inside it are the same column
  it('draws volume, duration and requests as lanes of one timeline', async () => {
    renderPage()

    expect(await screen.findByText('Duration')).toBeDefined()
    expect(screen.getByText('Requests')).toBeDefined()
    // one axis for three lanes, not one each — that is what makes them read as one timeline.
    // (Its ticks are laid out from the measured width, which jsdom has none of, so this asserts
    // the count of axes rather than their labels; the labels are covered in timeAxis.test.)
    expect(await screen.findAllByTestId('time-axis')).toHaveLength(1)
  })

  it('reads every lane off the column under the pointer', async () => {
    renderPage()

    const columns = await screen.findAllByRole('button', { name: /events$/ })
    expect(columns).toHaveLength(2)

    // the lane legends hold the window's figures until a column is picked out
    expect(screen.queryByText('22 ms')).toBeNull()
    fireEvent.mouseEnter(columns[0])

    // one readout for the whole column: volume, duration and status at that instant
    expect(await screen.findByText('22 ms')).toBeDefined()
    expect(screen.getByText('140 ms')).toBeDefined()
    expect(screen.getByText('150')).toBeDefined()
  })

  it('groups content under sections and links Activity to Events', async () => {
    renderPage()
    expect(await screen.findByText('Activity')).toBeDefined()
    expect(screen.getByText('Errors & performance')).toBeDefined()
    const hrefs = screen.getAllByRole('link').map((a) => a.getAttribute('href'))
    expect(hrefs).toContain('/events')
    // the section, its top errors and its top exceptions are samples of the same page
    expect(hrefs.filter((href) => href === '/errors')).toHaveLength(3)
    // and so are the routes, the slowest operations and the timeline's request lane
    expect(hrefs.filter((href) => href === '/performance')).toHaveLength(3)
  })

  it('renders the analysis, service and user panels', async () => {
    renderPage()
    expect(await screen.findByText('Order {OrderId} failed')).toBeDefined()
    expect(await screen.findByText('OrderService')).toBeDefined()
    expect(await screen.findByText('user-7')).toBeDefined()
    const hrefs = screen.getAllByRole('link').map((a) => a.getAttribute('href'))
    expect(hrefs).toContain('/services')
    expect(hrefs).toContain('/users')
  })

  it('lists routes with their p95 latency, verb apart from path', async () => {
    renderPage()
    // the verb is its own coloured label, so a write stands out among reads before reading paths
    expect(await screen.findByText('GET')).toBeDefined()
    expect(screen.getByText('/articles')).toBeDefined()
    expect(screen.getByText('512 ms')).toBeDefined()
    // 512 ms is under the 1 s line, and the panel says so rather than staying silent
    expect(screen.getByText('This route is under 1 s')).toBeDefined()
  })

  // splitting one request template into routes makes each route smaller than a busy job
  // template, so ordering by volume alone would push every route off a panel called Routes
  it('shows routes even when busier operations are not routes', async () => {
    stub.operations = {
      operations: [
        { template: 'Processed job {JobId}', method: null, route: null, total: 400, errorCount: 0, p95ElapsedMs: 20, folded: false },
        { template: 'GET /articles', method: 'GET', route: '/articles', total: 90, errorCount: 2, p95ElapsedMs: 512, folded: false },
      ],
    }
    renderPage()

    expect(await screen.findByText('/articles')).toBeDefined()
    expect(screen.queryByText('Processed job {JobId}')).toBeNull()
  })

  it('counts the routes over the latency line', async () => {
    stub.operations = {
      operations: [
        { template: 'GET /articles', method: 'GET', route: '/articles', total: 90, errorCount: 2, p95ElapsedMs: 512, folded: false },
        { template: 'POST /orders', method: 'POST', route: '/orders', total: 40, errorCount: 0, p95ElapsedMs: 2450, folded: false },
      ],
    }
    renderPage()

    expect(await screen.findByText('1 of 2 routes over 1 s')).toBeDefined()
    expect(screen.getByText('2.5 s')).toBeDefined()
  })

  // live by default on the rolling hour: a reload used to land on a dashboard with nothing
  // moving on it, which reads as broken rather than as an idle server
  it('opens live, on an hour-wide window, with the range picker beside it', async () => {
    renderPage()
    const toggle = await screen.findByRole('button', { name: 'Live' })
    expect(toggle.getAttribute('aria-pressed')).toBe('true')
    expect(screen.getByTitle('Time range')).toBeDefined()

    const queried = vi.mocked(stats.getSummary).mock.calls.at(-1)?.[0]
    const width = new Date(queried!.to).getTime() - new Date(queried!.from).getTime()
    expect(width).toBeGreaterThanOrEqual(HOUR_MS - 60_000)
    expect(width).toBeLessThanOrEqual(HOUR_MS + 60_000)
  })

  // the strip sits above the volume charts because it says whether to trust their x-axis
  it('shows how late events arrived, above the charts', async () => {
    renderPage()

    // the tile above prints the same label before any data lands, so wait on the strip's numbers
    expect(await screen.findByText(/worst 7d/)).toBeDefined()
    expect(screen.getByText(/3 arrived late/)).toBeDefined()
  })

  it('picking a preset narrows the queried window', async () => {
    renderPage()

    const picker = await screen.findByTitle('Time range')
    picker.click()
    ;(await screen.findByText('Last 15 minutes')).click()

    const getSummary = vi.mocked(stats.getSummary)
    await waitFor(() => {
      // two windows are queried — the visible one and the one before it, for the tile
      // comparison — so the window under test is the one that *starts* latest. Picking by `to`
      // used to work only because live mode kept moving it; the window holds still now, so
      // several calls share an end and the tie went to the widest, oldest one.
      const visible = getSummary.mock.calls
        .map((call) => call[0])
        .reduce<{ from: string; to: string } | null>(
          (latest, params) => (latest === null || params.from > latest.from ? params : latest),
          null,
        )
      expect(visible).not.toBeNull()
      const width = Date.now() - new Date((visible as { from: string }).from).getTime()
      expect(width).toBeLessThanOrEqual(FIFTEEN_MIN_MS + 60_000)
    })
  })

  // A tile is a number and a word, and the word cannot carry "only events with an Elapsed
  // property are timed at all". Every figure up there can be misread in one specific way, and
  // the explanation exists to name that way rather than to restate the label.
  describe('explaining a figure', () => {
    it('says what the error rate is made of, in the numbers of this very reading', async () => {
      renderPage()
      const tiles = await screen.findAllByRole('button', { name: 'What is this?' })
      // events, error rate, avg, p95, services — in the order the band is laid out
      tiles[1].focus()

      const tip = await screen.findByRole('tooltip')
      expect(tip.textContent).toContain('share of events logged at Error or Fatal')
      // 10 Error + 10 Fatal of 200, taken from the summary this page is drawing
      expect(tip.textContent).toContain('20 of 200 events')
      // the caveat, which is the half that makes it worth opening
      expect(tip.textContent).toContain('not HTTP status codes')
    })

    it('warns that a p95 only describes what was timed', async () => {
      renderPage()
      const tiles = await screen.findAllByRole('button', { name: 'What is this?' })
      tiles[3].focus()

      const tip = await screen.findByRole('tooltip')
      expect(tip.textContent).toContain('95 of every 100 timed events')
      expect(tip.textContent).toContain('measured work, not all traffic')
    })

    it('explains the arrow where there is one, and not where there is not', async () => {
      renderPage()
      const tiles = await screen.findAllByRole('button', { name: 'What is this?' })

      tiles[0].focus()
      expect((await screen.findByRole('tooltip')).textContent).toContain('window immediately before it')

      // active services carries no delta, so explaining one would describe something absent
      fireEvent.keyDown(window, { key: 'Escape' })
      tiles[4].focus()
      expect((await screen.findByRole('tooltip')).textContent).not.toContain('window immediately before it')
    })
  })
})

describe('alarm state', () => {
  // an alert used to fire into a webhook and nowhere else: the dashboard looked the same
  // whether everything was fine or the checkout had been erroring for ten minutes
  it('raises a deck naming what is firing, and dims the rest of the page', async () => {
    stub.alerts = [firingRule()]
    renderPage()

    const deck = await screen.findByRole('alert')
    expect(deck.textContent).toContain('An alert is firing')
    expect(deck.textContent).toContain('checkout-errors')
    // the signal it watches, resolved for the reader once that query lands, and the way into
    // its events
    expect(await screen.findByText(/checkout errors/)).toBeDefined()
    expect(await screen.findByRole('link', { name: 'Open events' })).toBeDefined()

    const dimmed = document.querySelector('[data-dimmed]')
    expect(dimmed).not.toBeNull()
    expect(dimmed!.textContent).toContain('Activity')
  })

  it('says nothing at all when no rule is firing', async () => {
    stub.alerts = [firingRule({ lastTriggeredAt: '2026-07-24T08:00:00.0000000Z' })]
    renderPage()

    await screen.findByText('Activity')
    expect(screen.queryByRole('alert')).toBeNull()
    expect(document.querySelector('[data-dimmed]')).toBeNull()
  })

  it('leaves an acknowledged rule out of the alarm', async () => {
    stub.alerts = [firingRule({ acknowledgedUntil: new Date(Date.now() + 3_600_000).toISOString() })]
    renderPage()

    await screen.findByText('Activity')
    expect(screen.queryByRole('alert')).toBeNull()
  })

  // the deck is where somebody actually meets the alarm, so it carries the lever
  it('acknowledges from the deck itself', async () => {
    stub.alerts = [firingRule()]
    renderPage()
    await screen.findByRole('alert')

    screen.getByRole('button', { name: 'Acknowledge for 1h' }).click()

    await waitFor(() => expect(vi.mocked(alertsApi.acknowledgeAlert)).toHaveBeenCalledWith(1, 60))
  })
})
