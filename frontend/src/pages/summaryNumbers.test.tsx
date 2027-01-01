// @vitest-environment jsdom
// One file for every summary, because the promise is the same everywhere: one measurement reads
// the same on every page, and in the reader's language.
import type { ReactElement } from 'react'
import { afterEach, expect, it, vi } from 'vitest'
import { cleanup, render, waitFor } from '@testing-library/react'
import { MemoryRouter } from 'react-router-dom'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { LanguageProvider } from '../i18n'
import { TimeRangeProvider } from '../hooks/TimeRangeProvider'
import { TraceFrame } from '../components/TraceFrame'
import { FindingsBand } from '../components/dashboard/FindingsBand'
import { RoutesPanel } from '../components/dashboard/RoutesPanel'
import { ServicesPanel } from '../components/dashboard/ServicesPanel'
import { SlowOpsPanel } from '../components/dashboard/SlowOpsPanel'
import { RequestsTab } from '../components/requests/RequestsTab'
import { Delta } from '../components/ui/Delta'
import type { Finding, OperationOverview, ServiceOverview, SlowOperation } from '../types'
import { ServicesPage } from './ServicesPage'
import { UsersPage } from './UsersPage'

const WINDOW = { from: '2026-07-25T08:00:00Z', to: '2026-07-25T10:00:00Z' }

// 4100 ms, 3 failures in 200 = 1.5 %, and 4100 / 1640 = 2.5 times
const ROUTE: OperationOverview = {
  template: 'GET /orders', method: 'GET', route: '/orders', folded: false,
  total: 200, errorCount: 3, p95ElapsedMs: 4100, trend: [1],
}
const SERVICE: ServiceOverview = { service: 'checkout', total: 200, errorCount: 3, p95ElapsedMs: 4100 }
const SLOW: SlowOperation = { template: 'slow', baselineP95: 1640, currentP95: 4100, count: 8 }
const SLOW_RESULT = {
  operations: [SLOW], timedOperationCount: 1, comparableOperationCount: 1, baselineFrom: WINDOW.from,
}
const FINDING: Finding = {
  kind: 'slower_than_usual', subject: 'slow', filter: "@MessageTemplate = 'slow'", now: 4100, baseline: 1640, count: 8,
}

vi.mock('../api/stats', () => ({
  getSlowOperations: async () => SLOW_RESULT,
  getOperations: async () => ({ operations: [ROUTE] }),
  getServices: async () => ({ services: [SERVICE] }),
  getServiceStatus: async () => ({ staleMinutes: 5, asOf: WINDOW.to, services: [] }),
  getUserActivity: async () => ({
    users: [{ value: 'alice', total: 200, errorCount: 3, lastSeen: WINDOW.to, trend: [1] }],
  }),
  getPropertyValues: async () => ({ values: [] }),
  getHistogram: async () => ({ buckets: [] }),
}))

afterEach(() => {
  cleanup()
  localStorage.clear()
})

const SUMMARIES: { name: string; element: ReactElement; shown: string[] }[] = [
  { name: 'Requests', element: <RequestsTab />, shown: ['4,1 s', '%1,5', '2,5×', '1,6 s'] },
  { name: 'Services', element: <ServicesPage />, shown: ['4,1 s', '%1,5'] },
  { name: 'Users', element: <UsersPage />, shown: ['%1,5'] },
  { name: 'the routes panel', element: <RoutesPanel operations={[ROUTE]} {...WINDOW} />, shown: ['4,1 s'] },
  { name: 'the services panel', element: <ServicesPanel services={[SERVICE]} {...WINDOW} />, shown: ['%1,5'] },
  { name: 'the slow operations panel', element: <SlowOpsPanel result={SLOW_RESULT} {...WINDOW} />, shown: ['2,5×'] },
  { name: 'the findings band', element: <FindingsBand findings={[FINDING]} {...WINDOW} />, shown: ['p95 4,1 s, normalde 1,6 s'] },
  {
    name: 'the head of a trace',
    element: <TraceFrame traceId="t" totalMs={4100} spanCount={1} failures={0}>{null}</TraceFrame>,
    shown: ['4,1 s'],
  },
  { name: 'the change against the last window', element: <Delta value={1.5} />, shown: ['%1,5'] },
]

it.each(SUMMARIES)('$name writes a number the way every other page does', async ({ element, shown }) => {
  localStorage.setItem('logharbor-lang', 'tr')
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  render(
    <QueryClientProvider client={client}>
      <LanguageProvider>
        <TimeRangeProvider>
          <MemoryRouter>{element}</MemoryRouter>
        </TimeRangeProvider>
      </LanguageProvider>
    </QueryClientProvider>,
  )

  await waitFor(() => {
    for (const text of shown) expect(document.body.textContent).toContain(text)
  })
})
