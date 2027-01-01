// @vitest-environment jsdom
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { LanguageProvider } from '../i18n'
import { deleteSignal } from '../api/signals'
import { SignalsPage } from './SignalsPage'

vi.mock('../api/signals', () => ({
  getSignals: vi.fn(async () => [{ id: 7, title: 'checkout\u202E\nPress OK', filter: "@Level = 'Error'", createdAt: '' }]),
  createSignal: vi.fn(),
  updateSignal: vi.fn(),
  deleteSignal: vi.fn(async () => undefined),
}))

vi.mock('../hooks/useAuth', () => ({ useIsAdmin: () => true }))

const confirmed = vi.fn<(message?: string) => boolean>()

beforeEach(() => {
  localStorage.setItem('logharbor-lang', 'en')
  vi.stubGlobal('confirm', confirmed)
})

afterEach(() => {
  cleanup()
  localStorage.clear()
  vi.unstubAllGlobals()
})

it('deletes a signal only after a confirmation that names it', async () => {
  const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  render(
    <QueryClientProvider client={queryClient}>
      <LanguageProvider>
        <SignalsPage />
      </LanguageProvider>
    </QueryClientProvider>,
  )
  const button = await screen.findByRole('button', { name: 'Delete' })

  confirmed.mockReturnValue(false)
  fireEvent.click(button)
  expect(confirmed).toHaveBeenCalledTimes(1)
  expect(confirmed.mock.calls[0][0]).toContain('Delete this signal?')
  // a title cannot reorder the question or add a line of its own under it
  expect(confirmed.mock.calls[0][0]).toMatch(/\n\ncheckoutPress OK$/)
  // the mutation reaches the api a tick later, so give a wrong call the time to show up
  await new Promise((resolve) => setTimeout(resolve, 20))
  expect(vi.mocked(deleteSignal)).not.toHaveBeenCalled()

  confirmed.mockReturnValue(true)
  fireEvent.click(button)
  await waitFor(() => expect(vi.mocked(deleteSignal)).toHaveBeenCalledWith(7))
})
