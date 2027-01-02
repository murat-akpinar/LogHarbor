// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { act, cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { onlineManager } from '@tanstack/react-query'
import { api } from './api/client'
import { getEvents, validateFilter } from './api/events'
import { changePassword, getAuthStatus, login, logout } from './api/settings'
import { deleteSignal, getSignals } from './api/signals'
import { getSummary } from './api/stats'
import App from './App'

/**
 * The only test that mounts the app itself. Every other page test renders one page inside
 * hand-built providers, which means the wiring App owns — routing, the nav, and the login gate
 * standing in front of everything — was covered by nothing.
 */

vi.mock('./api/settings', () => ({
  getAuthStatus: vi.fn(async () => ({
    authRequired: true,
    authenticated: true,
    username: 'admin',
    role: 'admin',
    mustChangePassword: false, ldapEnabled: false, source: 'local',
  })),
  login: vi.fn(),
  logout: vi.fn(),
  changePassword: vi.fn(),
  createApiKey: vi.fn(),
  getApiKeys: vi.fn(async () => []),
  getHealth: vi.fn(async () => ({ status: 'ok', eventCount: 1, dbSizeBytes: 0, freeDiskBytes: 0 })),
  revokeApiKey: vi.fn(),
  BACKUP_URL: '/api/admin/backup',
  checkBackup: vi.fn(),
}))

vi.mock('./api/stats', () => ({
  getSummary: vi.fn(async () => ({
    total: 0,
    byLevel: { Verbose: 0, Debug: 0, Information: 0, Warning: 0, Error: 0, Fatal: 0 },
  })),
  getHistogram: vi.fn(async () => ({ buckets: [] })),
  getHeatmap: vi.fn(async () => ({ cells: [] })),
  getIngestionLag: vi.fn(async () => ({
    lateAfterSeconds: 60,
    lag: {
      total: 0, lateCount: 0, skewedCount: 0,
      p50Seconds: 0, p95Seconds: 0, maxSeconds: 0,
      worstTimestamp: null, worstIngestedAt: null,
    },
  })),
  getTopErrors: vi.fn(async () => ({ errors: [] })),
  getTopExceptions: vi.fn(async () => ({ exceptions: [] })),
  getServices: vi.fn(async () => ({ services: [] })),
  getServiceStatus: vi.fn(async () => ({ staleMinutes: 5, asOf: '', services: [] })),
  getSlowOperations: vi.fn(async () => ({
    operations: [], timedOperationCount: 0, comparableOperationCount: 0,
  })),
  getOperations: vi.fn(async () => ({ operations: [] })),
  getUserActivity: vi.fn(async () => ({ users: [] })),
  getQueries: vi.fn(async () => ({ queries: [] })),
  getPropertyValues: vi.fn(async () => ({ values: [] })),
}))

vi.mock('./api/events', () => ({
  getEvents: vi.fn(async () => ({ events: [], hasMore: false, archivedDays: [] })),
  getEvent: vi.fn(),
  validateFilter: vi.fn(async () => ({ valid: true })),
  suggest: vi.fn(async () => ({ suggestions: [] })),
  buildExportUrl: () => '/api/events/export',
}))

vi.mock('./api/signals', () => ({
  getSignals: vi.fn(async () => []),
  createSignal: vi.fn(),
  updateSignal: vi.fn(),
  deleteSignal: vi.fn(),
}))

vi.mock('./hooks/useLiveTail', () => ({
  useLiveTail: () => ({
    events: [], pendingCount: 0, status: 'disconnected', error: null, flush: () => {},
  }),
}))

// jsdom has neither, and the event list and charts both need one
class ResizeObserverStub {
  observe() {}
  unobserve() {}
  disconnect() {}
}
;(globalThis as { ResizeObserver?: unknown }).ResizeObserver ??= ResizeObserverStub
;(globalThis as { matchMedia?: unknown }).matchMedia ??= (query: string) => ({
  matches: false, media: query, onchange: null,
  addEventListener() {}, removeEventListener() {}, dispatchEvent: () => false,
  addListener() {}, removeListener() {},
})

function renderApp(path = '/') {
  localStorage.setItem('logharbor-lang', 'en')
  window.history.pushState({}, '', path)
  return render(<App />)
}

