// @vitest-environment jsdom
import { afterEach, expect, it, vi } from 'vitest'
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { MemoryRouter, useLocation } from 'react-router-dom'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { LanguageProvider } from '../i18n'
import type { AlertRule } from '../types'
import { acknowledgeAlert, createAlert, deleteAlert, getAlerts, resumeAlert, updateAlert } from '../api/alerts'
import { AlertsPage } from './AlertsPage'

const RULE: AlertRule = {
  id: 1,
  title: 'errors-spike',
  signalId: 7,
  filter: null,
  thresholdCount: 10,
  windowMinutes: 5,
  webhookUrl: 'https://example.com/hook',
  isEnabled: true,
  createdAt: '2026-08-07T09:00:00.0000000Z',
  lastTriggeredAt: '2026-08-07T10:00:00.0000000Z',
  lastError: null,
  payloadFormat: 'generic',
  condition: 'at-least',
  acknowledgedUntil: null,
  acknowledgedBy: null,
}

let current: AlertRule = RULE

vi.mock('../api/alerts', () => ({
  getAlerts: vi.fn(async () => [current]),
  createAlert: vi.fn(),
  updateAlert: vi.fn(),
  deleteAlert: vi.fn(),
  acknowledgeAlert: vi.fn(async () => current),
  resumeAlert: vi.fn(async () => current),
}))

vi.mock('../api/signals', () => ({
  getSignals: vi.fn(async () => [
    { id: 7, title: 'errors', filter: "@Level = 'Error'", createdAt: '' },
    { id: 8, title: 'slow', filter: 'Elapsed > 500', createdAt: '' },
  ]),
  createSignal: vi.fn(),
  updateSignal: vi.fn(),
  deleteSignal: vi.fn(),
}))

vi.mock('../hooks/useAuth', () => ({ useIsAdmin: () => true }))

afterEach(() => {
  cleanup()
  localStorage.clear()
  current = RULE
  vi.unstubAllGlobals()
  vi.clearAllMocks()
})

function ShownSearch() {
  return <output data-testid="search">{useLocation().search}</output>
}

function renderPage(url = '/alerts') {
  localStorage.setItem('logharbor-lang', 'en')
  const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  render(
    <QueryClientProvider client={queryClient}>
      <LanguageProvider>
        <MemoryRouter initialEntries={[url]}>
          <AlertsPage />
          <ShownSearch />
        </MemoryRouter>
      </LanguageProvider>
    </QueryClientProvider>,
  )
}

// an alarm used to be something that happened to you: it fired, and it kept firing every window
// for as long as the condition held, with nothing to press
it('offers durations to silence a rule for', async () => {
  renderPage()
  expect(await screen.findByText('errors-spike')).toBeDefined()

  screen.getByRole('button', { name: 'Acknowledge for 4h' }).click()

  await waitFor(() => expect(vi.mocked(acknowledgeAlert)).toHaveBeenCalledWith(1, 240))
})

it('says how long a silenced rule stays silent, and who took it', async () => {
  const until = new Date(Date.now() + 60 * 60 * 1000).toISOString()
  current = { ...RULE, acknowledgedUntil: until, acknowledgedBy: 'alice' }
  renderPage()

  expect(await screen.findByText(/Silenced until/)).toBeDefined()
  expect(screen.getByText(/by alice/)).toBeDefined()
  // one lever at a time: while it is silenced the durations are gone and Resume is there
  expect(screen.queryByRole('button', { name: 'Acknowledge for 1h' })).toBeNull()
  screen.getByRole('button', { name: 'Resume' }).click()
  await waitFor(() => expect(vi.mocked(resumeAlert)).toHaveBeenCalledWith(1))
})

// the server stops honouring it at that instant, so the row must not go on claiming a silence
it('treats an expired acknowledgement as none', async () => {
  current = {
    ...RULE,
    acknowledgedUntil: new Date(Date.now() - 60 * 1000).toISOString(),
    acknowledgedBy: 'alice',
  }
  renderPage()

  expect(await screen.findByText('errors-spike')).toBeDefined()
  expect(screen.queryByText(/Silenced until/)).toBeNull()
  expect(screen.getByRole('button', { name: 'Acknowledge for 1h' })).toBeDefined()
})

it('asks the server for the rules', async () => {
  renderPage()
  await screen.findByText('errors-spike')
  expect(vi.mocked(getAlerts)).toHaveBeenCalled()
})

