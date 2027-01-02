// @vitest-environment jsdom
import { afterEach, expect, it, vi } from 'vitest'
import { act, cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { LanguageProvider } from '../../i18n'
import { getRedactionSettings, saveRedactionSettings } from '../../api/settings'
import { RedactionCard } from './RedactionCard'

vi.mock('../../api/settings', () => ({
  getRedactionSettings: vi.fn(async () => ({ properties: ['password'], enabled: true })),
  saveRedactionSettings: vi.fn(async (properties: string[]) => ({
    properties,
    enabled: properties.length > 0,
  })),
}))

vi.mock('../../hooks/useAuth', () => ({ useIsAdmin: () => true }))

afterEach(() => {
  cleanup()
  localStorage.clear()
  vi.mocked(getRedactionSettings).mockResolvedValue({ properties: ['password'], enabled: true })
})

function renderCard() {
  localStorage.setItem('logharbor-lang', 'en')
  const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  render(
    <QueryClientProvider client={queryClient}>
      <LanguageProvider>
        <RedactionCard />
      </LanguageProvider>
    </QueryClientProvider>,
  )
}

it('lists what is being redacted', async () => {
  renderCard()
  expect(await screen.findByText('password')).toBeDefined()
})

// every entry destroys data on the way in, so nothing is saved as a side effect of typing
it('does not save until Save is pressed', async () => {
  renderCard()
  await screen.findByText('password')

  screen.getByRole('button', { name: '+ token' }).click()
  await screen.findByText('token')
  expect(vi.mocked(saveRedactionSettings)).not.toHaveBeenCalled()

  screen.getByRole('button', { name: 'Save' }).click()
  await waitFor(() => expect(vi.mocked(saveRedactionSettings)).toHaveBeenCalledWith(['password', 'token']))
})

it('removes a name from the list', async () => {
  renderCard()
  ;(await screen.findByRole('button', { name: 'Stop redacting password' })).click()

  await waitFor(() => expect(screen.queryByText('password')).toBeNull())
  screen.getByRole('button', { name: 'Save' }).click()
  await waitFor(() => expect(vi.mocked(saveRedactionSettings)).toHaveBeenCalledWith([]))
})

// the shipped state, and the one an operator has to be able to recognise at a glance
it('says plainly when nothing is redacted', async () => {
  vi.mocked(getRedactionSettings).mockResolvedValue({ properties: [], enabled: false })
  renderCard()

  expect(await screen.findByText('Nothing is redacted')).toBeDefined()
})

/** What React Query does when the reader comes back to the tab. */
async function readAgain() {
  const before = vi.mocked(getRedactionSettings).mock.calls.length
  act(() => { window.dispatchEvent(new Event('visibilitychange')) })
  await waitFor(() => expect(vi.mocked(getRedactionSettings).mock.calls.length).toBe(before + 1))
  await act(() => new Promise((resolve) => setTimeout(resolve, 50)))
}

it('keeps unsaved names when the list cannot be read again, and after a retry', async () => {
  renderCard()
  await screen.findByText('password')
  fireEvent.click(screen.getByRole('button', { name: '+ token' }))

  vi.mocked(getRedactionSettings).mockRejectedValue(new Error('The database is locked.'))
  await readAgain()
  expect(screen.getByRole('alert').textContent).toContain('The database is locked.')
  expect(screen.queryByText('token')).not.toBeNull()

  // somebody else changed the list meanwhile
  vi.mocked(getRedactionSettings).mockResolvedValue({ properties: ['cookie'], enabled: true })
  fireEvent.click(screen.getByRole('button', { name: 'Try again' }))
  await waitFor(() => expect(screen.queryByRole('alert')).toBeNull())
  expect(screen.queryByText('token')).not.toBeNull()
})

it('calls nothing unredacted when the list was never read', async () => {
  vi.mocked(getRedactionSettings).mockRejectedValue(new Error('The database is locked.'))
  renderCard()
  await screen.findByText('The database is locked.')
  expect(screen.queryByText('Nothing is redacted')).toBeNull()

  vi.mocked(getRedactionSettings).mockResolvedValue({ properties: ['password'], enabled: true })
  fireEvent.click(screen.getByRole('button', { name: 'Try again' }))
  expect(await screen.findByText('password')).toBeDefined()
})

it('keeps the saved list when a read from before the save answers after it', async () => {
  renderCard()
  await screen.findByText('password')
  fireEvent.click(screen.getByRole('button', { name: '+ token' }))
  let finish = () => {}
  vi.mocked(getRedactionSettings).mockImplementation(() => new Promise((resolve) => {
    finish = () => resolve({ properties: ['password'], enabled: true })
  }))
  await readAgain()
  fireEvent.click(screen.getByRole('button', { name: 'Save' }))
  await waitFor(() => expect(screen.getByRole<HTMLButtonElement>('button', { name: 'Save' }).disabled).toBe(true))
  finish()
  await act(() => new Promise((resolve) => setTimeout(resolve, 50)))

  expect(screen.queryByText('token')).not.toBeNull()
})

it('keeps names added while the save was on its way', async () => {
  let finish = () => {}
  vi.mocked(saveRedactionSettings).mockImplementationOnce((properties) => new Promise((resolve) => {
    finish = () => resolve({ properties, enabled: true })
  }))
  renderCard()
  await screen.findByText('password')
  fireEvent.click(screen.getByRole('button', { name: '+ token' }))
  fireEvent.click(screen.getByRole('button', { name: 'Save' }))
  await screen.findByRole('button', { name: 'Saving…' })
  fireEvent.click(screen.getByRole('button', { name: '+ cookie' }))
  finish()

  const save = await screen.findByRole<HTMLButtonElement>('button', { name: 'Save' })
  expect(screen.queryByText('cookie')).not.toBeNull()
  expect(save.disabled).toBe(false)
})
