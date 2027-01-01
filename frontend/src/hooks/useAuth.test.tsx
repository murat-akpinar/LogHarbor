// @vitest-environment jsdom
import { afterEach, expect, it, vi } from 'vitest'
import type { ReactNode } from 'react'
import { act, renderHook, waitFor } from '@testing-library/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { logout } from '../api/settings'
import { useLogout } from './useAuth'

vi.mock('../api/settings', () => ({ logout: vi.fn() }))

afterEach(() => vi.unstubAllGlobals())

// somebody walking away from a shared computer has to know that they are still signed in
it('says so when signing out failed', async () => {
  const alert = vi.fn()
  vi.stubGlobal('alert', alert)
  vi.mocked(logout).mockRejectedValue(new Error('no connection'))
  const client = new QueryClient()
  const { result } = renderHook(() => useLogout(), {
    wrapper: ({ children }: { children: ReactNode }) => (
      <QueryClientProvider client={client}>{children}</QueryClientProvider>
    ),
  })

  act(() => result.current.mutate())

  await waitFor(() => expect(alert).toHaveBeenCalledWith('no connection'))
})
