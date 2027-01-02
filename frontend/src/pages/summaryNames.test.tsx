// @vitest-environment jsdom
// One file for every summary, because the promise is the same everywhere: a name a sender chose
// is shown without the characters that turn or hide text, and is still filtered by exactly as sent.
import type { ReactElement } from 'react'
import { afterEach, expect, it, vi } from 'vitest'
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { MemoryRouter, Route, Routes, useLocation } from 'react-router-dom'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { LanguageProvider } from '../i18n'
import { TimeRangeProvider } from '../hooks/TimeRangeProvider'
import { useIsAdmin } from '../hooks/useAuth'
import { getEvents } from '../api/events'
import { getHistogram } from '../api/stats'
import { AlertForm } from '../components/AlertForm'
import { QueriesTab } from '../components/queries/QueriesTab'
import { RequestsTab } from '../components/requests/RequestsTab'
import { SignalsTab } from '../components/SignalsTab'
import { SignalToggles } from '../components/SignalToggles'
import { AlarmDeck } from '../components/dashboard/AlarmDeck'
import { ExceptionsPanel } from '../components/dashboard/ExceptionsPanel'
import { FindingsBand } from '../components/dashboard/FindingsBand'
import { RoutesPanel } from '../components/dashboard/RoutesPanel'
import { ServicesPanel } from '../components/dashboard/ServicesPanel'
import { SlowOpsPanel } from '../components/dashboard/SlowOpsPanel'
import { TopErrorsPanel } from '../components/dashboard/TopErrorsPanel'
import { UsersPanel } from '../components/dashboard/UsersPanel'
import type {
  AlertRule, Finding, OperationOverview, QueryOverview, ServiceOverview, ServiceStatusRow, Signal, SlowOperation,
  TopError, TopException, UserActivity,
} from '../types'
import { AlertsPage } from './AlertsPage'
import { ErrorsPage } from './ErrorsPage'
import { ServicesPage } from './ServicesPage'
import { UsersPage } from './UsersPage'

const SEEN = { firstSeen: '2026-07-25T08:00:00.000Z', lastSeen: '2026-07-25T09:30:00.000Z' }
const WINDOW = { from: '2026-07-25T08:00:00Z', to: '2026-07-25T10:00:00Z' }

const ERROR: TopError = { template: 'tem\u202Eplate\u0007', level: 'Error', count: 3, ...SEEN }
const EXCEPTION: TopException = { type: 'Bo\u202Eom\u0007', count: 3, ...SEEN, location: 'Or\u202Eder.cs:42' }
const SLOW: SlowOperation = { template: 'slo\u202Ew\u0007', baselineP95: 70, currentP95: 606, count: 8 }
const SLOW_RESULT = {
  operations: [SLOW], timedOperationCount: 1, comparableOperationCount: 1, baselineFrom: WINDOW.from,
}
const ROUTE: OperationOverview = {
  template: 'GET /or\u202Eders\u0007', method: 'GE\u202ET', route: '/or\u202Eders\u0007', folded: false,
  total: 9, errorCount: 0, p95ElapsedMs: 12, trend: [1],
}
const JOB: OperationOverview = {
  template: 'jo\u202Eb\u0007', method: null, route: null, folded: false,
  total: 8, errorCount: 0, p95ElapsedMs: 12, trend: [1],
}
const SERVICE: ServiceOverview = { service: 'che\u202Eckout\u0007', total: 9, errorCount: 0, p95ElapsedMs: 12 }
const PROBED: ServiceStatusRow = {
  host: 'ho\u202Est', kind: 'sys\u202Etemd', service: 'ngi\u202Enx\u0007', status: 'up', state: 'act\u202Eive',
  health: null, lastSeen: SEEN.lastSeen, secondsSinceLastSeen: 5,
}
const USER: UserActivity = { value: 'al\u202Eice\u0007', total: 9, errorCount: 0, lastSeen: SEEN.lastSeen, trend: [1] }
const QUERY: QueryOverview = {
  value: 'SEL\u202EECT 1\nFROM t\u0007', connection: 'ma\u202Ein', calls: 3, errorCount: 0,
  totalMs: 3, avgMs: 1, p95Ms: 1, lastSeen: SEEN.lastSeen,
}
const FINDING: Finding = {
  kind: 'went_quiet', subject: 'bil\u202Eling\u0007', filter: "Service = 'bil\u202Eling\u0007'", now: 0, baseline: 40, count: 0,
}
const ALERT: AlertRule = {
  id: 1, title: 'ru\u202Ele', signalId: null, filter: "Service = 'bil\u202Eling\u0007'", thresholdCount: 1,
  windowMinutes: 5, webhookUrl: 'https://example.com/hook', isEnabled: true, createdAt: SEEN.firstSeen,
  lastTriggeredAt: SEEN.lastSeen, lastError: 'web\u202Ehook failed', payloadFormat: 'generic', condition: 'at-least',
  acknowledgedUntil: null, acknowledgedBy: null,
}
const SIGNAL: Signal = {
  id: 3, title: 'bil\u202Eling errors\u0007', filter: "Service = 'led\u202Eger\u0007'", createdAt: SEEN.firstSeen,
}
const SIGNAL_ALERT: AlertRule = {
  ...ALERT, id: 2, title: 'second', signalId: SIGNAL.id, filter: null, webhookUrl: 'https://example.com/se\u202Econd',
  acknowledgedUntil: '2999-01-01T00:00:00.000Z', acknowledgedBy: 'ad\u202Emin',
}
let signals = [SIGNAL]
let alerts = [ALERT, SIGNAL_ALERT]
// what every summary answers with instead of its own name, for the tests about very long ones
let sentName: string | null = null
const probed = (): ServiceStatusRow =>
  sentName === null ? PROBED : { ...PROBED, host: sentName, kind: sentName, service: sentName, state: sentName }

