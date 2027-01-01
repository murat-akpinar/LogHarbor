// @vitest-environment jsdom
import { afterEach, expect, it, vi } from 'vitest'
import { cleanup, render, screen } from '@testing-library/react'
import { MemoryRouter } from 'react-router-dom'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { LanguageProvider } from '../i18n'
import { TimeRangeProvider } from '../hooks/TimeRangeProvider'
import { getServices, getServiceStatus } from '../api/stats'
import { ServicesPage } from './ServicesPage'

vi.mock('../api/stats', () => ({
  // 2880 events over the default 24h range = 2.0/min; 288 errors = 10.0%
  getServices: vi.fn(async () => ({
    services: [
      { service: 'checkout-api', total: 2880, errorCount: 288, p95ElapsedMs: 120 },
      { service: 'worker', total: 144, errorCount: 0, p95ElapsedMs: null },
    ],
  })),
  getHistogram: vi.fn(async () => ({ buckets: [] })),
  getServiceStatus: vi.fn(async () => ({ services: [] })),
  getTraffic: vi.fn(async () => ({
    from: '2026-07-24T00:00:00.0000000Z', to: '2026-07-25T00:00:00.0000000Z', truncated: false,
    projects: [], applications: [], requests: { total: 0, failed: 0, p95Ms: null }, buckets: [],
    stops: [], links: [], mapTooLarge: false, recent: [],
  })),
}))

afterEach(() => {
  cleanup()
  localStorage.clear()
  // resetAllMocks, not clearAllMocks: clear wipes recorded calls but leaves an
  // implementation an earlier test installed, which then answers every test after it
  // (found 2026-08-01 by running the suite with --sequence.shuffle)
  vi.resetAllMocks()
})

// 2880 events across this window is 2.0 per minute, which is what the table should print
const DAY_RANGE = {
  from: '2026-07-24T00:00:00.000Z',
  to: '2026-07-25T00:00:00.000Z',
}

function renderPage() {
  localStorage.setItem('logharbor-lang', 'en')
  const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  render(
    <QueryClientProvider client={queryClient}>
      <LanguageProvider>
        {/* an explicit 24 h window: the rate assertions below are events-per-minute, and
            tying them to whatever the default happens to be makes them break for no reason */}
        <TimeRangeProvider initialRange={DAY_RANGE}>
        <MemoryRouter>
          <ServicesPage />
        </MemoryRouter>
      </TimeRangeProvider>
      </LanguageProvider>
    </QueryClientProvider>,
  )
}

it('lists services with rate, error percentage and p95', async () => {
  renderPage()

  expect(await screen.findByText('checkout-api')).toBeDefined()
  expect(screen.getByText('2.0')).toBeDefined()
  expect(screen.getByText('10.0%')).toBeDefined()
  expect(screen.getByText('120 ms')).toBeDefined()

  // no Elapsed -> an em dash, not a bogus zero
  expect(screen.getByText('worker')).toBeDefined()
  expect(screen.getByText('0.0%')).toBeDefined()
  expect(screen.getByText('—')).toBeDefined()
})

it('shows the empty state when nothing carries a service identity', async () => {
  vi.mocked(getServices).mockResolvedValue({ services: [] })
  renderPage()

  expect(await screen.findByText(/no events with a service identity/i)).toBeDefined()
})

// without a probe the board is left out, so a board that could not be read must not look like that
it('says so when the status of the services could not be read', async () => {
  vi.mocked(getServiceStatus).mockRejectedValue(new Error('status is out of reach'))
  renderPage()

  expect(await screen.findByText('status is out of reach')).toBeDefined()
})
