// @vitest-environment jsdom
import { afterEach, expect, it, vi } from 'vitest'
import { cleanup, render, screen } from '@testing-library/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router-dom'
import { LanguageProvider } from '../../i18n'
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

afterEach(cleanup)

it('shows the latest occurrence and its trace without their invisible characters', async () => {
  render(
    <QueryClientProvider client={new QueryClient()}>
      <LanguageProvider>
        <MemoryRouter>
          <ExceptionContextPanel type="Boom" from="2026-07-13T00:00:00Z" to="2026-07-14T00:00:00Z" />
        </MemoryRouter>
      </LanguageProvider>
    </QueryClientProvider>,
  )

  // the trace row arrives last, so both queries have answered once it is there
  expect(await screen.findByText(/^admnimda m/, { selector: 'li span' })).toBeDefined()
  expect(document.body.innerHTML).not.toContain('\u202E')
  // the row is one truncated line; the paragraph above it carries the whole message
  expect(document.querySelector('li')!.textContent!.length).toBeLessThan(2_000)
  expect(document.querySelector('pre')?.textContent).toBe('Boom: bad\n   at A.B()')
})