const save = vi.hoisted(() => ({ signal: vi.fn(async () => {}), alert: vi.fn(async () => {}) }))

vi.mock('../api/stats', () => ({
  getTopErrors: async () => ({ errors: [{ ...ERROR, template: sentName ?? ERROR.template }] }),
  getTopExceptions: async () => ({
    exceptions: [{ ...EXCEPTION, type: sentName ?? EXCEPTION.type, location: sentName ?? EXCEPTION.location }],
  }),
  getSlowOperations: async () => ({ ...SLOW_RESULT, operations: [{ ...SLOW, template: sentName ?? SLOW.template }] }),
  getOperations: async () => ({
    operations: [{ ...ROUTE, method: sentName ?? ROUTE.method, route: sentName ?? ROUTE.route }, { ...JOB, template: sentName ?? JOB.template }],
  }),
  getServices: async () => ({ services: [{ ...SERVICE, service: sentName ?? SERVICE.service }] }),
  getServiceStatus: async () => ({ staleMinutes: 5, asOf: WINDOW.to, services: [probed()] }),
  getUserActivity: async () => ({ users: [{ ...USER, value: sentName ?? USER.value }] }),
  getQueries: async () => ({ queries: [QUERY] }),
  getPropertyValues: async () => ({ values: [] }),
  getHistogram: vi.fn(async () => ({ buckets: [] })),
}))
vi.mock('../api/events', () => ({
  getEvents: vi.fn(async () => ({ events: [], hasMore: false, archivedDays: [] })),
  validateFilter: async () => ({ valid: true }),
}))
vi.mock('../hooks/useSignals', () => {
  const idle = () => ({ mutate: vi.fn(), isPending: false, error: null })
  return {
    useSignals: () => ({ data: signals }),
    useCreateSignal: idle,
    useDeleteSignal: idle,
    useUpdateSignal: () => ({ mutateAsync: save.signal }),
  }
})
vi.mock('../hooks/useAlerts', () => {
  const idle = () => ({ mutate: vi.fn(), isPending: false, error: null })
  return {
    useAlerts: () => ({ data: alerts }),
    useAcknowledgeAlert: idle,
    useCreateAlert: idle,
    useDeleteAlert: idle,
    useUpdateAlert: () => ({ mutateAsync: save.alert }),
  }
})
// a save reads the list again
vi.mock('../api/signals', () => ({ getSignals: vi.fn(async () => [SIGNAL]) }))
vi.mock('../api/alerts', () => ({ getAlerts: vi.fn(async () => [ALERT]) }))

vi.mock('../hooks/useAuth', () => ({ useIsAdmin: vi.fn(() => false) }))

afterEach(() => {
  cleanup()
  localStorage.clear()
  vi.clearAllMocks()
  vi.mocked(useIsAdmin).mockReturnValue(false)
  signals = [SIGNAL]
  alerts = [ALERT, SIGNAL_ALERT]
  sentName = null
})

function EventsProbe() {
  return <div data-testid="events-query">{useLocation().search}</div>
}

