// @vitest-environment jsdom
import { afterEach, expect, it, vi } from 'vitest'
import { cleanup, render, screen, waitFor } from '@testing-library/react'
import { MemoryRouter } from 'react-router-dom'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { LanguageProvider } from '../i18n'
import { TimeRangeProvider } from '../hooks/TimeRangeProvider'
import type { Event } from '../types'
import { ErrorsPage } from './ErrorsPage'

const LATEST: Event = {
  id: 2,
  timestamp: '2026-07-25T09:30:00.000Z',
  level: 'Error',
  message: 'Order 42 failed',
  messageTemplate: 'Order {OrderId} failed',
  properties: null,
  exception: 'System.NullReferenceException: object was null\n   at OrderService.Ship()',
  ingestedAt: '2026-07-25T09:30:01.000Z',
  traceId: 'abc123def456',
  spanId: null,
}

const SIBLING: Event = {
  id: 1,
  timestamp: '2026-07-25T09:29:58.000Z',
  level: 'Information',
  message: 'Order 42 received',
  messageTemplate: null,
  properties: null,
  exception: null,
  ingestedAt: '2026-07-25T09:29:59.000Z',
  traceId: 'abc123def456',
  spanId: null,
}

vi.mock('../api/events', () => ({
  getEvents: vi.fn(async () => ({ events: [LATEST], hasMore: false, archivedDays: [] })),
}))
vi.mock('../api/traces', () => ({
  getTraceEvents: vi.fn(async () => ({
    // newest first, like the real API
    events: [LATEST, SIBLING].map(({ id, timestamp, level, message, messageTemplate, spanId }) => ({
      id, timestamp, level, message, messageTemplate, service: null, spanId,
    })),
    hasMore: false,
  })),
}))

const NULL_REFERENCE = {
  type: 'System.NullReferenceException',
  count: 88,
  firstSeen: '2026-07-25T08:00:00.000Z',
  lastSeen: '2026-07-25T09:30:00.000Z',
  location: 'src/Services/OrderService.cs:42',
}

const TIMEOUT = {
  type: 'System.TimeoutException',
  count: 64,
  firstSeen: '2026-07-25T07:00:00.000Z',
  lastSeen: '2026-07-25T09:00:00.000Z',
  location: null,
}

const KNOWN_ERROR = {
  template: 'Order {OrderId} failed', level: 'Error', count: 12,
  firstSeen: '2026-07-25T08:00:00.000Z', lastSeen: '2026-07-25T09:30:00.000Z',
}
const NEW_ERROR = { ...KNOWN_ERROR, template: 'Payment {PaymentId} refused', count: 5 }

vi.mock('../api/stats', () => ({
  getTopErrors: vi.fn(async ({ from }: { from: string }) => ({
    errors: from.startsWith('2000-') ? [KNOWN_ERROR] : [KNOWN_ERROR, NEW_ERROR],
  })),
  // the baseline call asks for everything before the window; this server had only ever seen
  // the null reference before it, so the timeout is the one that is new
  getTopExceptions: vi.fn(async ({ from }: { from: string }) => ({
    exceptions: from.startsWith('2000-') ? [NULL_REFERENCE] : [NULL_REFERENCE, TIMEOUT],
  })),
  getHistogram: vi.fn(async () => ({ buckets: [] })),
}))

afterEach(() => {
  cleanup()
  localStorage.clear()
})

function renderPage() {
  localStorage.setItem('logharbor-lang', 'en')
  const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  render(
    <QueryClientProvider client={queryClient}>
      <LanguageProvider>
        <TimeRangeProvider>
        <MemoryRouter>
          <ErrorsPage />
        </MemoryRouter>
      </TimeRangeProvider>
      </LanguageProvider>
    </QueryClientProvider>,
  )
}

it('lists exception groups under a narrative headline', async () => {
  renderPage()
  expect(await screen.findByText('System.NullReferenceException')).toBeDefined()
  // headline totals the groups: 88 + 64
  expect(screen.getByText('152 exceptions in this range.')).toBeDefined()
  // source location from the latest occurrence, Nightwatch-style
  expect(screen.getByText('src/Services/OrderService.cs:42')).toBeDefined()
})

// what this page gets asked every morning is which of these is new, and the answer is in the
// data already stored: a type with no occurrence before the window
it('marks the exception types this range saw for the first time', async () => {
  renderPage()
  await screen.findByText('System.TimeoutException')

  const rows = screen.getAllByRole('row').slice(1).map((row) => row.textContent ?? '')
  expect(rows.find((row) => row.includes('System.TimeoutException'))).toContain('new')
  expect(rows.find((row) => row.includes('System.NullReferenceException'))).not.toContain('new')
})

// the page answers "what is failing" once: messages first, then the exceptions behind them
it('lists the top errors above the exceptions, and marks the new ones', async () => {
  renderPage()
  await screen.findByText('System.TimeoutException')
  await screen.findByText('Payment {PaymentId} refused')

  expect(screen.getAllByRole('heading').map((heading) => heading.textContent)).toEqual(['Errors', 'Top errors2', 'Exceptions2'])
  const rows = screen.getAllByRole('row').map((row) => row.textContent ?? '')
  expect(rows.find((row) => row.includes('Payment {PaymentId} refused'))).toContain('new')
  expect(rows.find((row) => row.includes('Order {OrderId} failed'))).not.toContain('new')
})

it('expands a row into the latest occurrence with its same-trace events', async () => {
  renderPage()
  ;(await screen.findByText('System.NullReferenceException')).click()

  expect(await screen.findByText('Latest occurrence')).toBeDefined()
  expect(screen.getByText(/object was null/)).toBeDefined()
  // the sibling event of the same trace, oldest first
  expect(await screen.findByText('Order 42 received')).toBeDefined()

  const trace = screen.getByText('View full trace ↗')
  const href = trace.getAttribute('href') ?? ''
  // URLSearchParams encodes spaces as '+'
  expect(decodeURIComponent(href.replaceAll('+', ' '))).toContain("@TraceId = 'abc123def456'")
})

it('collapses the context panel when the row is clicked again', async () => {
  renderPage()
  ;(await screen.findByText('System.NullReferenceException')).click()
  await screen.findByText('Latest occurrence')

  screen.getByText('System.NullReferenceException').click()
  await waitFor(() => {
    expect(screen.queryByText('Latest occurrence')).toBeNull()
  })
})

// opens live on the rolling last hour — pausing is the deliberate act, not starting the stream
it('starts live, and keeps the range picker alongside in both states', async () => {
  renderPage()
  const toggle = await screen.findByRole('button', { name: /Live/ })
  expect(toggle.getAttribute('aria-pressed')).toBe('true')
  // the pair is one control group: the picker never appears or vanishes under the cursor
  expect(screen.getByTitle('Time range')).toBeDefined()

  toggle.click()
  await waitFor(() => expect(toggle.getAttribute('aria-pressed')).toBe('false'))
  expect(screen.getByTitle('Time range')).toBeDefined()
})
