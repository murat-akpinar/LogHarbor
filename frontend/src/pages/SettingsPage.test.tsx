// @vitest-environment jsdom
import { afterEach, expect, it, vi } from 'vitest'
import { cleanup, render, screen } from '@testing-library/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router-dom'
import { LanguageProvider } from '../i18n'
import { SettingsPage } from './SettingsPage'

vi.mock('../hooks/useAuth', () => ({
  useAuthStatus: () => ({ data: undefined }),
  useIsAdmin: () => true,
  useLogout: () => ({ mutate: vi.fn() }),
}))

vi.mock('../hooks/useHealth', () => ({ useHealth: () => ({ data: undefined, error: null }) }))

afterEach(() => {
  cleanup()
  localStorage.clear()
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