function show(element: ReactElement) {
  localStorage.setItem('logharbor-lang', 'en')
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  render(
    <QueryClientProvider client={client}>
      <LanguageProvider>
        <TimeRangeProvider>
          <MemoryRouter initialEntries={['/']}>
            <Routes>
              <Route path="/" element={element} />
              <Route path="/events" element={<EventsProbe />} />
            </Routes>
          </MemoryRouter>
        </TimeRangeProvider>
      </LanguageProvider>
    </QueryClientProvider>,
  )
}

// jsdom keeps both characters in innerHTML, attributes included, so a tooltip counts as shown
const shown = () => document.body.innerHTML

const SUMMARIES: { name: string; element: ReactElement; clean: string[] }[] = [
  {
    name: 'Alerts',
    element: <AlertsPage />,
    clean: ['rule', "Service = 'billing'", 'webhook failed', 'billing errors', 'https://example.com/second', 'by admin'],
  },
  { name: 'Signals', element: <SignalsTab />, clean: ['billing errors', "Service = 'ledger'"] },
  { name: 'the signal toggles', element: <SignalToggles activeSignalIds={new Set()} onToggle={() => {}} />, clean: ['billing errors'] },
  { name: 'the alert form', element: <AlertForm submitLabel="Save" onSubmit={async () => {}} />, clean: ['billing errors'] },
  { name: 'Errors', element: <ErrorsPage />, clean: ['template', 'Boom', 'Order.cs:42'] },
  { name: 'Queries', element: <QueriesTab />, clean: ['SELECT 1\nFROM t', 'main'] },
  { name: 'Requests', element: <RequestsTab />, clean: ['slow', 'GET', '/orders', 'job'] },
  { name: 'Services', element: <ServicesPage />, clean: ['checkout', 'host', 'nginx', 'systemd · active'] },
  { name: 'Users', element: <UsersPage />, clean: ['alice'] },
  { name: 'the alarm deck', element: <AlarmDeck firing={[ALERT]} {...WINDOW} />, clean: ['rule', "Service = 'billing'", 'webhook failed'] },
  { name: 'the exceptions panel', element: <ExceptionsPanel exceptions={[EXCEPTION]} />, clean: ['Boom'] },
  { name: 'the findings band', element: <FindingsBand findings={[FINDING]} {...WINDOW} />, clean: ['billing has sent nothing'] },
  { name: 'the routes panel', element: <RoutesPanel operations={[ROUTE, JOB]} {...WINDOW} />, clean: ['GET', '/orders', 'job'] },
  { name: 'the services panel', element: <ServicesPanel services={[SERVICE]} {...WINDOW} />, clean: ['checkout'] },
  { name: 'the slow operations panel', element: <SlowOpsPanel result={SLOW_RESULT} {...WINDOW} />, clean: ['slow'] },
  { name: 'the top errors panel', element: <TopErrorsPanel errors={[ERROR]} {...WINDOW} />, clean: ['template'] },
  { name: 'the users panel', element: <UsersPanel users={[USER]} {...WINDOW} />, clean: ['alice'] },
]

it.each(SUMMARIES)('$name shows names without control and direction characters', async ({ element, clean }) => {
  show(element)

  await waitFor(() => {
    for (const text of clean) expect(document.body.textContent).toContain(text)
  })
  expect(shown()).not.toContain('\u202E')
  expect(shown()).not.toContain('\u0007')
})

const LINKS: { name: string; element: ReactElement; row: string; exact: string }[] = [
  { name: 'Errors', element: <ErrorsPage />, row: 'template', exact: "@Level = 'Error' and @MessageTemplate = 'tem\u202Eplate\u0007'" },
  { name: 'slower than usual', element: <RequestsTab />, row: 'slow', exact: "@MessageTemplate = 'slo\u202Ew\u0007'" },
  { name: 'Requests', element: <RequestsTab />, row: '/orders', exact: "Path = '/or\u202Eders\u0007' and Method = 'GE\u202ET'" },
  { name: 'Services', element: <ServicesPage />, row: 'checkout', exact: "(service.name = 'che\u202Eckout\u0007' or Service = 'che\u202Eckout\u0007')" },
  { name: 'the status board', element: <ServicesPage />, row: 'nginx', exact: "Source = 'service-probe' and host = 'ho\u202Est' and service = 'ngi\u202Enx\u0007'" },
  { name: 'Users', element: <UsersPage />, row: 'alice', exact: "UserId = 'al\u202Eice\u0007'" },
  { name: 'the findings band', element: <FindingsBand findings={[FINDING]} {...WINDOW} />, row: 'billing', exact: FINDING.filter },
  { name: 'the routes panel', element: <RoutesPanel operations={[ROUTE]} {...WINDOW} />, row: '/orders', exact: "Path = '/or\u202Eders\u0007' and Method = 'GE\u202ET'" },
  { name: 'the services panel', element: <ServicesPanel services={[SERVICE]} {...WINDOW} />, row: 'checkout', exact: "(service.name = 'che\u202Eckout\u0007' or Service = 'che\u202Eckout\u0007')" },
  { name: 'the slow operations panel', element: <SlowOpsPanel result={SLOW_RESULT} {...WINDOW} />, row: 'slow', exact: "@MessageTemplate = 'slo\u202Ew\u0007'" },
  { name: 'the top errors panel', element: <TopErrorsPanel errors={[ERROR]} {...WINDOW} />, row: 'template', exact: "@Level = 'Error' and @MessageTemplate = 'tem\u202Eplate\u0007'" },
  { name: 'the users panel', element: <UsersPanel users={[USER]} {...WINDOW} />, row: 'alice', exact: "UserId = 'al\u202Eice\u0007'" },
]

