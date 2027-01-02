// @vitest-environment jsdom
import { afterEach, expect, it, vi } from 'vitest'
import { cleanup, render, screen, waitFor } from '@testing-library/react'
import { MemoryRouter } from 'react-router-dom'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { LanguageProvider } from '../i18n'
import type { AuthStatus } from '../types'
import { NavBar } from './NavBar'

const authStatus: AuthStatus = {
  authRequired: true,
  authenticated: true,
  username: 'admin',
  role: 'admin',
  mustChangePassword: false, ldapEnabled: false, source: 'local',
}

vi.mock('../api/settings', () => ({
  getAuthStatus: vi.fn(async () => authStatus),
  logout: vi.fn(async () => {}),
  login: vi.fn(),
  changePassword: vi.fn(),
}))

const { getAuthStatus, logout } = await import('../api/settings')

afterEach(() => {
  cleanup()
  localStorage.clear()
  vi.mocked(getAuthStatus).mockResolvedValue(authStatus)
  vi.mocked(logout).mockClear()
})

function renderNav() {
  localStorage.setItem('logharbor-lang', 'en')
  const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  render(
    <QueryClientProvider client={queryClient}>
      <LanguageProvider>
        <MemoryRouter>
          <NavBar />
        </MemoryRouter>
      </LanguageProvider>
    </QueryClientProvider>,
  )
}

it('lists the eight pages, Events right after Dashboard', () => {
  renderNav()
  // index 0 is the wordmark, which is a link to the dashboard rather than a page tab
  const labels = screen.getAllByRole('link').map((link) => link.textContent)
  expect(labels.slice(1)).toEqual([
    'Dashboard', 'Events', 'Errors', 'Performance', 'Services', 'Users', 'Alerts', 'Settings', 'Send logs',
  ])
})

// getting data in is not a lens, so it is not a page tab — but it has to be on screen at every
// width, which it was not when it lived only under Settings. It sits outside the lane the page
// tabs scroll in, so a narrow window cannot push it off the end.
it('pins the send-logs link outside the scrolling lane of page tabs', () => {
  renderNav()
  const send = screen.getByRole('link', { name: /Send logs/ })
  expect(send.getAttribute('href')).toBe('/send')

  const lane = screen.getByRole('link', { name: 'Dashboard' }).parentElement!
  expect(lane.className).toContain('overflow-x-auto')
  expect(lane.contains(send)).toBe(false)
})

it('takes the wordmark home', () => {
  renderNav()
  expect(screen.getByRole('link', { name: 'LogHarbor' }).getAttribute('href')).toBe('/')
})

it('renders an icon inside every page link', () => {
  renderNav()
  // the wordmark carries the brand dot instead, so the page tabs start at index 1
  for (const link of screen.getAllByRole('link').slice(1)) {
    expect(link.querySelector('svg')).not.toBeNull()
  }
})

it('switches visible link labels when the language toggle is clicked', async () => {
  renderNav()
  expect(screen.getByText('Events')).toBeDefined()

  screen.getByText('EN').click()
  expect(await screen.findByText('Olaylar')).toBeDefined()
  expect(screen.queryByText('Events')).toBeNull()
  expect(localStorage.getItem('logharbor-lang')).toBe('tr')
})

it('signs out from the nav, and names the account in the tooltip', async () => {
  renderNav()
  const button = await screen.findByLabelText('Sign out')
  expect(button.getAttribute('title')).toBe('Signed in as admin (admin)')

  button.click()

  await waitFor(() => expect(logout).toHaveBeenCalledOnce())
})

// an instance with no accounts has no session, so the button would end nothing
it('hides sign out when the server does not require auth', async () => {
  vi.mocked(getAuthStatus).mockResolvedValue({ ...authStatus, authRequired: false, authenticated: true })
  renderNav()

  await screen.findByText('Dashboard')
  await waitFor(() => expect(screen.queryByLabelText('Sign out')).toBeNull())
})

it('keeps the active underline inside its tab, so the lane grows no vertical scrollbar', () => {
  renderNav()

  const active = document.querySelector('a[aria-current="page"]')!
  const underline = active.querySelector('span[aria-hidden="true"]')!

  // the lane is overflow-x-auto, which makes overflow-y auto as well: one pixel below the tab
  // is enough to draw a scrollbar next to "Send logs"
  expect(underline.className.split(' ')).toContain('bottom-0')
})

it('names the signed-in account without hidden or direction characters', async () => {
  vi.mocked(getAuthStatus).mockResolvedValue({ ...authStatus, username: 'ad\u202Emin\u0007' })
  renderNav()

  const button = await screen.findByRole('button', { name: 'Sign out' })
  expect(button.getAttribute('title')).toBe('Signed in as admin (admin)')
})
