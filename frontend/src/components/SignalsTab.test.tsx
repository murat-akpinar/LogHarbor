// @vitest-environment jsdom
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { LanguageProvider } from '../i18n'
import { createSignal, deleteSignal, getSignals, updateSignal } from '../api/signals'
import { SignalsTab } from './SignalsTab'

vi.mock('../api/signals', () => ({
  getSignals: vi.fn(async () => [{ id: 7, title: 'checkout\u202E\nPress OK', filter: "@Level = 'Error'", createdAt: '' }]),
  createSignal: vi.fn(),
  updateSignal: vi.fn(),
  deleteSignal: vi.fn(async () => undefined),
}))

vi.mock('../api/events', () => ({ validateFilter: vi.fn(async () => ({ valid: true })) }))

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
  vi.clearAllMocks()
})

function renderTab() {
  const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  render(
    <QueryClientProvider client={queryClient}>
      <LanguageProvider>
        <SignalsTab />
      </LanguageProvider>
    </QueryClientProvider>,
  )
}

it('deletes a signal only after a confirmation that names it', async () => {
  renderTab()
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

const STORED = { id: 7, title: 'checkout', filter: "@Level = 'Error'", createdAt: '' }

/** Opens the signal's form, types a new title and presses Save, when the server answers `reread` by then. */
async function saveTitle(reread: () => Promise<(typeof STORED)[]>) {
  vi.mocked(getSignals).mockResolvedValueOnce([STORED])
  renderTab()
  fireEvent.click(await screen.findByRole('button', { name: 'Edit' }))
  fireEvent.change(screen.getByDisplayValue('checkout'), { target: { value: 'payments' } })
  vi.mocked(getSignals).mockImplementationOnce(reread)
  fireEvent.click(screen.getByRole('button', { name: 'Save' }))
}

it('keeps the filter someone else changed while the title was edited', async () => {
  await saveTitle(async () => [{ ...STORED, filter: "@Level = 'Fatal'" }])

  await waitFor(() => expect(vi.mocked(updateSignal)).toHaveBeenCalledTimes(1))
  expect(vi.mocked(updateSignal)).toHaveBeenCalledWith(7, { title: 'payments', filter: "@Level = 'Fatal'" })
})

it('sends nothing when the signal cannot be read again, and keeps what was typed', async () => {
  await saveTitle(async () => { throw new Error('server unreachable') })

  expect(await screen.findByText('server unreachable')).toBeDefined()
  expect(vi.mocked(updateSignal)).not.toHaveBeenCalled()
  expect(screen.getByDisplayValue('payments')).toBeDefined()
})

it('says so when the signal was deleted meanwhile, and does not create it again', async () => {
  vi.mocked(updateSignal).mockRejectedValueOnce(new Error('Signal not found'))
  await saveTitle(async () => [])

  expect(await screen.findByText('Signal not found')).toBeDefined()
  expect(vi.mocked(createSignal)).not.toHaveBeenCalled()
})

it('gives the whole filter in its title, which a narrow screen cuts', async () => {
  renderTab()

  expect((await screen.findByTitle("@Level = 'Error'")).textContent).toBe("@Level = 'Error'")
})