it.each(LINKS)('$name opens the events of a name exactly as it was sent', async ({ element, row, exact }) => {
  show(element)

  fireEvent.click(await screen.findByText((text, node) => node?.children.length === 0 && text.startsWith(row)))

  const search = (await screen.findByTestId('events-query')).textContent!
  expect(new URLSearchParams(search).get('filter')).toBe(exact)
})

it('asks for the trend of an exception and the events of a query by their exact text', async () => {
  show(<><ErrorsPage /><QueriesTab /></>)

  await waitFor(() => {
    expect(vi.mocked(getHistogram).mock.calls.map(([params]) => params.filter)).toContainEqual(expect.stringContaining("@Exception like 'Bo\u202Eom\u0007:%'"))
    expect(vi.mocked(getEvents).mock.calls.map(([params]) => params.filter)).toContain("commandText = 'SEL\u202EECT 1\nFROM t\u0007'")
  })
})

it.each([
  { name: 'signal', element: <SignalsTab />, saved: save.signal, item: SIGNAL },
  { name: 'alert', element: <AlertsPage />, saved: save.alert, item: ALERT },
])('saves the filter of an edited $name exactly as it was', async ({ element, saved, item }) => {
  vi.mocked(useIsAdmin).mockReturnValue(true)
  show(element)

  fireEvent.click(screen.getAllByRole('button', { name: 'Edit' })[0])
  fireEvent.click(screen.getByRole('button', { name: 'Save' }))

  await waitFor(() =>
    expect(saved).toHaveBeenCalledWith({
      id: item.id,
      request: expect.objectContaining({ title: item.title, filter: item.filter }),
    }),
  )
})

it('keeps a very long name from a one-line row off the page', () => {
  show(<ServicesPanel services={[{ ...SERVICE, service: 'x'.repeat(200_000) }]} {...WINDOW} />)

  expect(document.body.textContent!.length).toBeLessThan(2_000)
})

// an ingestion key is enough to send one, and everybody who opens the page gets it
it.each([
  { name: 'Errors', element: <ErrorsPage />, rows: 2 },
  { name: 'Requests', element: <RequestsTab />, rows: 3 },
  { name: 'Services', element: <ServicesPage />, rows: 2 },
  { name: 'Users', element: <UsersPage />, rows: 1 },
])('$name keeps a very long name off the page, tooltips included', async ({ element, rows }) => {
  sentName = 'x'.repeat(200_000)
  show(element)

  await waitFor(() => expect(screen.getAllByText(/^x{100}/).length).toBeGreaterThanOrEqual(rows))
  expect(shown().length).toBeLessThan(50_000)
})

// the server does not limit a title, and everybody who opens Events gets the signal toggles
it.each([
  { name: 'Alerts', element: <AlertsPage /> },
  { name: 'Signals', element: <SignalsTab /> },
  { name: 'the signal toggles', element: <SignalToggles activeSignalIds={new Set()} onToggle={() => {}} /> },
  { name: 'the alert form', element: <AlertForm submitLabel="Save" onSubmit={async () => {}} /> },
])('$name keeps a very long title off the page', ({ element }) => {
  signals = [{ ...SIGNAL, title: 'x'.repeat(200_000) }]
  alerts = [{ ...ALERT, title: 'x'.repeat(200_000) }]
  show(element)

  expect(document.body.textContent).toContain('xxx')
  expect(document.body.textContent!.length).toBeLessThan(4_000)
})