afterEach(() => {
  cleanup()
  localStorage.clear()
  sessionStorage.clear()
  // resetAllMocks, not clearAllMocks: clear wipes recorded calls but leaves an
  // implementation an earlier test installed, which then answers every test after it
  // (found 2026-08-01 by running the suite with --sequence.shuffle)
  vi.resetAllMocks()
})

beforeEach(() => {
  vi.mocked(getAuthStatus).mockResolvedValue({
    authRequired: true,
    authenticated: true,
    username: 'admin',
    role: 'admin',
    mustChangePassword: false, ldapEnabled: false, source: 'local',
  })
})

describe('App', () => {
  it('renders the dashboard at the root behind the nav', async () => {
    renderApp('/')

    expect(await screen.findByRole('heading', { name: 'Dashboard' })).toBeDefined()
    // the nav is App's own composition, not any page's
    expect(screen.getByRole('link', { name: /Events/ })).toBeDefined()
    expect(screen.getByRole('link', { name: /Settings/ })).toBeDefined()
  })

  it('routes each nav entry to its page', async () => {
    renderApp('/')
    await screen.findByRole('heading', { name: 'Dashboard' })

    fireEvent.click(screen.getByRole('link', { name: /Errors/ }))
    expect(await screen.findByRole('heading', { name: 'Errors', level: 1 })).toBeDefined()

    fireEvent.click(screen.getByRole('link', { name: /Alerts/ }))
    expect(await screen.findByRole('heading', { name: 'Alerts' })).toBeDefined()
  })

  // links people kept, and links in old chat messages, outlive the menu they were copied from
  it.each([
    { old: '/exceptions', now: '/errors', heading: 'Errors' },
    { old: '/analysis', now: '/errors', heading: 'Errors' },
    { old: '/requests', now: '/performance', heading: 'Performance' },
    { old: '/requests?status=server', now: '/performance?status=server', heading: 'Performance' },
    { old: '/signals', now: '/alerts?tab=signals', heading: 'Alerts' },
    { old: '/queries', now: '/performance?tab=queries', heading: 'Performance' },
  ])('sends the old address $old to $now', async ({ old, now, heading }) => {
    renderApp(old)

    expect(await screen.findByRole('heading', { name: heading, level: 1 })).toBeDefined()
    expect(window.location.pathname + window.location.search).toBe(now)
  })

  it('answers an unknown route with the not-found page, not a blank screen', async () => {
    renderApp('/no-such-page')

    expect(await screen.findByText('Page not found')).toBeDefined()
  })

  // the gate stands in front of every route; without it a logged-out user sees the whole app
  it('shows the login form instead of any page when the session is gone', async () => {
    vi.mocked(getAuthStatus).mockResolvedValue({
      authRequired: true,
      authenticated: false,
      username: null,
      role: null,
      mustChangePassword: false, ldapEnabled: false, source: null,
    })

    renderApp('/events')

    expect(await screen.findByLabelText('Username')).toBeDefined()
    await waitFor(() => expect(screen.queryByRole('link', { name: /Events/ })).toBeNull())
  })

  it('makes an account with a seeded password change it before anything else', async () => {
    vi.mocked(getAuthStatus).mockResolvedValue({
      authRequired: true,
      authenticated: true,
      username: 'admin',
      role: 'admin',
      mustChangePassword: true, ldapEnabled: false, source: 'local',
    })

    renderApp('/')

    expect(await screen.findByLabelText('New password')).toBeDefined()
    expect(screen.queryByRole('link', { name: /Settings/ })).toBeNull()
  })

  const loggedOut = (ldapEnabled: boolean) => ({
    authRequired: true,
    authenticated: false,
    username: null,
    role: null,
    mustChangePassword: false,
    ldapEnabled, source: null,
  })

  // the tab stays visible before a directory exists so the feature has a home, but it must not
  // take credentials it has nowhere to send
  it('offers the LDAP tab but disables it until a directory is configured', async () => {
    vi.mocked(getAuthStatus).mockResolvedValue(loggedOut(false))
    renderApp('/events')

    fireEvent.click(await screen.findByRole('tab', { name: 'LDAP' }))

    expect((screen.getByLabelText('Username') as HTMLInputElement).disabled).toBe(true)
    expect(screen.getByText(/not set up on this instance yet/)).toBeDefined()
  })

  it('takes directory credentials once one is configured', async () => {
    vi.mocked(getAuthStatus).mockResolvedValue(loggedOut(true))
    renderApp('/events')

    fireEvent.click(await screen.findByRole('tab', { name: 'LDAP' }))

    const username = screen.getByLabelText('Directory username') as HTMLInputElement
    expect(username.disabled).toBe(false)
    expect(screen.queryByText(/not set up on this instance yet/)).toBeNull()
  })

  // the method has to travel with the credentials, or a domain user is checked against the
  // local account table and always refused
  it('sends the chosen method with the credentials', async () => {
    vi.mocked(getAuthStatus).mockResolvedValue(loggedOut(true))
    vi.mocked(login).mockResolvedValue({
      authenticated: true, username: 'testuser1', role: 'viewer', mustChangePassword: false,
    })
    renderApp('/events')

    fireEvent.click(await screen.findByRole('tab', { name: 'LDAP' }))
    fireEvent.change(screen.getByLabelText('Directory username'), { target: { value: 'testuser1' } })
    fireEvent.change(screen.getByLabelText('Password'), { target: { value: 'testpass123' } })
    fireEvent.click(screen.getByRole('button', { name: /Sign in/ }))

    await waitFor(() => expect(login).toHaveBeenCalledWith('testuser1', 'testpass123', 'ldap'))
  })

  // a domain user should not have to re-pick LDAP every morning
  it('remembers the chosen method', async () => {
    vi.mocked(getAuthStatus).mockResolvedValue(loggedOut(true))
    renderApp('/events')

    fireEvent.click(await screen.findByRole('tab', { name: 'LDAP' }))
    expect(localStorage.getItem('logharbor-login-method')).toBe('ldap')
  })

  // a remembered choice must not strand someone on a tab that stopped working
  it('falls back to standard when a remembered directory is switched off again', async () => {
    localStorage.setItem('logharbor-login-method', 'ldap')
    vi.mocked(getAuthStatus).mockResolvedValue(loggedOut(false))
    renderApp('/events')

    // the LDAP tab is still selected, and says why it cannot be used
    expect(await screen.findByText(/not set up on this instance yet/)).toBeDefined()
    expect((screen.getByLabelText('Username') as HTMLInputElement).disabled).toBe(true)
  })
})

