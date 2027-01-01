// @vitest-environment jsdom
import { afterEach, expect, it, vi } from 'vitest'
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router-dom'
import { LanguageProvider } from '../i18n'
import { revokeApiKey } from '../api/settings'
import { SettingsPage } from './SettingsPage'

vi.mock('../api/settings', async (original) => ({
  ...(await original<typeof import('../api/settings')>()),
  getApiKeys: vi.fn(async () => [{ id: 3, title: 'billing\n-app', createdAt: '2026-08-07T09:00:00.0000000Z', isActive: true }]),
  revokeApiKey: vi.fn(async () => undefined),
}))

vi.mock('../hooks/useAuth', () => ({
  useAuthStatus: () => ({ data: undefined }),
  useIsAdmin: () => true,
  useLogout: () => ({ mutate: vi.fn() }),
}))

vi.mock('../hooks/useHealth', () => ({ useHealth: () => ({ data: undefined, error: null }) }))

afterEach(() => {
  cleanup()
  localStorage.clear()
  vi.unstubAllGlobals()
})

// the server refuses a second backup while one runs; as a plain link, a double click would
// replace the page with that refusal's JSON
it('downloads the backup instead of navigating to it', () => {
  localStorage.setItem('logharbor-lang', 'en')
  render(
    <QueryClientProvider client={new QueryClient()}>
      <LanguageProvider>
        <MemoryRouter>
          <SettingsPage />
        </MemoryRouter>
      </LanguageProvider>
    </QueryClientProvider>,
  )

  const link = screen.getByRole('link', { name: 'Download backup' })

  expect(link.getAttribute('href')).toBe('/api/admin/backup')
  expect(link.hasAttribute('download')).toBe(true)
})

// a revoked key cannot be turned on again, and everything sending with it is refused from then on
it('revokes an API key only after a confirmation that names it', async () => {
  const confirmed = vi.fn<(message?: string) => boolean>().mockReturnValue(false)
  vi.stubGlobal('confirm', confirmed)
  localStorage.setItem('logharbor-lang', 'en')
  render(
    <QueryClientProvider client={new QueryClient()}>
      <LanguageProvider>
        <MemoryRouter initialEntries={['/settings?tab=ingestion']}>
          <SettingsPage />
        </MemoryRouter>
      </LanguageProvider>
    </QueryClientProvider>,
  )
  const button = await screen.findByRole('button', { name: 'Revoke' })

  fireEvent.click(button)
  expect(confirmed).toHaveBeenCalledTimes(1)
  expect(confirmed.mock.calls[0][0]).toContain('Revoke this API key?')
  expect(confirmed.mock.calls[0][0]).toMatch(/\n\nbilling-app$/)
  // the mutation reaches the api a tick later, so give a wrong call the time to show up
  await new Promise((resolve) => setTimeout(resolve, 20))
  expect(vi.mocked(revokeApiKey)).not.toHaveBeenCalled()

  confirmed.mockReturnValue(true)
  fireEvent.click(button)
  await waitFor(() => expect(vi.mocked(revokeApiKey)).toHaveBeenCalledWith(3))
})
