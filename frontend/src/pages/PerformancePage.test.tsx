// @vitest-environment jsdom
import { afterEach, expect, it, vi } from 'vitest'
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { MemoryRouter, useLocation } from 'react-router-dom'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { LanguageProvider } from '../i18n'
import { TimeRangeProvider } from '../hooks/TimeRangeProvider'
import { PerformancePage } from './PerformancePage'

vi.mock('../api/stats', () => ({
  getOperations: vi.fn(async () => ({ operations: [] })),
  getSlowOperations: vi.fn(async () => ({
    operations: [], timedOperationCount: 0, comparableOperationCount: 0, baselineFrom: '2026-07-25T05:00:00.000Z',
  })),
  getPropertyValues: vi.fn(async () => ({ values: [] })),
  getHistogram: vi.fn(async () => ({ buckets: [] })),
  getQueries: vi.fn(async () => ({ queries: [] })),
}))

afterEach(() => {
  cleanup()
  localStorage.clear()
})

function ShownSearch() {
  return <output data-testid="search">{useLocation().search}</output>
}

function renderPage(url: string) {
  localStorage.setItem('logharbor-lang', 'en')
  const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  render(
    <QueryClientProvider client={queryClient}>
      <LanguageProvider>
        <TimeRangeProvider>
          <MemoryRouter initialEntries={[url]}>
            <PerformancePage />
            <ShownSearch />
          </MemoryRouter>
        </TimeRangeProvider>
      </LanguageProvider>
    </QueryClientProvider>,
  )
}

const openTab = () => screen.getByRole('tab', { selected: true }).textContent

it('opens on the requests, with what got slower first', async () => {
  renderPage('/performance')
  const headings = () => screen.getAllByRole('heading', { level: 2 }).map((heading) => heading.textContent)

  expect(openTab()).toBe('Requests')
  // a count is an answer, and there is none yet
  expect(headings()).toEqual(['Slower than usual—', 'Status codes', 'Routes—'])
  await waitFor(() => expect(headings()).toEqual(['Slower than usual0', 'Status codes', 'Routes0']))
})

it('keeps the open tab in the address', () => {
  renderPage('/performance')

  fireEvent.click(screen.getByRole('tab', { name: 'Queries' }))

  expect(openTab()).toBe('Queries')
  expect(screen.getByLabelText('Query property')).toBeDefined()
  expect(screen.getByTestId('search').textContent).toBe('?tab=queries')
})

// the status belongs to the requests: left in the address, it would narrow them again on the way
// back, after the reader had moved on
it('lets go of the status filter when the tab changes', () => {
  renderPage('/performance?status=server')
  expect(screen.getByRole('button', { name: /5xx/ }).getAttribute('aria-pressed')).toBe('true')

  fireEvent.click(screen.getByRole('tab', { name: 'Queries' }))
  expect(screen.getByTestId('search').textContent).toBe('?tab=queries')

  fireEvent.click(screen.getByRole('tab', { name: 'Requests' }))
  expect(screen.getByRole('button', { name: /5xx/ }).getAttribute('aria-pressed')).toBe('false')
})

it('opens the requests for a tab it does not know', () => {
  renderPage('/performance?tab=teapot')

  expect(openTab()).toBe('Requests')
})
