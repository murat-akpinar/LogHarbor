// @vitest-environment jsdom
import type { ReactElement } from 'react'
import { afterEach, expect, it, vi } from 'vitest'
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { MemoryRouter, useLocation } from 'react-router-dom'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { LanguageProvider } from '../i18n'
import { TimeRangeProvider } from '../hooks/TimeRangeProvider'
import { getHistogram, getUserActivity } from '../api/stats'
import { UsersPanel } from '../components/dashboard/UsersPanel'
import { UsersPage } from './UsersPage'

vi.mock('../api/stats', () => ({
  getUserActivity: vi.fn(async () => ({
    users: [{ value: 'alice', total: 40, errorCount: 4, lastSeen: '2026-07-24T10:00:00.000Z', trend: [3, 9, 5] }],
  })),
  getHistogram: vi.fn(async () => ({ buckets: [] })),
}))

afterEach(() => {
  cleanup()
  localStorage.clear()
})

function Filter() {
  return <output>{new URLSearchParams(useLocation().search).get('filter')}</output>
}

function renderPage(page: ReactElement = <UsersPage />) {
  localStorage.setItem('logharbor-lang', 'en')
  const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  render(
    <QueryClientProvider client={queryClient}>
      <LanguageProvider>
        <TimeRangeProvider>
        <MemoryRouter>
          {page}
          <Filter />
        </MemoryRouter>
      </TimeRangeProvider>
      </LanguageProvider>
    </QueryClientProvider>,
  )
}

it('lists user activity with its error rate', async () => {
  renderPage()
  expect(await screen.findByText('alice')).toBeDefined()
  // error % = 4 / 40 = 10.0%
  expect(screen.getByText('10.0%')).toBeDefined()
})

// the trend column used to be one histogram request per row, and this table draws fifty of them
it('draws each row its trend without asking for one', async () => {
  renderPage()
  await screen.findByText('alice')

  await waitFor(() => {
    expect(vi.mocked(getUserActivity).mock.calls.some(([params]) => params.trendBuckets === 24)).toBe(true)
  })
  expect(vi.mocked(getHistogram)).not.toHaveBeenCalled()

  const strips = document.querySelectorAll('tbody [data-trend]')
  expect(strips).toHaveLength(1)
  expect(strips[0].children).toHaveLength(3)
})

// the server groups by text, so one row counts the events that sent 42 and the ones that sent "42";
// 007 and 1.50 can only have been sent as text, and as numbers they would be somebody else's
const ROW_FILTERS = [
  ['42', "(UserId = 42 or UserId = '42')"],
  ['-7', "(UserId = -7 or UserId = '-7')"],
  ['0', "(UserId = 0 or UserId = '0')"],
  ['1.5', "(UserId = 1.5 or UserId = '1.5')"],
  ['1.0', "(UserId = 1.0 or UserId = '1.0')"],
  ['9007199254740993', "(UserId = 9007199254740993 or UserId = '9007199254740993')"],
  ['007', "UserId = '007'"],
  ['1.50', "UserId = '1.50'"],
  ["o'brien", "UserId = 'o''brien'"],
]

it.each(ROW_FILTERS)('opens every event the row of user %s counts', async (value, filter) => {
  vi.mocked(getUserActivity).mockResolvedValueOnce({
    users: [{ value, total: 1, errorCount: 0, lastSeen: '2026-07-24T10:00:00.000Z', trend: [1] }],
  })
  renderPage()
  fireEvent.click(await screen.findByText(value))
  expect(screen.getByRole('status').textContent).toBe(filter)
})

it.each(ROW_FILTERS)('opens the same events from the dashboard panel for user %s', async (value, filter) => {
  renderPage(
    <UsersPanel
      users={[{ value, total: 1, errorCount: 0, lastSeen: '2026-07-24T10:00:00.000Z' }]}
      from="2026-07-24T09:00:00Z"
      to="2026-07-24T11:00:00Z"
    />,
  )
  fireEvent.click(await screen.findByText(value))
  expect(screen.getByRole('status').textContent).toBe(filter)
})
