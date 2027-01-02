// @vitest-environment jsdom
import { afterEach, expect, it, vi } from 'vitest'
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { LanguageProvider } from '../../i18n'
import type { User } from '../../types'
import { createUser, deleteUser, getUsers } from '../../api/users'
import { UsersCard } from './UsersCard'

vi.mock('../../api/users', () => ({ getUsers: vi.fn(), createUser: vi.fn(), deleteUser: vi.fn() }))

const LOCAL: User = {
  id: 1,
  username: 'alice',
  role: 'admin',
  createdAt: '2026-07-01T09:00:00.0000000Z',
  lastLoginAt: '2026-08-01T13:24:00.0000000Z',
  source: 'local',
}
const NEVER: User = { ...LOCAL, id: 2, username: 'bob', role: 'viewer', lastLoginAt: null }
const DIRECTORY: User = {
  id: null,
  username: 'hermione',
  role: 'admin',
  createdAt: '2026-07-20T08:00:00.0000000Z',
  lastLoginAt: '2026-08-01T16:05:00.0000000Z',
  source: 'ldap',
}

afterEach(() => {
  cleanup()
  localStorage.clear()
  vi.resetAllMocks()
  vi.unstubAllGlobals()
})

function mountCard() {
  localStorage.setItem('logharbor-lang', 'en')
  const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  render(
    <QueryClientProvider client={queryClient}>
      <LanguageProvider>
        <UsersCard />
      </LanguageProvider>
    </QueryClientProvider>,
  )
}

async function renderCard(list: User[]) {
  vi.mocked(getUsers).mockResolvedValue(list)
  mountCard()
  await screen.findByRole('table')
}

function rowOf(username: string): HTMLElement {
  return screen.getByText(username).closest('tr') as HTMLElement
}

// asked for 2026-08-01: directory users should land in this list once they have signed in,
// marked as directory sign-ins, with the date
it('marks a directory sign-in and shows when it happened', async () => {
  await renderCard([LOCAL, DIRECTORY])

  const row = rowOf('hermione')
  expect(within(row).getByText('LDAP')).toBeDefined()
  expect(row.textContent).toContain('8/1/2026')
  // and a local account is not labelled as one
  expect(within(rowOf('alice')).queryByText('LDAP')).toBeNull()
})

// the row records a sign-in; it grants nothing, so there is nothing here to revoke
it('offers Delete on local accounts only', async () => {
  await renderCard([LOCAL, DIRECTORY])

  expect(within(rowOf('alice')).getByRole('button', { name: 'Delete' })).toBeDefined()
  expect(within(rowOf('hermione')).queryByRole('button', { name: 'Delete' })).toBeNull()
})

// "has an account and has never used it" is a different answer from "signed in at some point"
it('says so when an account has never been signed in to', async () => {
  await renderCard([NEVER])

  expect(within(rowOf('bob')).getByText('never')).toBeDefined()
})

it('deletes an account only after a confirmation that names it', async () => {
  const confirmed = vi.fn<(message?: string) => boolean>().mockReturnValue(false)
  vi.stubGlobal('confirm', confirmed)
  await renderCard([LOCAL, NEVER])
  const button = within(rowOf('bob')).getByRole('button', { name: 'Delete' })

  fireEvent.click(button)
  expect(confirmed).toHaveBeenCalledTimes(1)
  expect(confirmed.mock.calls[0][0]).toContain('Delete this user?')
  expect(confirmed.mock.calls[0][0]).toContain('bob')
  expect(deleteUser).not.toHaveBeenCalled()

  confirmed.mockReturnValue(true)
  fireEvent.click(button)
  await waitFor(() => expect(vi.mocked(deleteUser).mock.calls[0]?.[0]).toBe(2))
})

// a directory decides its own names, and a turned-around one could pass for another account
it('shows a name without hidden or direction characters', async () => {
  await renderCard([{ ...DIRECTORY, username: 'her\u202Emione\u0007' }])

  expect(screen.getAllByRole('cell')[0].textContent).toBe('hermioneLDAP')
})

const DOWN = 'The database is locked.'
const refuseRead = () => vi.mocked(getUsers).mockRejectedValue(new Error(DOWN))

it('offers a retry when the users could not be read', async () => {
  refuseRead()
  mountCard()
  await screen.findByText(DOWN)

  vi.mocked(getUsers).mockResolvedValue([LOCAL])
  fireEvent.click(screen.getByRole('button', { name: 'Try again' }))
  expect(await screen.findByText('alice')).toBeDefined()
  expect(screen.queryByText(DOWN)).toBeNull()
})

// the account exists; a list without it under an error reads as if it had not been created
it('lists a created user when the list cannot be read again', async () => {
  await renderCard([LOCAL])
  refuseRead()
  // the server's answer has no source
  const { source: _source, ...created } = NEVER
  vi.mocked(createUser).mockResolvedValue(created)
  fireEvent.change(screen.getByPlaceholderText('Username'), { target: { value: 'bob' } })
  fireEvent.change(screen.getByPlaceholderText('Password'), { target: { value: 'not-a-real-password' } })
  fireEvent.click(screen.getByRole('button', { name: 'Create user' }))
  await screen.findByText(DOWN)

  expect(screen.queryByText('bob')).not.toBeNull()
  expect(within(rowOf('bob')).getByRole('button', { name: 'Delete' })).toBeDefined()
  expect(screen.getByPlaceholderText<HTMLInputElement>('Password').value).toBe('')
})

it('drops a deleted user when the list cannot be read again', async () => {
  vi.stubGlobal('confirm', () => true)
  await renderCard([LOCAL, NEVER, DIRECTORY])
  refuseRead()
  vi.mocked(deleteUser).mockResolvedValue(undefined)
  fireEvent.click(within(rowOf('bob')).getByRole('button', { name: 'Delete' }))
  await screen.findByText(DOWN)

  expect(screen.queryByText('bob')).toBeNull()
  expect(screen.queryByText('alice')).not.toBeNull()
  expect(screen.queryByText('hermione')).not.toBeNull()
})