describe('a session that ended while the page was open', () => {
  const SIGNED_OUT = {
    authRequired: true, authenticated: false, username: null, role: null,
    mustChangePassword: false, ldapEnabled: false, source: null,
  }

  // the real client against the server's real answer, so the error is the one a page really gets
  beforeEach(() => {
    vi.stubGlobal('fetch', vi.fn(async () =>
      new Response('{"title":"Authentication required","status":401}', { status: 401 })))
  })
  afterEach(() => vi.unstubAllGlobals())

  it('asks for a sign-in when a page can no longer read', async () => {
    vi.mocked(getAuthStatus).mockResolvedValue(SIGNED_OUT)
    vi.mocked(getAuthStatus).mockResolvedValueOnce({
      ...SIGNED_OUT, authenticated: true, username: 'admin', role: 'admin',
    })
    vi.mocked(getSummary).mockImplementation(() => api.get('/api/stats/summary'))
    renderApp('/')

    expect(await screen.findByRole('button', { name: /Sign in/ })).toBeDefined()
  })

  // checking a typed filter goes to the server directly, not through React Query
  it('asks for a sign-in when a typed filter can no longer be checked', async () => {
    vi.mocked(validateFilter).mockImplementation((filter) => api.post('/api/query/validate', { filter }))
    renderApp('/events')
    const box = await screen.findByLabelText('Type a filter')
    vi.mocked(getAuthStatus).mockResolvedValue(SIGNED_OUT)
    fireEvent.change(box, { target: { value: 'StatusCode >= 500' } })
    fireEvent.submit(box.closest('form')!)

    expect(await screen.findByRole('button', { name: /Sign in/ })).toBeDefined()
  })

  it('asks for a sign-in when something can no longer be saved', async () => {
    vi.spyOn(window, 'confirm').mockReturnValue(true)
    vi.mocked(getSignals).mockResolvedValue([{ id: 1, title: 'Failures', filter: "@Level = 'Error'", createdAt: '' }])
    vi.mocked(deleteSignal).mockImplementation((id) => api.delete(`/api/signals/${id}`))
    renderApp('/alerts?tab=signals')
    const button = await screen.findByRole('button', { name: 'Delete' })
    vi.mocked(getAuthStatus).mockResolvedValue(SIGNED_OUT)
    fireEvent.click(button)

    expect(await screen.findByRole('button', { name: /Sign in/ })).toBeDefined()
  })

  // webhook addresses, for one, are masked for a viewer and not for an admin
  it('shows the next account nothing the one before it had loaded', async () => {
    const viewer = { username: 'murat', role: 'viewer' as const, authenticated: true, mustChangePassword: false }
    vi.spyOn(window, 'confirm').mockReturnValue(true)
    vi.mocked(getSignals).mockResolvedValue([{ id: 1, title: 'Admin only', filter: "@Level = 'Error'", createdAt: '' }])
    vi.mocked(deleteSignal).mockImplementation((id) => api.delete(`/api/signals/${id}`))
    renderApp('/alerts?tab=signals')
    const button = await screen.findByRole('button', { name: 'Delete' })
    vi.mocked(getAuthStatus).mockResolvedValue(SIGNED_OUT)
    fireEvent.click(button)
    const username = await screen.findByLabelText('Username')

    vi.mocked(getSignals).mockReturnValue(new Promise(() => {})) // the viewer's own answer is on its way
    vi.mocked(login).mockImplementation(async () => {
      vi.mocked(getAuthStatus).mockResolvedValue({ ...SIGNED_OUT, ...viewer })
      return viewer
    })
    fireEvent.change(username, { target: { value: 'murat' } })
    fireEvent.change(screen.getByLabelText('Password'), { target: { value: 'murat' } })
    fireEvent.click(screen.getByRole('button', { name: /Sign in/ }))

    await screen.findByRole('link', { name: /Settings/ })
    expect(screen.queryByText('Admin only')).toBeNull()
  })

  // the address holds the filter, and a filter can name a person
  it.each([
    ['murat', '/'],
    ['admin', '/events?filter=UserId+%3D+%2742%27'],
  ])('signed in again as %s, the page is %s', async (username, address) => {
    vi.mocked(validateFilter).mockImplementation((filter) => api.post('/api/query/validate', { filter }))
    renderApp('/events?filter=UserId+%3D+%2742%27')
    const box = await screen.findByLabelText('Type a filter')
    vi.mocked(getAuthStatus).mockResolvedValue(SIGNED_OUT)
    fireEvent.change(box, { target: { value: 'x = 1' } })
    fireEvent.submit(box.closest('form')!)
    const name = await screen.findByLabelText('Username')
    const account = { username, role: 'viewer' as const, authenticated: true, mustChangePassword: false }
    vi.mocked(login).mockImplementation(async () => {
      vi.mocked(getAuthStatus).mockResolvedValue({ ...SIGNED_OUT, ...account })
      return account
    })
    fireEvent.change(name, { target: { value: username } })
    fireEvent.change(screen.getByLabelText('Password'), { target: { value: 'secret' } })
    vi.mocked(getEvents).mockClear()
    fireEvent.click(screen.getByRole('button', { name: /Sign in/ }))

    await screen.findByRole('link', { name: /Settings/ })
    expect(window.location.pathname + window.location.search).toBe(address)
    // the dashboard asks for events of its own; the last reader's filter is in none of them
    const filters = vi.mocked(getEvents).mock.calls.map(([query]) => query.filter ?? '')
    expect(filters.some((filter) => filter.includes('UserId'))).toBe(username === 'admin')
  })

  it('leaves the address of the last account after a reload of the sign-in form too', async () => {
    renderApp('/events?filter=UserId+%3D+%2742%27')
    await screen.findByRole('link', { name: /Settings/ })
    cleanup()
    vi.mocked(getAuthStatus).mockResolvedValue({
      ...SIGNED_OUT, authenticated: true, username: 'murat', role: 'viewer',
    })
    render(<App />)

    await screen.findByRole('link', { name: /Settings/ })
    expect(window.location.pathname + window.location.search).toBe('/')
  })

  // a proxy with a sign-in of its own answers 401 to everything, the question about the session too
  it('does not keep asking when the question itself is refused', async () => {
    vi.mocked(getAuthStatus).mockImplementation(() => api.get('/api/auth/status'))
    vi.mocked(getAuthStatus).mockResolvedValueOnce({
      ...SIGNED_OUT, authenticated: true, username: 'admin', role: 'admin',
    })
    vi.mocked(getSummary).mockImplementation(() => api.get('/api/stats/summary'))
    renderApp('/')
    await waitFor(() => expect(vi.mocked(getAuthStatus).mock.calls.length).toBeGreaterThan(1))
    await new Promise((resolve) => setTimeout(resolve, 300))

    expect(vi.mocked(getAuthStatus).mock.calls.length).toBeLessThan(10)
  })

  it('keeps the sign-in form and its message when the password is wrong', async () => {
    vi.mocked(getAuthStatus).mockResolvedValue(SIGNED_OUT)
    vi.mocked(login).mockImplementation((username, password) => api.post('/api/auth/login', { username, password }))
    renderApp('/')
    fireEvent.change(await screen.findByLabelText('Username'), { target: { value: 'murat' } })
    fireEvent.change(screen.getByLabelText('Password'), { target: { value: 'wrong' } })
    fireEvent.click(screen.getByRole('button', { name: /Sign in/ }))

    expect(await screen.findByText('Authentication required')).toBeDefined()
    expect(screen.getByLabelText<HTMLInputElement>('Username').value).toBe('murat')
  })
})

