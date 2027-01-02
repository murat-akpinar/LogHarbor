// @vitest-environment jsdom
import { afterEach, expect, it, vi } from 'vitest'
import { cleanup, fireEvent, render, screen } from '@testing-library/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router-dom'
import { LanguageProvider } from '../../i18n'
import { getEvents } from '../../api/events'
import { getTraceEvents } from '../../api/traces'
import { ExceptionContextPanel } from './ExceptionContextPanel'

vi.mock('../../api/events', () => ({
  getEvents: vi.fn(async () => ({
    events: [{
      id: 1, timestamp: '2026-07-13T10:00:00.0000000Z', level: 'Error', message: `adm\u202Enimda ${'m'.repeat(200_000)}`,
      messageTemplate: null, properties: null, exception: 'Boom: b\u202Ead\n   at A.B()',
      ingestedAt: '2026-07-13T10:00:01.0000000Z', traceId: '0af7651916cd43dd8448eb211c80319c', spanId: null,
    }],
    hasMore: false,
    archivedDays: [],
  })),
}))
vi.mock('../../api/traces', () => ({
  getTraceEvents: vi.fn(async () => ({
    events: [{
      id: 1, timestamp: '2026-07-13T10:00:00.0000000Z', level: 'Error', message: `adm\u202Enimda ${'m'.repeat(200_000)}`,
      messageTemplate: null, service: null, spanId: null,
    }],
    hasMore: false,
  })),
}))

afterEach(() => {
  cleanup()
  localStorage.clear()
})

function renderPanel() {
  localStorage.setItem('logharbor-lang', 'en')
  render(
    <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
      <LanguageProvider>
        <MemoryRouter>
          <ExceptionContextPanel type="Boom" from="2026-07-13T00:00:00Z" to="2026-07-14T00:00:00Z" />
        </MemoryRouter>
      </LanguageProvider>
    </QueryClientProvider>,
  )
}

it('shows the latest occurrence and its trace without their invisible characters', async () => {
  renderPanel()

  // the trace row arrives last, so both queries have answered once it is there
  expect(await screen.findByText(/^admnimda m/, { selector: 'li span' })).toBeDefined()
  expect(document.body.innerHTML).not.toContain('\u202E')
  // the row is one truncated line
  expect(document.querySelector('li')!.textContent!.length).toBeLessThan(2_000)
  expect(document.querySelector('pre')?.textContent).toBe('Boom: bad\n   at A.B()')
})

// whoever holds an ingestion key chooses the length, and the same-trace events stand below it
it('cuts a very long message of the latest occurrence', async () => {
  renderPanel()

  const message = await screen.findByText(/admnimda m/, { selector: 'p' })
  expect(message.textContent).toMatch(/m…$/)
  expect(message.textContent!.length).toBeLessThan(1_100)
})

it('says why the latest occurrence could not be loaded, and loads it on retry', async () => {
  vi.mocked(getEvents).mockRejectedValueOnce(new Error('database is locked'))
  renderPanel()

  expect((await screen.findByRole('alert')).textContent).toContain('database is locked')

  fireEvent.click(screen.getByRole('button', { name: 'Try again' }))
  expect(await screen.findByText('Latest occurrence')).toBeDefined()
  expect(screen.queryByRole('alert')).toBeNull()
})

it('says why the same-trace events could not be loaded, and loads them on retry', async () => {
  vi.mocked(getTraceEvents).mockRejectedValueOnce(new Error('database is locked'))
  renderPanel()

  expect((await screen.findByRole('alert')).textContent).toContain('database is locked')
  expect(screen.getByText('Latest occurrence')).toBeDefined()

  fireEvent.click(screen.getByRole('button', { name: 'Try again' }))
  expect(await screen.findByText(/^admnimda m/, { selector: 'li span' })).toBeDefined()
  expect(screen.queryByRole('alert')).toBeNull()
})

it('says the same-trace events are loading rather than leaving their list blank', async () => {
  vi.mocked(getTraceEvents).mockReturnValueOnce(new Promise(() => {}))
  renderPanel()

  expect(await screen.findByText('Same-trace events')).toBeDefined()
  expect(screen.getByText('Loading…')).toBeDefined()
})
