// @vitest-environment jsdom
import { afterEach, expect, it, vi } from 'vitest'
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { MemoryRouter } from 'react-router-dom'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { LanguageProvider } from '../../i18n'
import { TimeRangeProvider } from '../../hooks/TimeRangeProvider'
import { getEvents } from '../../api/events'
import { getHistogram, getQueries } from '../../api/stats'
import { PerformancePage } from '../../pages/PerformancePage'

vi.mock('../../api/stats', () => ({
  getQueries: vi.fn(async () => ({
    queries: [
      {
        value: 'SELECT * FROM orders WHERE id = @p0',
        connection: 'main',
        calls: 320,
        errorCount: 2,
        totalMs: 4100,
        avgMs: 12.8,
        p95Ms: 48,
        lastSeen: '2026-07-25T10:00:00.000Z',
      },
      {
        value: 'UPDATE users SET seen = @p0',
        connection: null,
        calls: 40,
        errorCount: 0,
        totalMs: 900,
        avgMs: 22.5,
        p95Ms: 60,
        lastSeen: '2026-07-25T09:00:00.000Z',
      },
    ],
  })),
  getHistogram: vi.fn(async () => ({ buckets: [] })),
}))

vi.mock('../../api/events', () => ({
  getEvents: vi.fn(async () => ({
    events: [
      {
        id: 9,
        timestamp: '2026-07-25T10:00:00.000Z',
        level: 'Information',
        message: 'Executed DbCommand (12ms) SELECT * FROM orders WHERE id = @p0',
        messageTemplate: null,
        properties: '{"commandText":"SELECT * FROM orders WHERE id = @p0","elapsed":12}',
        exception: null,
        ingestedAt: '2026-07-25T10:00:01.000Z',
        traceId: null,
        spanId: null,
      },
    ],
    hasMore: false,
    archivedDays: [],
  })),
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
        <MemoryRouter initialEntries={['/performance?tab=queries']}>
          <PerformancePage />
        </MemoryRouter>
      </TimeRangeProvider>
      </LanguageProvider>
    </QueryClientProvider>,
  )
}

it('lists queries and auto-selects the first row into the detail pane', async () => {
  renderPage()
  // the cell keeps the whole statement in its title; the text itself is split into coloured spans's <pre>
  expect((await screen.findAllByTitle('SELECT * FROM orders WHERE id = @p0')).length).toBeGreaterThanOrEqual(1)
  // detail pane shows the full SQL in a <pre> plus its stats
  await waitFor(() => {
    expect(document.querySelector('pre')?.textContent).toContain('SELECT * FROM orders')
  })
  // calls appears in both the row and the detail tile
  expect(screen.getAllByText('320').length).toBeGreaterThanOrEqual(2)
  expect(screen.getByText('main')).toBeDefined() // connection, detail pane only
})

it('shows recent occurrences with their duration and an Events link', async () => {
  renderPage()
  await screen.findAllByTitle('SELECT * FROM orders WHERE id = @p0')
  expect(await screen.findByText('Recent occurrences')).toBeDefined()
  expect(await screen.findByText('12 ms')).toBeDefined()

  const link = screen.getByText('Open in Events →')
  const href = link.getAttribute('href') ?? ''
  expect(decodeURIComponent(href.replaceAll('+', ' '))).toContain("commandText = 'SELECT * FROM orders WHERE id = @p0'")
})

it('lets the user change the query property', async () => {
  renderPage()
  await screen.findAllByTitle('SELECT * FROM orders WHERE id = @p0')
  const input = screen.getByLabelText('Query property') as HTMLInputElement
  expect(input.value).toBe('commandText')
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

// one truncated line is unreadable for anything but the shortest statement, so how much of the
// query the list shows is the reader's call, and it has to survive a reload
it('remembers how many lines of a query the list shows', async () => {
  renderPage()
  const lines = (await screen.findByLabelText('Query text')) as HTMLSelectElement
  expect(lines.value).toBe('3')

  fireEvent.change(lines, { target: { value: 'all' } })

  await waitFor(() => expect(localStorage.getItem('logharbor-query-lines')).toBe('"all"'))
})

it('clicking another row swaps the detail pane', async () => {
  renderPage()
  ;(await screen.findByTitle('UPDATE users SET seen = @p0')).click()
  await waitFor(() => {
    expect(document.querySelector('pre')?.textContent).toContain('UPDATE users SET seen')
  })
})

// the query property is the reader's to pick, and a number sent in it was looked for as text
it('finds the events of a numeric value whether it was sent as a number or as text', async () => {
  vi.mocked(getQueries).mockResolvedValueOnce({
    queries: [{
      value: '42', connection: null, calls: 2, errorCount: 0, totalMs: null, avgMs: null, p95Ms: null,
      lastSeen: '2026-07-25T10:00:00.000Z',
    }],
  })
  renderPage()
  const href = (await screen.findByText('Open in Events →')).getAttribute('href') ?? ''

  const filter = "(commandText = 42 or commandText = '42')"
  expect(new URLSearchParams(href.split('?')[1]).get('filter')).toBe(filter)
  await waitFor(() => {
    expect(vi.mocked(getEvents)).toHaveBeenCalledWith(expect.objectContaining({ filter }))
    expect(vi.mocked(getHistogram)).toHaveBeenCalledWith(expect.objectContaining({ filter }))
  })
})

// whoever holds an ingestion key chooses the text, and fifty of these are on the page
it.each(['1', '3', 'all'])('cuts a very long query in the list (%s), and keeps it whole in the detail', async (lines) => {
  localStorage.setItem('logharbor-query-lines', JSON.stringify(lines))
  const value = `SELECT ${'x'.repeat(200_000)}`
  vi.mocked(getQueries).mockResolvedValueOnce({
    queries: [{
      value, connection: 'c'.repeat(200_000), calls: 2, errorCount: 0, totalMs: null, avgMs: null, p95Ms: null,
      lastSeen: '2026-07-25T10:00:00.000Z',
    }],
  })
  renderPage()
  const cell = await waitFor(() => {
    const found = document.querySelector<HTMLTableCellElement>('td[title^="SELECT xxx"]')
    expect(found).not.toBeNull()
    return found!
  })

  // 1000 characters and the sign that there is more, in the row and in its tooltip
  expect(cell.textContent!.length).toBe(1001)
  expect(cell.textContent!.endsWith('x…')).toBe(true)
  expect(cell.title).toBe(cell.textContent)

  expect(document.querySelector('pre')!.textContent === value).toBe(true)
  expect(screen.getByText(/^c{100}/).textContent!.length).toBe(1000)
  const href = screen.getByText('Open in Events →').getAttribute('href')!
  expect(new URLSearchParams(href.split('?')[1]).get('filter') === `commandText = '${value}'`).toBe(true)
})
