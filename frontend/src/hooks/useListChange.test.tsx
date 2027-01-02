// @vitest-environment jsdom
import { afterEach, expect, it, vi } from 'vitest'
import type { ReactNode } from 'react'
import { act, cleanup, renderHook } from '@testing-library/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { getAlerts, updateAlert } from '../api/alerts'
import type { AlertRequest } from '../api/alerts'
import { login } from '../api/settings'
import type { AlertRule } from '../types'
import { useAlerts, useUpdateAlert } from './useAlerts'
import { useLogin } from './useAuth'

vi.mock('../api/alerts', () => ({ getAlerts: vi.fn(), updateAlert: vi.fn() }))
vi.mock('../api/settings', () => ({ login: vi.fn() }))

const MASKED = 'https://hooks.example/…'
const RULE: AlertRule = {
  id: 1, title: 'Too slow', signalId: null, filter: '@Level = 1', thresholdCount: 1, windowMinutes: 5,
  webhookUrl: 'https://hooks.example/not-a-real-secret', isEnabled: true, createdAt: '2027-01-02T09:00:00Z',
  lastTriggeredAt: null, lastError: null, payloadFormat: 'generic', condition: 'at-least',
  acknowledgedUntil: null, acknowledgedBy: null,
}
const { id: _id, ...REQUEST } = RULE

afterEach(() => {
  cleanup()
  vi.resetAllMocks()
})

function mount() {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  const wrapper = ({ children }: { children: ReactNode }) => (
    <QueryClientProvider client={client}>{children}</QueryClientProvider>
  )
  const hook = <T,>(use: () => T) => renderHook(use, { wrapper })
  return { client, hook }
}

const settle = () => act(() => new Promise((resolve) => setTimeout(resolve, 20)))

// a viewer gets webhook addresses masked, and the answer to an admin's save has them in full
it('does not put the answer to a save of the last account into the list of the next one', async () => {
  const { client, hook } = mount()
  let answer = () => {}
  vi.mocked(updateAlert).mockReturnValue(new Promise((resolve) => { answer = () => resolve(RULE) }))
  vi.mocked(getAlerts).mockResolvedValue([RULE])
  const adminList = hook(useAlerts)
  const adminSave = hook(useUpdateAlert)
  await settle()
  act(() => adminSave.result.current.mutate({ id: RULE.id, request: REQUEST as AlertRequest }))
  await settle()
  adminSave.unmount()
  adminList.unmount()

  vi.mocked(getAlerts).mockResolvedValue([{ ...RULE, webhookUrl: MASKED }])
  vi.mocked(login).mockResolvedValue({ authenticated: true, username: 'viewer', role: 'viewer', mustChangePassword: false })
  const signIn = hook(useLogin)
  await act(() => signIn.result.current.mutateAsync({ username: 'viewer', password: 'not-a-real-password' }))
  const viewerList = hook(useAlerts)
  await settle()
  expect(viewerList.result.current.data?.[0].webhookUrl).toBe(MASKED)

  const reads = vi.mocked(getAlerts).mock.calls.length
  vi.mocked(getAlerts).mockRejectedValue(new Error('The database is locked.'))
  answer()
  await settle()
  expect(viewerList.result.current.data?.[0].webhookUrl).toBe(MASKED)
  expect(JSON.stringify(client.getQueryCache().getAll().map((query) => query.state.data))).not.toContain('secret')
  // the rule did change, so the list is asked for again
  expect(vi.mocked(getAlerts).mock.calls.length).toBe(reads + 1)
})