it('deletes a rule only after a confirmation that names it', async () => {
  const confirmed = vi.fn<(message?: string) => boolean>().mockReturnValue(false)
  vi.stubGlobal('confirm', confirmed)
  current = { ...RULE, title: 'errors\n-spike' }
  renderPage()
  const button = await screen.findByRole('button', { name: 'Delete' })

  fireEvent.click(button)
  expect(confirmed).toHaveBeenCalledTimes(1)
  expect(confirmed.mock.calls[0][0]).toContain('Delete this alert rule?')
  // a title cannot add a line of its own under the question
  expect(confirmed.mock.calls[0][0]).toMatch(/\n\nerrors-spike$/)
  // the mutation reaches the api a tick later, so give a wrong call the time to show up
  await new Promise((resolve) => setTimeout(resolve, 20))
  expect(vi.mocked(deleteAlert)).not.toHaveBeenCalled()

  confirmed.mockReturnValue(true)
  fireEvent.click(button)
  await waitFor(() => expect(vi.mocked(deleteAlert)).toHaveBeenCalledWith(1))
})

it('opens on the alert rules and keeps the open tab in the address', () => {
  renderPage()
  expect(screen.getByRole('tab', { selected: true }).textContent).toBe('Alerts')
  expect(screen.getByRole('heading', { name: 'New rule' })).toBeDefined()

  fireEvent.click(screen.getByRole('tab', { name: 'Signals' }))

  expect(screen.getByRole('tab', { selected: true }).textContent).toBe('Signals')
  expect(screen.getByRole('heading', { name: 'New signal' })).toBeDefined()
  expect(screen.queryByRole('heading', { name: 'New rule' })).toBeNull()
  expect(screen.getByTestId('search').textContent).toBe('?tab=signals')
})

it('opens the signals from a link to them, and the rules for a tab it does not know', () => {
  renderPage('/alerts?tab=signals')
  expect(screen.getByRole('tab', { selected: true }).textContent).toBe('Signals')
  cleanup()

  renderPage('/alerts?tab=teapot')
  expect(screen.getByRole('tab', { selected: true }).textContent).toBe('Alerts')
})

/** Opens the rule's form and types a new title, without saving. */
async function retitle() {
  renderPage()
  fireEvent.click(await screen.findByRole('button', { name: 'Edit' }))
  fireEvent.change(screen.getByDisplayValue('errors-spike'), { target: { value: 'errors-burst' } })
}

const save = () => fireEvent.click(screen.getByRole('button', { name: 'Save' }))

const SENT = {
  title: 'errors-spike',
  signalId: 7,
  filter: null,
  thresholdCount: 10,
  windowMinutes: 5,
  webhookUrl: 'https://example.com/hook',
  isEnabled: true,
  payloadFormat: 'generic',
  condition: 'at-least',
}

it('leaves a rule disabled that someone else disabled while its title was edited', async () => {
  await retitle()
  current = { ...RULE, isEnabled: false, webhookUrl: 'https://example.com/rotated' }
  save()

  await waitFor(() => expect(vi.mocked(updateAlert)).toHaveBeenCalledTimes(1))
  expect(vi.mocked(updateAlert)).toHaveBeenCalledWith(1, {
    ...SENT, title: 'errors-burst', isEnabled: false, webhookUrl: 'https://example.com/rotated',
  })
})

// the list is polled, so the change can also arrive while the form is open
it('does not take a change that arrived while the form was open for an edit', async () => {
  await retitle()
  current = { ...RULE, isEnabled: false }
  fireEvent(window, new Event('visibilitychange')) // React Query reads again when the page is looked at
  await waitFor(() => expect(vi.mocked(getAlerts).mock.calls.length).toBeGreaterThan(1))
  save()

  await waitFor(() => expect(vi.mocked(updateAlert)).toHaveBeenCalledTimes(1))
  expect(vi.mocked(updateAlert)).toHaveBeenCalledWith(1, { ...SENT, title: 'errors-burst', isEnabled: false })
})

// the server refuses a rule with both a signal and a filter
it('sends the signal picked here without the filter someone else gave the rule', async () => {
  renderPage()
  fireEvent.click(await screen.findByRole('button', { name: 'Edit' }))
  fireEvent.change(await screen.findByDisplayValue('errors'), { target: { value: 'signal:8' } })
  current = { ...RULE, signalId: null, filter: 'Elapsed > 900', windowMinutes: 30 }
  save()

  await waitFor(() => expect(vi.mocked(updateAlert)).toHaveBeenCalledTimes(1))
  expect(vi.mocked(updateAlert)).toHaveBeenCalledWith(1, { ...SENT, signalId: 8, windowMinutes: 30 })
})

