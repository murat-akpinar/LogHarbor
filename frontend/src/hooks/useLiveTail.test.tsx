// @vitest-environment jsdom
import { cleanup, renderHook, waitFor } from '@testing-library/react'
import { afterEach, expect, it, vi } from 'vitest'
import { useLiveTail } from './useLiveTail'

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
  vi.unstubAllGlobals()
})

// SignalR puts the whole body of a refused negotiation in its error
it('cuts and cleans what a proxy answers instead of the live tail', async () => {
  vi.spyOn(console, 'error').mockImplementation(() => {})
  // SignalR takes its browser path, the one with a page address and the global fetch, only outside Node
  vi.stubGlobal('process', Object.create(Reflect.get(globalThis, 'process'), { release: { value: {} } }))
  vi.stubGlobal('fetch', vi.fn(async () => new Response('\u202eno '.repeat(20_000), { status: 502 })))
  const { result } = renderHook(() => useLiveTail({ filter: undefined, enabled: true, paused: false }))

  await waitFor(() => expect(result.current.error ?? '').toContain('no no no'))
  expect(result.current.error).not.toContain('\u202e')
  expect(result.current.error?.length).toBeLessThanOrEqual(1001)
  expect(result.current.status).toBe('disconnected')
})
