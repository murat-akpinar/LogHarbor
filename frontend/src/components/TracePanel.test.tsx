// @vitest-environment jsdom
import { afterEach, expect, it, vi } from 'vitest'
import { act, cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { LanguageProvider } from '../i18n'
import { getTrace, getTraceEvents } from '../api/traces'
import type { TraceEvent } from '../types'
import { TracePanel } from './TracePanel'
import { DURATION_W, LABEL_W } from './SpanTimeline'

vi.mock('../api/traces', () => ({
  getTraceEvents: vi.fn(async () => ({ events: [], hasMore: false })),
  getTrace: vi.fn(async () => ({ spans: [], hasMore: false })),
}))

const TRACE = '0af7651916cd43dd8448eb211c80319c'

function makeEvent(overrides: Partial<TraceEvent>): TraceEvent {
  return {
    id: 1,
    timestamp: '2026-07-18T10:00:00.000Z',
    level: 'Information',
    message: 'msg',
    messageTemplate: null,
    service: null,
    spanId: null,
    ...overrides,
  }
}

/** A 120 ms root span, the smallest trace that still has a shape to zoom into. */
function span() {
  return {
    traceId: TRACE, spanId: 'root', parentSpanId: null, name: 'GET /cart', kind: 'server',
    service: 'checkout', startTimestamp: '2026-07-18T10:00:00.000Z', durationMs: 120,
    statusCode: 'error', statusMessage: 'boom', attributes: null,
  }
}

afterEach(() => {
  cleanup()
  localStorage.clear()
  // resetAllMocks, not clearAllMocks: clear wipes recorded calls but leaves an
  // implementation an earlier test installed, which then answers every test after it
  // (found 2026-08-01 by running the suite with --sequence.shuffle)
  vi.resetAllMocks()
})

function renderPanel(onSelectEvent: (id: number) => void = () => {}) {
  localStorage.setItem('logharbor-lang', 'en')
  const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  render(
    <QueryClientProvider client={queryClient}>
      <LanguageProvider>
        <TracePanel traceId={TRACE} onSelectEvent={onSelectEvent} />
      </LanguageProvider>
    </QueryClientProvider>,
  )
}

it('renders span rows with service, label, duration and a spanless row', async () => {
  vi.mocked(getTraceEvents).mockResolvedValue({
    events: [
      makeEvent({ id: 3, timestamp: '2026-07-18T10:00:00.250Z', spanId: 'b7ad6b7169203331' }),
      makeEvent({
        id: 2,
        timestamp: '2026-07-18T10:00:00.100Z',
        spanId: 'b7ad6b7169203331',
        messageTemplate: 'GET {Path}',
        service: 'checkout',
      }),
      makeEvent({ id: 1, message: 'orphan log' }),
    ],
    hasMore: false,
  })
  renderPanel()

  expect(await screen.findByText('Trace timeline')).toBeDefined()
  expect(screen.getByText('checkout')).toBeDefined()
  expect(screen.getByText('GET {Path}')).toBeDefined()
  expect(screen.getByText('150 ms')).toBeDefined()
  expect(screen.getByText('(no span)')).toBeDefined()
  // the single-event spanless row has no duration
  expect(screen.getByText('—')).toBeDefined()
})

it('hands the id of the clicked dot to onSelectEvent', async () => {
  const boom = makeEvent({
    id: 2,
    timestamp: '2026-07-18T10:00:00.100Z',
    spanId: 'b7ad6b7169203331',
    level: 'Error',
    message: 'boom',
  })
  vi.mocked(getTraceEvents).mockResolvedValue({
    events: [boom, makeEvent({ id: 1, spanId: 'b7ad6b7169203331' })],
    hasMore: false,
  })
  const onSelectEvent = vi.fn()
  renderPanel(onSelectEvent)

  ;(await screen.findByRole('button', { name: 'Error: boom' })).click()
  expect(onSelectEvent).toHaveBeenCalledWith(2)
})

it('notes truncation when the API reports more events than fetched', async () => {
  vi.mocked(getTraceEvents).mockResolvedValue({
    events: [makeEvent({ id: 1, spanId: 'b7ad6b7169203331' })],
    hasMore: true,
  })
  renderPanel()

  expect(await screen.findByText('Showing the newest 1000 events of this trace; older failures are not counted.')).toBeDefined()
})

it('explains when the whole trace carries no span ids', async () => {
  vi.mocked(getTraceEvents).mockResolvedValue({
    events: [makeEvent({ id: 1 }), makeEvent({ id: 2, timestamp: '2026-07-18T10:00:00.100Z' })],
    hasMore: false,
  })
  renderPanel()

  expect(await screen.findByText('This trace carries no span ids; events sit on one timeline.')).toBeDefined()
  expect(screen.queryByText('(no span)')).toBeNull()
})

it('renders the real waterfall when the trace has spans', async () => {
  vi.mocked(getTrace).mockResolvedValue({
    spans: [
      {
        traceId: TRACE, spanId: 'root', parentSpanId: null, name: 'GET /cart', kind: 'server',
        service: 'checkout', startTimestamp: '2026-07-18T10:00:00.000Z', durationMs: 120,
        statusCode: 'error', statusMessage: 'boom', attributes: null,
      },
    ],
    hasMore: false,
  })
  vi.mocked(getTraceEvents).mockResolvedValue({ events: [], hasMore: false })
  renderPanel()

  expect(await screen.findByRole('button', { name: /GET \/cart/ })).toBeDefined()
  // twice, and correctly so: a one-span trace's total IS that span's duration — once in the
  // header's Total chip, once in the row's own duration column
  expect(screen.getAllByText('120 ms')).toHaveLength(2)
  // the header names what the trace is and what it cost, before any bar is read
  expect(screen.getByRole('heading', { name: 'GET /cart' })).toBeDefined()

  // clicking the span opens its detail with the status message
  screen.getByRole('button', { name: /GET \/cart/ }).click()
  expect(await screen.findByText(/error — boom/)).toBeDefined()
})

// spans that finish in a millisecond are a single pixel at fit width; zoom is the only way to
// see the order they ran in
it('stretches the timeline on zoom and snaps back to fit', async () => {
  vi.mocked(getTrace).mockResolvedValue({ spans: [span()], hasMore: false })
  renderPanel()

  await screen.findByRole('button', { name: /GET \/cart/ })
  const track = screen.getByTestId('span-timeline')
  expect(track.style.width).toBe('100%')
  expect((screen.getByLabelText('Fit the whole trace') as HTMLButtonElement).disabled).toBe(true)

  screen.getByLabelText('Zoom in').click()

  await waitFor(() => expect(screen.getByTestId('span-timeline').style.width).toBe('160%'))
  expect(screen.getByText('1.6×')).toBeDefined()

  screen.getByLabelText('Fit the whole trace').click()
  await waitFor(() => expect(screen.getByTestId('span-timeline').style.width).toBe('100%'))
})

it('reads the offset under the pointer off the time axis', async () => {
  vi.mocked(getTrace).mockResolvedValue({ spans: [span()], hasMore: false })
  renderPanel()

  await screen.findByRole('button', { name: /GET \/cart/ })
  const track = screen.getByTestId('span-timeline')
  // jsdom has no layout: give the element a box so the pointer maths has something to divide by
  Object.defineProperty(track, 'getBoundingClientRect', {
    value: () => ({ left: 0, top: 0, right: 640, bottom: 100, width: 640, height: 100, x: 0, y: 0, toJSON: () => ({}) }),
  })

  // the track is what is left of 640px once the label and duration columns have taken theirs;
  // the widths come from the component so this cannot drift when a column is resized
  const trackWidth = 640 - LABEL_W - DURATION_W
  fireEvent.mouseMove(track, { clientX: LABEL_W + trackWidth / 2 })
  expect(await screen.findByText('60.0ms')).toBeDefined()

  fireEvent.mouseLeave(track)
  await waitFor(() => expect(screen.queryByText('60.0ms')).toBeNull())
})

it('falls back to the inferred layout when the trace has no spans', async () => {
  vi.mocked(getTrace).mockResolvedValue({ spans: [], hasMore: false })
  vi.mocked(getTraceEvents).mockResolvedValue({
    events: [makeEvent({ id: 1, spanId: 'b7ad6b7169203331', messageTemplate: 'inferred-op' })],
    hasMore: false,
  })
  renderPanel()

  expect(await screen.findByText('inferred-op')).toBeDefined()
})

/** gateway → cart → postgresql, 200 ms end to end; the query is where the time went. */
function journey() {
  const base = { traceId: TRACE, kind: 'server', statusCode: 'unset', statusMessage: null, attributes: null }
  return [
    { ...base, spanId: 'root', parentSpanId: null, name: 'POST /checkout', service: 'gateway',
      startTimestamp: '2026-07-18T10:00:00.000Z', durationMs: 200 },
    { ...base, spanId: 'load', parentSpanId: 'root', name: 'cart.load', service: 'cart',
      startTimestamp: '2026-07-18T10:00:00.050Z', durationMs: 140 },
    { ...base, spanId: 'select', parentSpanId: 'load', name: 'SELECT items', service: 'cart', kind: 'client',
      startTimestamp: '2026-07-18T10:00:00.060Z', durationMs: 120, statusCode: 'error',
      attributes: '{"db.system.name":"postgresql"}' },
  ]
}

it('draws the stops of the request and names the slowest step', async () => {
  vi.mocked(getTrace).mockResolvedValue({ spans: journey(), hasMore: false })
  renderPanel()

  const map = await screen.findByRole('img', { name: 'Request path: gateway, cart, postgresql' })
  expect(map.querySelectorAll('[data-link]')).toHaveLength(2)
  expect(map.querySelector('[data-stop="postgresql"]')?.getAttribute('data-failed')).toBe('true')
  expect(map.querySelector('[data-stop="gateway"]')?.getAttribute('data-failed')).toBe('false')
  // 120 of 200 ms
  expect(screen.getByText(/took 120 ms itself, 60% of the trace/)).toBeDefined()
})

it('draws no map for a trace that never left one service', async () => {
  vi.mocked(getTrace).mockResolvedValue({ spans: [span()], hasMore: false })
  renderPanel()

  await screen.findByRole('button', { name: /GET \/cart/ })
  expect(screen.queryByRole('img', { name: /Request path/ })).toBeNull()
})

it('shows only what had happened by the point the slider is moved to', async () => {
  vi.mocked(getTrace).mockResolvedValue({ spans: journey(), hasMore: false })
  renderPanel()

  const slider = await screen.findByRole('slider', { name: 'Position in the trace' })
  fireEvent.change(slider, { target: { value: '55' } })

  const stop = (name: string) => document.querySelector(`[data-stop="${name}"]`)?.getAttribute('data-state')
  expect(stop('gateway')).toBe('visiting')
  expect(stop('cart')).toBe('visiting')
  expect(stop('postgresql')).toBe('ahead')
  expect(screen.getByText('55 ms / 200 ms')).toBeDefined()
})

it('plays the request to its end, then offers to play it again', async () => {
  let frame: FrameRequestCallback | null = null
  vi.stubGlobal('requestAnimationFrame', (callback: FrameRequestCallback) => { frame = callback; return 1 })
  vi.stubGlobal('cancelAnimationFrame', () => { frame = null })
  try {
    vi.mocked(getTrace).mockResolvedValue({ spans: journey(), hasMore: false })
    renderPanel()
    const tick = (now: number) => act(() => frame?.(now))

    fireEvent.click(await screen.findByRole('button', { name: 'Play the request' }))
    tick(1_000)
    tick(4_000) // half of the six seconds a replay takes
    expect(screen.getByText('100 ms / 200 ms')).toBeDefined()

    fireEvent.click(screen.getByRole('button', { name: 'Pause' }))
    expect(frame).toBeNull()
    expect(screen.getByText('100 ms / 200 ms')).toBeDefined()

    // picks up where it stopped
    fireEvent.click(screen.getByRole('button', { name: 'Play the request' }))
    tick(10_000)
    tick(14_000)
    expect(screen.getByText('200 ms / 200 ms')).toBeDefined()
    expect(screen.getByRole('button', { name: 'Play the request' })).toBeDefined()
  } finally {
    vi.unstubAllGlobals()
  }
})

it('starts over when another trace is opened', async () => {
  localStorage.setItem('logharbor-lang', 'en')
  vi.mocked(getTrace).mockResolvedValue({ spans: journey(), hasMore: false })
  vi.mocked(getTraceEvents).mockResolvedValue({ events: [], hasMore: false })
  const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  const panel = (traceId: string) => (
    <QueryClientProvider client={queryClient}>
      <LanguageProvider>
        <TracePanel traceId={traceId} onSelectEvent={() => {}} />
      </LanguageProvider>
    </QueryClientProvider>
  )
  // both answers cached, so the second trace replaces the first without a loading gap between
  const other = 'f'.repeat(32)
  queryClient.setQueryData(['trace-spans', other], { spans: journey(), hasMore: false })
  const { rerender } = render(panel(TRACE))
  fireEvent.change(await screen.findByRole('slider'), { target: { value: '55' } })
  fireEvent.click(screen.getByRole('button', { name: /cart\.load/ }))
  expect(screen.getByText('Kind')).toBeDefined()

  rerender(panel(other))

  expect(await screen.findByText('200 ms / 200 ms')).toBeDefined()
  expect(screen.queryByText('Kind')).toBeNull()
})

it('keeps the zoom when a span is opened', async () => {
  vi.mocked(getTrace).mockResolvedValue({ spans: journey(), hasMore: false })
  renderPanel()

  fireEvent.click(await screen.findByLabelText('Zoom in'))
  fireEvent.click(screen.getByRole('button', { name: /cart\.load/ }))

  expect(screen.getByTestId('span-timeline').style.width).toBe('160%')
})

it('says so when the attributes of a span were too large to send, and only then', async () => {
  vi.mocked(getTrace).mockResolvedValue({
    spans: [
      { ...span(), attributesOmitted: true },
      { ...span(), spanId: 'child', parentSpanId: 'root', name: 'SELECT', attributesOmitted: false },
    ],
    hasMore: false,
  })
  renderPanel()

  fireEvent.click(await screen.findByRole('button', { name: /GET \/cart/ }))
  expect(screen.getByText('Not shown: the attributes of this trace are too large.')).toBeDefined()

  fireEvent.click(screen.getByRole('button', { name: /SELECT/ }))
  expect(screen.queryByText('Attributes')).toBeNull()
})

it('says so when a trace is too large for the map, and still draws its bars', async () => {
  const [root] = journey()
  vi.mocked(getTrace).mockResolvedValue({
    spans: [root, ...Array.from({ length: 41 }, (_, index) => ({
      ...root, spanId: `s${index}`, parentSpanId: 'root', name: `op-${index}`, service: `svc-${index}`,
    }))],
    hasMore: false,
  })
  renderPanel()

  expect(await screen.findByText('This trace is too large for the map and the replay.')).toBeDefined()
  expect(screen.queryByRole('slider')).toBeNull()
  expect(screen.getByRole('button', { name: /op-40/ })).toBeDefined()
})

it('keeps a hostile step name from turning the figures beside it around', async () => {
  const [root, load] = journey()
  vi.mocked(getTrace).mockResolvedValue({ spans: [{ ...root, durationMs: 140 }, { ...load, startTimestamp: root.startTimestamp, name: 'cart\u202E.load' }], hasMore: false })
  renderPanel()

  const line = (await screen.findByText(/100% of the trace/)).closest('p')!
  expect(line.textContent).toBe('cart cart.load took 140 ms itself, 100% of the trace.')
  expect(line.querySelector('bdi')?.textContent).toBe('cart cart.load')
})

it('stops indenting a deep trace before the names leave their column', async () => {
  const [root] = journey()
  vi.mocked(getTrace).mockResolvedValue({
    spans: Array.from({ length: 60 }, (_, index) => ({
      ...root, spanId: `s${index}`, parentSpanId: index === 0 ? null : `s${index - 1}`, name: `op-${index}`,
    })),
    hasMore: false,
  })
  renderPanel()

  const label = (await screen.findByRole('button', { name: /op-59$/ })).parentElement!
  expect(parseInt(label.style.paddingLeft)).toBeLessThan(LABEL_W * 0.6)
  // one rail per level made a 5000-deep trace millions of elements
  expect(label.parentElement!.querySelectorAll('*').length).toBeLessThan(20)
  // the level is still told, now that the indent no longer does
  expect(label.textContent).toMatch(/^59/)
})

it('shows a trace built from hostile logs without their invisible characters', async () => {
  vi.mocked(getTraceEvents).mockResolvedValue({
    events: [
      makeEvent({ id: 1, spanId: 'b7ad6b7169203331', message: 'pay\u202Ement', service: 'che\u202Eckout' }),
      makeEvent({ id: 2, message: 'no\u202E span' }),
    ],
    hasMore: false,
  })
  renderPanel()

  expect(await screen.findByText('checkout')).toBeDefined()
  expect(screen.getByText('payment')).toBeDefined()
  expect(document.body.innerHTML).not.toContain('\u202E')
})

it('says the logs could not be loaded instead of looking like a trace without any', async () => {
  vi.mocked(getTrace).mockResolvedValue({ spans: [], hasMore: false })
  vi.mocked(getTraceEvents).mockRejectedValueOnce(new Error('database is locked'))
  vi.mocked(getTraceEvents).mockResolvedValue({
    events: [makeEvent({ id: 1, spanId: 'b7ad6b7169203331', messageTemplate: 'inferred-op' })],
    hasMore: false,
  })
  renderPanel()

  expect((await screen.findByRole('alert')).textContent).toContain(
    'The logs of this trace could not be loaded: database is locked',
  )

  fireEvent.click(screen.getByRole('button', { name: 'Try again' }))
  expect(await screen.findByText('inferred-op')).toBeDefined()
  expect(screen.queryByRole('alert')).toBeNull()
})

it('keeps the spans on screen when only the logs could not be loaded', async () => {
  vi.mocked(getTrace).mockResolvedValue({ spans: [span()], hasMore: false })
  vi.mocked(getTraceEvents).mockRejectedValue(new Error('database is locked'))
  renderPanel()

  expect(await screen.findByRole('button', { name: /GET \/cart/ })).toBeDefined()
  expect((await screen.findByRole('alert')).textContent).toContain('The logs of this trace could not be loaded')
})

it('says the spans could not be loaded when it falls back to the logs for that reason', async () => {
  vi.mocked(getTrace).mockRejectedValue(new Error('database is locked'))
  vi.mocked(getTraceEvents).mockResolvedValue({
    events: [makeEvent({ id: 1, spanId: 'b7ad6b7169203331', messageTemplate: 'inferred-op' })],
    hasMore: false,
  })
  renderPanel()

  expect(await screen.findByText('inferred-op')).toBeDefined()
  expect((await screen.findByRole('alert')).textContent).toContain(
    'The spans of this trace could not be loaded: database is locked',
  )
})

it('notes truncation on a trace with real spans too', async () => {
  vi.mocked(getTrace).mockResolvedValue({ spans: [span()], hasMore: false })
  vi.mocked(getTraceEvents).mockResolvedValue({ events: [makeEvent({ id: 1, spanId: 'root' })], hasMore: true })
  renderPanel()

  expect(await screen.findByRole('button', { name: /GET \/cart/ })).toBeDefined()
  expect(
    await screen.findByText('Showing the newest 1000 events of this trace; older failures are not counted.'),
  ).toBeDefined()
  // that note is about logs without span ids, which a real waterfall does not depend on
  expect(screen.queryByText(/carries no span ids/)).toBeNull()
})

it.each([true, false])('notes that later spans are missing only when they are (%s)', async (hasMore) => {
  vi.mocked(getTrace).mockResolvedValue({ spans: [span()], hasMore })
  vi.mocked(getTraceEvents).mockResolvedValue({ events: [], hasMore: false })
  renderPanel()

  expect(await screen.findByRole('button', { name: /GET \/cart/ })).toBeDefined()
  const note = screen.queryByText('Showing the first 5000 spans of this trace; later ones are not counted.')
  expect(note !== null).toBe(hasMore)
})

/** A declined checkout: the provider is down, the retry is refused, and the refusal travels up. */
function declined() {
  const base = { traceId: TRACE, kind: 'server', statusCode: 'error', attributes: null, startTimestamp: '2026-07-18T10:00:00.000Z' }
  return [
    { ...base, spanId: 'root', parentSpanId: null, name: 'POST /checkout', service: 'gateway', durationMs: 268, statusMessage: 'payment declined' },
    { ...base, spanId: 'charge', parentSpanId: 'root', name: 'payments.charge', service: 'payments', durationMs: 200, statusMessage: 'payment declined' },
    { ...base, spanId: 'first', parentSpanId: 'charge', name: 'POST /v1/charges', service: 'payments', kind: 'client', durationMs: 50, statusMessage: '503 Service Unavailable' },
    { ...base, spanId: 'again', parentSpanId: 'charge', name: 'POST /v1/charges', service: 'payments', kind: 'client', durationMs: 40,
      startTimestamp: '2026-07-18T10:00:00.100Z', statusMessage: '402 card_declined' },
  ]
}

const causeLine = async () => (await screen.findByText('Cause:')).closest('p')!

it('names the step a failed request failed in, and opens it', async () => {
  vi.mocked(getTrace).mockResolvedValue({ spans: declined(), hasMore: false })
  vi.mocked(getTraceEvents).mockResolvedValue({ events: [], hasMore: false })
  renderPanel()

  const line = await causeLine()
  // the last attempt decided the outcome, not the one that was retried
  expect(line.textContent).toBe('Cause: payments POST /v1/charges: 402 card_declined')

  fireEvent.click(screen.getByRole('button', { name: 'Open step' }))
  expect(screen.getByText('error — 402 card_declined')).toBeDefined()
})

it('names no cause when the request recovered from a failed step', async () => {
  const spans = declined().map((step) => (step.spanId === 'first' ? step : { ...step, statusCode: 'unset', statusMessage: null }))
  vi.mocked(getTrace).mockResolvedValue({ spans, hasMore: false })
  vi.mocked(getTraceEvents).mockResolvedValue({ events: [], hasMore: false })
  renderPanel()

  expect(await screen.findByRole('button', { name: /payments\.charge/ })).toBeDefined()
  expect(screen.queryByText('Cause:')).toBeNull()
})

it('takes the cause from the error log of the step when its span carries no message', async () => {
  vi.mocked(getTrace).mockResolvedValue({ spans: [{ ...span(), statusMessage: null }], hasMore: false })
  vi.mocked(getTraceEvents).mockResolvedValue({
    events: [
      // newest first, as the server sends them; the last error is the one that ended the step
      makeEvent({ id: 3, spanId: 'root', level: 'Error', message: 'connection refused' }),
      makeEvent({ id: 2, spanId: 'root', level: 'Error', message: 'first attempt timed out' }),
      makeEvent({ id: 1, spanId: 'root', message: 'started' }),
    ],
    hasMore: false,
  })
  renderPanel()

  await waitFor(async () => expect((await causeLine()).textContent).toBe('Cause: checkout GET /cart: connection refused'))
})

it('says so when the failed step sent no message at all', async () => {
  vi.mocked(getTrace).mockResolvedValue({ spans: [{ ...span(), statusMessage: null }], hasMore: false })
  vi.mocked(getTraceEvents).mockResolvedValue({ events: [], hasMore: false })
  renderPanel()

  expect((await causeLine()).textContent).toBe('Cause: checkout GET /cart: the application sent no error message')
})

it('keeps a hostile cause on one capped line without its invisible characters', async () => {
  vi.mocked(getTrace).mockResolvedValue({
    spans: [{ ...span(), name: 'GET\u202E /cart', statusMessage: `bo\u202Eom\n${'x'.repeat(5000)}` }], hasMore: false,
  })
  vi.mocked(getTraceEvents).mockResolvedValue({ events: [], hasMore: false })
  renderPanel()

  const text = (await causeLine()).textContent!
  expect(text).toContain('checkout GET /cart: boom')
  expect(text).not.toMatch(/[\u202E\n]/)
  expect(text.length).toBeLessThan(400)
})

it('finds the cause in a trace whose parents run in a circle', async () => {
  const [root, charge] = declined()
  vi.mocked(getTrace).mockResolvedValue({
    spans: [{ ...root, parentSpanId: 'charge' }, { ...charge, statusMessage: 'looped' }], hasMore: false,
  })
  vi.mocked(getTraceEvents).mockResolvedValue({ events: [], hasMore: false })
  renderPanel()

  expect((await causeLine()).textContent).toMatch(/^Cause: /)
})

it('does not claim the message is missing while the logs could not be read', async () => {
  vi.mocked(getTrace).mockResolvedValue({ spans: [{ ...span(), statusMessage: null }], hasMore: false })
  vi.mocked(getTraceEvents).mockRejectedValue(new Error('database is locked'))
  renderPanel()

  await screen.findByRole('alert')
  expect((await causeLine()).textContent).toBe('Cause: checkout GET /cart')
})

it('keeps the words of a cause apart where its message broke the line', async () => {
  vi.mocked(getTrace).mockResolvedValue({
    spans: [{ ...span(), statusMessage: 'connection refused\r\nretry later' }], hasMore: false,
  })
  vi.mocked(getTraceEvents).mockResolvedValue({ events: [], hasMore: false })
  renderPanel()

  expect((await causeLine()).textContent).toBe('Cause: checkout GET /cart: connection refused retry later')
})

it('brings the opened step into view, again when it is asked for again', async () => {
  // jsdom has no layout and leaves this method out
  const scrolled = vi.fn()
  Element.prototype.scrollIntoView = scrolled
  try {
    vi.mocked(getTrace).mockResolvedValue({ spans: declined(), hasMore: false })
    vi.mocked(getTraceEvents).mockResolvedValue({ events: [], hasMore: false })
    renderPanel()

    const open = await screen.findByRole('button', { name: 'Open step' })
    fireEvent.click(open)
    expect(scrolled).toHaveBeenCalledTimes(1)
    fireEvent.click(open)
    expect(scrolled).toHaveBeenCalledTimes(2)
  } finally {
    Reflect.deleteProperty(Element.prototype, 'scrollIntoView')
  }
})