// a restarting server, or a proxy that is up before it
describe('a server that does not say who is signed in', () => {
  it('says so once, offers to try again, and then opens', async () => {
    vi.mocked(getAuthStatus).mockRejectedValue(new Error('Request failed: 502'))
    renderApp('/')

    expect(await screen.findByText('Request failed: 502')).toBeDefined()
    await new Promise((resolve) => setTimeout(resolve, 300))
    expect(vi.mocked(getAuthStatus).mock.calls.length).toBe(1)

    vi.mocked(getAuthStatus).mockResolvedValue({
      authRequired: true, authenticated: true, username: 'admin', role: 'admin',
      mustChangePassword: false, ldapEnabled: false, source: 'local',
    })
    fireEvent.click(screen.getByRole('button', { name: 'Try again' }))
    expect(await screen.findByRole('heading', { name: 'Dashboard' })).toBeDefined()
  })
})

// the server is usually on the local network, which a browser without internet still reaches
describe('a browser that reports being offline', () => {
  beforeEach(() => onlineManager.setOnline(false))
  afterEach(() => onlineManager.setOnline(true))

  it('still loads the page', async () => {
    renderApp('/')
    expect(await screen.findByRole('heading', { name: 'Dashboard' })).toBeDefined()
    await waitFor(() => expect(getSummary).toHaveBeenCalled())
  })

  it('still sends a change', async () => {
    vi.mocked(getAuthStatus).mockResolvedValue({
      authRequired: true, authenticated: false, username: null, role: null,
      mustChangePassword: false, ldapEnabled: false, source: null,
    })
    onlineManager.setOnline(true) // the form loads first, so only the change is in question
    renderApp('/')
    fireEvent.change(await screen.findByLabelText('Username'), { target: { value: 'murat' } })
    fireEvent.change(screen.getByLabelText('Password'), { target: { value: 'secret' } })
    onlineManager.setOnline(false)
    fireEvent.click(screen.getByRole('button', { name: /Sign in/ }))
    await waitFor(() => expect(login).toHaveBeenCalled())
  })

  it('retries, then says what went wrong, and asks again once back online', async () => {
    vi.mocked(getSignals).mockRejectedValue(new Error('The server could not be reached.'))
    onlineManager.setOnline(true)
    renderApp('/alerts?tab=signals')
    await waitFor(() => expect(getSignals).toHaveBeenCalledTimes(1))
    onlineManager.setOnline(false)
    expect(await screen.findByText('The server could not be reached.', {}, { timeout: 12_000 })).toBeDefined()
    expect(getSignals).toHaveBeenCalledTimes(4)

    vi.mocked(getSignals).mockResolvedValue([])
    act(() => onlineManager.setOnline(true))
    await waitFor(() => expect(screen.queryByText('The server could not be reached.')).toBeNull())
    expect(getSignals).toHaveBeenCalledTimes(5)
  })
})