// a save that timed out may have been stored: what was typed is then sent even if it is the old value
it('sends a value that was changed back after a failed save', async () => {
  await retitle()
  vi.mocked(updateAlert).mockRejectedValueOnce(new Error('no answer'))
  save()
  await screen.findByText('no answer')
  current = { ...RULE, title: 'errors-burst' }
  fireEvent.change(screen.getByDisplayValue('errors-burst'), { target: { value: 'errors-spike' } })
  save()

  await waitFor(() => expect(vi.mocked(updateAlert)).toHaveBeenCalledTimes(2))
  expect(vi.mocked(updateAlert)).toHaveBeenLastCalledWith(1, SENT)
})

it('sends nothing when the rule cannot be read again, and keeps what was typed', async () => {
  await retitle()
  vi.mocked(getAlerts).mockRejectedValueOnce(new Error('server unreachable'))
  save()

  expect(await screen.findByText('server unreachable')).toBeDefined()
  expect(vi.mocked(updateAlert)).not.toHaveBeenCalled()
  expect(screen.getByDisplayValue('errors-burst')).toBeDefined()
})

it('says so when the rule was deleted meanwhile, and does not create it again', async () => {
  await retitle()
  vi.mocked(getAlerts).mockResolvedValueOnce([])
  vi.mocked(updateAlert).mockRejectedValueOnce(new Error('Alert rule not found'))
  save()

  expect(await screen.findByText('Alert rule not found')).toBeDefined()
  expect(vi.mocked(createAlert)).not.toHaveBeenCalled()
})

// fields that only mean something together are sent together, as they were on screen when one was edited
const TRIGGER = { condition: 'at-least', thresholdCount: 10, windowMinutes: 5 }
const OTHER_TRIGGER = { condition: 'at-least', thresholdCount: 40, windowMinutes: 60 } as const
const WEBHOOK = { webhookUrl: 'https://example.com/hook', payloadFormat: 'generic' }
const OTHER_WEBHOOK = { webhookUrl: 'https://discord.test/hook', payloadFormat: 'discord' } as const
it.each<[string, string, string, Partial<AlertRule>, object]>([
  ['count', 'Threshold count', '100', OTHER_TRIGGER, { ...TRIGGER, thresholdCount: 100 }],
  ['window', 'Window (minutes)', '15', OTHER_TRIGGER, { ...TRIGGER, windowMinutes: 15 }],
  ['condition', 'Alert condition', 'silence', OTHER_TRIGGER, { condition: 'silence', thresholdCount: 0, windowMinutes: 5 }],
  ['payload format', 'Webhook payload format', 'slack', OTHER_WEBHOOK, { ...WEBHOOK, payloadFormat: 'slack' }],
  ['webhook address', '', 'https://example.com/new', OTHER_WEBHOOK, { ...WEBHOOK, webhookUrl: 'https://example.com/new' }],
])('does not mix an edited %s with what someone else set beside it', async (_, title, value, theirs, sent) => {
  renderPage()
  fireEvent.click(await screen.findByRole('button', { name: 'Edit' }))
  // the form for a new rule comes first and has the same fields
  const field = title ? screen.getAllByTitle(title).at(-1)! : screen.getByDisplayValue(RULE.webhookUrl)
  fireEvent.change(field, { target: { value } })
  current = { ...RULE, ...theirs, title: 'renamed' }
  fireEvent(window, new Event('visibilitychange'))
  await screen.findByDisplayValue('renamed') // the background read has reached the form
  save()

  await waitFor(() => expect(vi.mocked(updateAlert)).toHaveBeenCalledTimes(1))
  expect(vi.mocked(updateAlert)).toHaveBeenCalledWith(1, { ...SENT, title: 'renamed', ...sent })
})

it('gives the whole text of a rule in the title of its line, which a narrow screen cuts', async () => {
  const filter = "@Level = 'Error' and Path like '/api/orders/%'"
  current = { ...RULE, signalId: null, filter }
  renderPage()

  const line = await screen.findByTitle(new RegExp('https://example\\.com/hook$'))
  expect(line.title).toContain(filter)
  expect(line.title).toBe(line.textContent)
})

it('shortens a very long webhook error', async () => {
  current = { ...RULE, lastError: 'x'.repeat(50_000) }
  renderPage()
  expect((await screen.findByText(/^x+…$/)).textContent).toHaveLength(1_001)
})
