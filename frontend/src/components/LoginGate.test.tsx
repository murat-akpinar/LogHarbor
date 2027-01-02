// @vitest-environment jsdom
import { afterEach, describe, expect, it, vi } from 'vitest'
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { LanguageProvider } from '../i18n'
import { MemoryRouter } from 'react-router-dom'
import { api } from '../api/client'
import { changePassword } from '../api/settings'
import { LoginGate } from './LoginGate'

const getAuthStatus = vi.fn()

vi.mock('../api/settings', () => ({
  getAuthStatus: (...args: unknown[]) => getAuthStatus(...(args as [])),
  login: vi.fn(),
  changePassword: vi.fn(),
  logout: vi.fn(),
}))

afterEach(() => {
  cleanup()
  sessionStorage.clear()
  localStorage.clear()
  vi.unstubAllGlobals()
  document.documentElement.classList.remove('lit')
  vi.resetAllMocks()
})

function renderGate(client = new QueryClient({ defaultOptions: { queries: { retry: false } } })) {
  return render(
    <QueryClientProvider client={client}>
      <LanguageProvider>
        <MemoryRouter>
          <LoginGate>
            <p>signed in</p>
          </LoginGate>
        </MemoryRouter>
      </LanguageProvider>
    </QueryClientProvider>,
  )
}

// The canvas behind the app is neutral so a day of log reading is not spent under a
// coloured bloom; the sign-in screen is the one place that keeps it. Nothing else in the
// app can tell you the wash is missing, so this is the only guard the colour has.
it('lights the canvas while the sign-in screen is up', async () => {
  getAuthStatus.mockResolvedValue({
    authRequired: true,
    authenticated: false,
    username: null,
    role: null,
  })

  renderGate()

  expect(await screen.findByRole('button', { name: /→/ })).toBeTruthy()
  expect(document.documentElement.classList.contains('lit')).toBe(true)
})

it('leaves the canvas neutral once the app is behind the gate', async () => {
  getAuthStatus.mockResolvedValue({
    authRequired: true,
    authenticated: true,
    username: 'admin',
    role: 'admin' as const,
  })

  renderGate()

  expect(await screen.findByText('signed in')).toBeTruthy()
  expect(document.documentElement.classList.contains('lit')).toBe(false)
})

describe('the password form', () => {
  const MUST_CHANGE = {
    authRequired: true, authenticated: true, username: 'admin', role: 'admin', mustChangePassword: true, source: 'local',
  }

  /** The real client against the given answer, so the error is the one the form really gets. */
  function answerWith(answer: () => Promise<Response>) {
    vi.stubGlobal('fetch', vi.fn(answer))
    vi.mocked(changePassword).mockImplementation((currentPassword, newPassword) =>
      api.post('/api/auth/password', { currentPassword, newPassword }))
  }

  async function submit(current: string, next: string, confirm = next, client?: QueryClient) {
    getAuthStatus.mockResolvedValue(MUST_CHANGE)
    renderGate(client)
    fireEvent.change(await screen.findByLabelText(/^(Current password|Mevcut parola)$/), { target: { value: current } })
    fireEvent.change(screen.getByLabelText(/^(New password|Yeni parola)$/), { target: { value: next } })
    fireEvent.change(screen.getByLabelText(/^(Confirm new password|Yeni parola \(tekrar\))$/), { target: { value: confirm } })
    fireEvent.submit(screen.getByLabelText(/^(New password|Yeni parola)$/).closest('form')!)
  }

  it.each([
    ['', 'new-secret', 'new-secret', 'Current password', 'The current password is not correct.'],
    ['old-secret', 'short12', 'short12', 'New password', 'The new password must be at least 8 characters.'],
    ['old-secret', 'old-secret', 'old-secret', 'New password', 'The new password must differ from the current one.'],
    ['old-secret', 'new-secret', 'new-secreT', 'Confirm new password', 'The two new passwords do not match.'],
  ])('current %j, new %j, repeated %j: says so at %s and asks the server nothing', async (current, next, confirm, field, message) => {
    await submit(current, next, confirm)

    const alert = await screen.findByRole('alert')
    expect(alert.textContent).toBe(message)
    const input = screen.getByLabelText(field)
    expect(input.getAttribute('aria-invalid')).toBe('true')
    expect(input.getAttribute('aria-describedby')).toBe(alert.id)
    expect(changePassword).not.toHaveBeenCalled()
  })

  it.each([
    ['en', 'The current password is not correct.'],
    ['tr', 'Mevcut parola doğru değil.'],
  ])('a wrong current password keeps the form and is named in %s', async (lang, message) => {
    localStorage.setItem('logharbor-lang', lang)
    answerWith(async () => new Response('{"title":"Invalid credentials","status":401}', { status: 401 }))
    await submit('not-it-at-all', 'new-secret')

    expect((await screen.findByRole('alert')).textContent).toBe(message)
    expect(screen.getByLabelText(/^(Current password|Mevcut parola)$/).getAttribute('aria-invalid')).toBe('true')
  })

  it.each<[string, () => Promise<Response>, string]>([
    ['too many attempts', async () => new Response('', { status: 429 }), 'Too many attempts. Wait a minute and try again.'],
    ['a server that is down', async () => { throw new TypeError('Failed to fetch') }, 'The server could not be reached.'],
  ])('names %s for the whole form', async (_, answer, message) => {
    answerWith(answer)
    await submit('old-secret', 'new-secret')

    expect((await screen.findByRole('alert')).textContent).toBe(message)
    expect(screen.getByLabelText('Current password').getAttribute('aria-invalid')).toBe('false')
    expect(screen.getByRole<HTMLButtonElement>('button', { name: 'Set password' }).disabled).toBe(false)
  })

  it('sends a change once, however often it is submitted', async () => {
    vi.mocked(changePassword).mockReturnValue(new Promise(() => {}))
    await submit('old-secret', 'new-secret')
    fireEvent.submit(screen.getByLabelText('New password').closest('form')!)

    await waitFor(() => expect(changePassword).toHaveBeenCalled())
    expect(changePassword).toHaveBeenCalledTimes(1)
  })

  it('leaves no password in the caches of React Query', async () => {
    const client = new QueryClient()
    vi.mocked(changePassword).mockResolvedValue(undefined)
    await submit('old-secret', 'new-secret', 'new-secret', client)
    await waitFor(() => expect(changePassword).toHaveBeenCalledWith('old-secret', 'new-secret'))

    const kept = [
      ...client.getMutationCache().getAll().map((mutation) => mutation.state.variables),
      ...client.getQueryCache().getAll().map((query) => [query.queryKey, query.state.data]),
    ]
    expect(JSON.stringify(kept)).not.toContain('secret')
  })

  it('opens the app once the seeded password is changed', async () => {
    vi.mocked(changePassword).mockImplementation(async () => {
      getAuthStatus.mockResolvedValue({ ...MUST_CHANGE, mustChangePassword: false })
    })
    await submit('old-secret', 'new-secret')

    expect(await screen.findByText('signed in')).toBeTruthy()
  })
})