describe('the own account in Settings', () => {
  const status = (username: string, role: 'admin' | 'viewer', source: 'local' | 'ldap') => ({
    authRequired: true, authenticated: true, username, role, source, mustChangePassword: false, ldapEnabled: true,
  })
  const SIGNED_OUT = {
    authRequired: true, authenticated: false, username: null, role: null, source: null,
    mustChangePassword: false, ldapEnabled: true,
  }
  const LABELS = ['Current password', 'New password', 'Confirm new password']
  const typed = () => LABELS.map((label) => screen.getByLabelText<HTMLInputElement>(label).value)
  const type = (...values: string[]) => values.forEach((value, index) =>
    fireEvent.change(screen.getByLabelText(LABELS[index]), { target: { value } }))
  const press = (name: string) => fireEvent.click(screen.getByRole('button', { name }))

  /** The real client against a refusal of the server. */
  function refuse(code: number, title: string) {
    vi.stubGlobal('fetch', vi.fn(async () => new Response(JSON.stringify({ title, status: code }), { status: code })))
    vi.mocked(changePassword).mockImplementation((currentPassword, newPassword) =>
      api.post('/api/auth/password', { currentPassword, newPassword }))
  }
  afterEach(() => vi.unstubAllGlobals())

  it.each(['admin', 'viewer'] as const)('lets a local %s change the password, and says what that ended', async (role) => {
    vi.mocked(getAuthStatus).mockResolvedValue(status('murat', role, 'local'))
    renderApp('/settings')
    await screen.findByRole('tab', { name: 'Server' })
    const last = screen.getAllByRole('tab').at(-1)!
    expect(last.textContent).toBe('My account')
    fireEvent.click(last)
    expect(window.location.search).toBe('?tab=account')
    expect(LABELS.map((label) => screen.getByLabelText<HTMLInputElement>(label).autocomplete))
      .toEqual(['current-password', 'new-password', 'new-password'])

    type('old-secret', 'new-secret', 'new-secret')
    press('Change password')

    expect(await screen.findByText('Password changed. The other sessions of this account were signed out.')).toBeDefined()
    expect(changePassword).toHaveBeenCalledWith('old-secret', 'new-secret')
    expect(typed()).toEqual(['', '', ''])
    expect(window.location.search).toBe('?tab=account')
  })

  it('shows a directory account where its password is, and no form', async () => {
    vi.mocked(getAuthStatus).mockResolvedValue(status('murat', 'admin', 'ldap'))
    renderApp('/settings?tab=account')

    expect(await screen.findByText('Your password is kept in the directory and is changed there.')).toBeDefined()
    expect(screen.queryByLabelText('New password')).toBeNull()
  })

  it('shows neither for a source it does not know', async () => {
    vi.mocked(getAuthStatus).mockResolvedValue(status('murat', 'admin', 'kerberos' as 'ldap'))
    renderApp('/settings?tab=account')

    await screen.findByRole('tab', { name: 'My account', selected: true })
    expect(screen.queryByLabelText('New password')).toBeNull()
    expect(screen.queryByText(/kept in the directory/)).toBeNull()
  })

  it('is not offered while authentication is off', async () => {
    vi.mocked(getAuthStatus).mockResolvedValue({
      ...status('', 'admin', 'local'), authRequired: false, username: null, source: null,
    })
    renderApp('/settings?tab=account')

    await screen.findByRole('tab', { name: 'Server', selected: true })
    expect(screen.queryByRole('tab', { name: 'My account' })).toBeNull()
  })

  it('keeps somebody with a wrong current password signed in and on the form', async () => {
    vi.mocked(getAuthStatus).mockResolvedValue(status('murat', 'viewer', 'local'))
    refuse(401, 'Invalid credentials')
    renderApp('/settings?tab=account')
    await screen.findByLabelText('Current password')
    type('wrong-one', 'new-secret', 'new-secret')
    press('Change password')

    expect((await screen.findByRole('alert')).textContent).toBe('The current password is not correct.')
    // the client asks who is signed in after every 401; the answer must not take the form away
    await waitFor(() => expect(vi.mocked(getAuthStatus).mock.calls.length).toBeGreaterThan(1))
    await new Promise((resolve) => setTimeout(resolve, 50))
    expect(typed()).toEqual(['wrong-one', 'new-secret', 'new-secret'])
    expect(screen.queryByRole('button', { name: /Sign in/ })).toBeNull()
  })

  // somebody signed in through the directory in another tab, under the same name
  it('turns into the directory sentence when the server says the session is one', async () => {
    vi.mocked(getAuthStatus).mockResolvedValue(status('murat', 'viewer', 'local'))
    refuse(403, 'Password is kept in the directory')
    renderApp('/settings?tab=account')
    await screen.findByLabelText('Current password')
    type('old-secret', 'new-secret', 'new-secret')
    vi.mocked(getAuthStatus).mockResolvedValue(status('murat', 'viewer', 'ldap'))
    press('Change password')

    expect(await screen.findByText('Your password is kept in the directory and is changed there.')).toBeDefined()
    expect(screen.queryByLabelText('New password')).toBeNull()
  })

  it('forgets what was typed when the tab is left', async () => {
    vi.mocked(getAuthStatus).mockResolvedValue(status('murat', 'viewer', 'local'))
    renderApp('/settings?tab=account')
    await screen.findByLabelText('Current password')
    type('old-secret', 'new-secret', 'new-secret')
    fireEvent.click(screen.getByRole('tab', { name: 'Server' }))
    fireEvent.click(screen.getByRole('tab', { name: 'My account' }))

    expect(typed()).toEqual(['', '', ''])
  })

  it('forgets what was typed at a sign-out, also for the same account', async () => {
    vi.mocked(getAuthStatus).mockResolvedValue(status('murat', 'viewer', 'local'))
    renderApp('/settings?tab=account')
    await screen.findByLabelText('Current password')
    type('old-secret', 'new-secret', 'new-secret')
    vi.mocked(getAuthStatus).mockResolvedValue(SIGNED_OUT)
    vi.mocked(logout).mockResolvedValue(undefined)
    // the bar has one on every page, Settings has its own
    fireEvent.click(screen.getAllByRole('button', { name: 'Sign out' })[0])
    fireEvent.change(await screen.findByLabelText('Username'), { target: { value: 'murat' } })
    fireEvent.change(screen.getByLabelText('Password'), { target: { value: 'old-secret' } })
    vi.mocked(login).mockImplementation(async () => {
      vi.mocked(getAuthStatus).mockResolvedValue(status('murat', 'viewer', 'local'))
      return { authenticated: true, username: 'murat', role: 'viewer', mustChangePassword: false }
    })
    press('Sign in →')

    await screen.findByLabelText('Current password')
    expect(typed()).toEqual(['', '', ''])
  })

  // the answer to a change carries a new session cookie: after the sign-out it would undo it
  it.each(['succeeds', 'fails'])('signs out only after a change under way is answered, when it %s', async (outcome) => {
    vi.mocked(getAuthStatus).mockResolvedValue(status('murat', 'viewer', 'local'))
    vi.mocked(logout).mockReset().mockResolvedValue(undefined)
    let answer = () => {}
    vi.mocked(changePassword).mockImplementation(() => new Promise((resolve, reject) => {
      answer = () => (outcome === 'succeeds' ? resolve() : reject(new Error('Server error')))
    }))
    renderApp('/settings?tab=account')
    await screen.findByLabelText('Current password')
    type('old-secret', 'new-secret', 'new-secret')
    press('Change password')
    fireEvent.click(screen.getAllByRole('button', { name: 'Sign out' })[0])
    await new Promise((resolve) => setTimeout(resolve, 50))

    expect(logout).not.toHaveBeenCalled()

    answer()
    await waitFor(() => expect(logout).toHaveBeenCalledOnce())
  })

  // the cookie is shared: another tab signed somebody else in, and a 401 here is what shows it
  it('forgets what was typed when another account takes over', async () => {
    vi.mocked(getAuthStatus).mockResolvedValue(status('murat', 'viewer', 'local'))
    refuse(401, 'Invalid credentials')
    renderApp('/settings?tab=account')
    await screen.findByLabelText('Current password')
    type('old-secret', 'new-secret', 'new-secret')
    vi.mocked(getAuthStatus).mockResolvedValue(status('ayse', 'viewer', 'local'))
    press('Change password')
    await waitFor(() => expect(window.location.pathname).toBe('/'))
    fireEvent.click(await screen.findByRole('link', { name: /Settings/ }))
    fireEvent.click(await screen.findByRole('tab', { name: 'My account' }))

    expect(typed()).toEqual(['', '', ''])
  })
})
