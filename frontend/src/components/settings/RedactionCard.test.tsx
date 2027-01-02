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
  vi.mocked(saveRedactionSettings).mockClear()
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

// the browser lowercases İ to i and a combining dot, which reads as a stray mark on the chip
it('lists a name typed with İ without a combining dot, and only once', async () => {
  renderCard()
  const input = await screen.findByLabelText('Property name to redact')
  for (const typed of ['ŞİFRE', 'şifre', 'ŞIFRE', 'şıfre']) {
    fireEvent.change(input, { target: { value: typed } })
    fireEvent.click(screen.getByRole('button', { name: 'Add' }))
  }

  fireEvent.click(screen.getByRole('button', { name: 'Save' }))
  await waitFor(() => expect(vi.mocked(saveRedactionSettings)).toHaveBeenCalledWith(['password', 'şifre']))
})

it('does not add a name that a stored one with a combining dot already covers', async () => {
  vi.mocked(getRedactionSettings).mockResolvedValue({ properties: ['apı_key', 'şi\u0307fre'], enabled: true })
  renderCard()
  fireEvent.change(await screen.findByLabelText('Property name to redact'), { target: { value: 'ŞİFRE' } })
  fireEvent.click(screen.getByRole('button', { name: 'Add' }))

  expect(screen.queryByText('şifre')).toBeNull()
  expect(screen.queryByRole('button', { name: '+ api_key' })).toBeNull()
})

// the two look the same on the chips, and the server matches them as one
it('does not add a name that differs only in how a letter is composed', async () => {
  vi.mocked(getRedactionSettings).mockResolvedValue({ properties: ['\u015fifre', '\u00edd'], enabled: true })
  renderCard()
  const input = await screen.findByLabelText('Property name to redact')
  for (const typed of ['s\u0327ifre', 'S\u0327\u0130FRE', 'S\u0327I\u0307FRE', '\u0130\u0301d']) {
    fireEvent.change(input, { target: { value: typed } })
    fireEvent.click(screen.getByRole('button', { name: 'Add' }))
    expect(screen.getByRole('alert')).toBeTruthy()
  }
  expect(screen.getAllByRole('listitem')).toHaveLength(2)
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
  // once: the save reads the list too, and that read answers
  vi.mocked(getRedactionSettings).mockImplementationOnce(() => new Promise((resolve) => {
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

/** Another admin saved this list after the card read its own. */
function savedElsewhere(properties: string[]) {
  vi.mocked(getRedactionSettings).mockResolvedValue({ properties, enabled: properties.length > 0 })
}

const press = (name: string) => fireEvent.click(screen.getByRole('button', { name }))

async function expectSent(properties: string[]) {
  await waitFor(() => expect(vi.mocked(saveRedactionSettings)).toHaveBeenCalledOnce())
  expect(vi.mocked(saveRedactionSettings)).toHaveBeenCalledWith(properties)
}

it('keeps a name another admin added when it saves', async () => {
  renderCard()
  await screen.findByText('password')
  press('+ token')
  savedElsewhere(['password', 'authorization'])
  press('Save')

  await expectSent(['password', 'authorization', 'token'])
  expect(await screen.findByText('authorization')).toBeDefined()
})

it('does not bring back a name another admin removed', async () => {
  renderCard()
  await screen.findByText('password')
  press('+ token')
  savedElsewhere([])
  press('Save')

  await expectSent(['token'])
})

it('removes only the name the reader removed', async () => {
  renderCard()
  await screen.findByText('password')
  press('Stop redacting password')
  savedElsewhere(['password', 'authorization'])
  press('Save')

  await expectSent(['authorization'])
})

it('accepts that another admin already made the same changes', async () => {
  renderCard()
  await screen.findByText('password')
  press('+ token')
  press('Stop redacting password')
  savedElsewhere(['token'])
  press('Save')

  await expectSent(['token'])
})

it('shows what another admin added next to the unsaved names', async () => {
  renderCard()
  await screen.findByText('password')
  press('+ token')
  savedElsewhere(['password', 'authorization'])
  await readAgain()

  expect(screen.getAllByRole('listitem').map((item) => item.textContent)).toEqual([
    'password✕', 'authorization✕', 'token✕',
  ])
})

it('does not count a name added and taken back as removed', async () => {
  renderCard()
  await screen.findByText('password')
  press('+ token')
  press('Stop redacting token')
  expect(screen.getByRole<HTMLButtonElement>('button', { name: 'Save' }).disabled).toBe(true)
  press('+ cookie')
  savedElsewhere(['password', 'token'])
  press('Save')

  await expectSent(['password', 'token', 'cookie'])
})

it('sends nothing and keeps the edits when the list cannot be read before saving', async () => {
  renderCard()
  await screen.findByText('password')
  press('+ token')
  vi.mocked(getRedactionSettings).mockRejectedValue(new Error('The database is locked.'))
  press('Save')

  await act(() => new Promise((resolve) => setTimeout(resolve, 50)))
  expect(vi.mocked(saveRedactionSettings)).not.toHaveBeenCalled()
  expect(screen.getByRole('alert').textContent).toContain('The database is locked.')
  expect(screen.queryByText('token')).not.toBeNull()
  expect(screen.getByRole<HTMLButtonElement>('button', { name: 'Save' }).disabled).toBe(false)
})

it('shows why the server refused the list and keeps the edits', async () => {
  vi.mocked(saveRedactionSettings).mockRejectedValueOnce(new Error('At most 50 names.'))
  renderCard()
  await screen.findByText('password')
  press('+ token')
  press('Save')

  expect((await screen.findByRole('alert')).textContent).toContain('At most 50 names.')
  expect(screen.queryByText('token')).not.toBeNull()
})

it('keeps a name added back while its removal was being saved', async () => {
  let finish = () => {}
  vi.mocked(saveRedactionSettings).mockImplementationOnce((properties) => new Promise((resolve) => {
    finish = () => resolve({ properties, enabled: false })
  }))
  renderCard()
  await screen.findByText('password')
  press('Stop redacting password')
  press('Save')
  await expectSent([])
  press('+ password')
  finish()

  const save = await screen.findByRole<HTMLButtonElement>('button', { name: 'Save' })
  expect(screen.queryByText('password')).not.toBeNull()
  expect(save.disabled).toBe(false)
})

const saveButton = () => screen.getByRole<HTMLButtonElement>('button', { name: 'Save' })

/** The server answers the next save with an error, or its answer is lost, once the test says so. */
function holdFailingSave() {
  let fail = () => {}
  vi.mocked(saveRedactionSettings).mockImplementationOnce(() => new Promise((_, reject) => {
    fail = () => reject(new Error('The server did not answer.'))
  }))
  return () => fail()
}

it('shows what the server stored when the answer to a save was lost', async () => {
  const fail = holdFailingSave()
  renderCard()
  await screen.findByText('password')
  press('Stop redacting password')
  press('Save')
  await expectSent([])
  savedElsewhere([]) // stored after all
  fail()
  await screen.findByText('The server did not answer.')
  expect(saveButton().disabled).toBe(true)

  press('+ password')
  expect(saveButton().disabled).toBe(false)
  expect(screen.queryByText('The server did not answer.')).not.toBeNull()
})

it('keeps a name added back while nobody knows whether its removal was stored', async () => {
  const fail = holdFailingSave()
  renderCard()
  await screen.findByText('password')
  press('Stop redacting password')
  press('Save')
  await expectSent([])
  vi.mocked(getRedactionSettings).mockRejectedValue(new Error('The database is locked.'))
  fail()
  await screen.findByText('The server did not answer.')
  press('+ password')
  expect(saveButton().disabled).toBe(false)

  // the next read says it was stored, so the name is still to be saved
  savedElsewhere([])
  await readAgain()
  expect(screen.queryByText('password')).not.toBeNull()
  expect(saveButton().disabled).toBe(false)
})

it('forgets a name taken back during a save that failed', async () => {
  const fail = holdFailingSave()
  renderCard()
  await screen.findByText('password')
  press('+ token')
  press('Save')
  await expectSent(['password', 'token'])
  press('Stop redacting token')
  fail()
  await screen.findByText('The server did not answer.')
  expect(saveButton().disabled).toBe(true)

  savedElsewhere(['password', 'token'])
  await readAgain()
  expect(screen.queryByText('token')).not.toBeNull()
})

it('forgets it at the next read when the one after the failure failed too', async () => {
  const fail = holdFailingSave()
  renderCard()
  await screen.findByText('password')
  press('+ token')
  press('Save')
  await expectSent(['password', 'token'])
  press('Stop redacting token')
  vi.mocked(getRedactionSettings).mockRejectedValue(new Error('The database is locked.'))
  fail()
  await screen.findByText('The server did not answer.')
  expect(saveButton().disabled).toBe(false)

  savedElsewhere(['password'])
  await readAgain()
  expect(saveButton().disabled).toBe(true)
  savedElsewhere(['password', 'token'])
  await readAgain()
  expect(screen.queryByText('token')).not.toBeNull()
})

it('keeps a name added back during a second save when an old list is read meanwhile', async () => {
  const failFirst = holdFailingSave()
  renderCard()
  await screen.findByText('password')
  press('Stop redacting password')
  press('Save')
  await expectSent([])
  vi.mocked(getRedactionSettings).mockRejectedValueOnce(new Error('The database is locked.'))
  failFirst()
  await screen.findByText('The server did not answer.')

  let finish = () => {}
  vi.mocked(saveRedactionSettings).mockImplementationOnce((properties) => new Promise((resolve) => {
    finish = () => resolve({ properties, enabled: false })
  }))
  press('Save')
  await waitFor(() => expect(vi.mocked(saveRedactionSettings)).toHaveBeenCalledTimes(2))
  press('+ password')
  await readAgain()
  finish()

  await screen.findByRole('button', { name: 'Save' })
  expect(screen.queryByText('password')).not.toBeNull()
  expect(saveButton().disabled).toBe(false)
})

function addName(name: string) {
  const input = screen.getByLabelText<HTMLInputElement>('Property name to redact')
  fireEvent.change(input, { target: { value: name } })
  fireEvent.click(screen.getByRole('button', { name: 'Add' }))
  return input
}

it('says which entry already covers a name, and keeps what was typed', async () => {
  vi.mocked(getRedactionSettings).mockResolvedValue({ properties: ['ap\u0131_key\u202e'], enabled: true })
  renderCard()
  await screen.findByText(/^ap\u0131_key/)
  const input = addName(' API_KEY\u202e ')

  expect(screen.getByRole('alert').textContent).toBe('Already on the list: ap\u0131_key\\u202e')
  expect(input.getAttribute('aria-describedby')).toBe(screen.getByRole('alert').id)
  expect(input.value).toBe(' API_KEY\u202e ')
})

it('takes the message away once the name is changed, or its entry removed', async () => {
  renderCard()
  await screen.findByText('password')
  const input = addName('PASSWORD')
  expect(screen.getByRole('alert').textContent).toBe('Already on the list: password')
  fireEvent.change(input, { target: { value: 'PASSWORD2' } })
  expect(screen.queryByRole('alert')).toBeNull()
  // typing it again is not yet asking for it
  fireEvent.change(input, { target: { value: 'PASSWORD' } })
  expect(screen.queryByRole('alert')).toBeNull()

  addName('PASSWORD')
  expect(screen.getByRole('alert')).toBeDefined()
  fireEvent.click(screen.getByRole('button', { name: 'Stop redacting password' }))
  expect(screen.queryByRole('alert')).toBeNull()
})

// shown as plain "shoesize", it would claim to mask a property that is stored in clear
it('spells out an invisible character in a stored name, and can remove that name', async () => {
  vi.mocked(getRedactionSettings).mockResolvedValue({ properties: ['shoe\u200bsize', 'token'], enabled: true })
  renderCard()
  await screen.findByText('token')
  expect(screen.getAllByRole('listitem').map((item) => item.textContent)).toEqual(['shoe\\u200bsize✕', 'token✕'])

  press('Stop redacting shoe\\u200bsize')
  press('Save')
  await expectSent(['token'])
})

it.each([
  ['\ufe0f', '\\ufe0f'],
  ['\u3164', '\\u3164'],
  ['\u00a0', '\\u00a0'],
  ['\u2800', '\\u2800'],
  ['\u{e0100}', '\\udb40\\udd00'],
])('spells out every character the server refuses as unseen (%#)', async (unseen, spelledOut) => {
  vi.mocked(getRedactionSettings).mockResolvedValue({ properties: [`shoe${unseen}size`, 'caf\u0065\u0301 size'], enabled: true })
  renderCard()
  await screen.findAllByRole('listitem')
  expect(screen.getAllByRole('listitem').map((item) => item.textContent)).toEqual([
    `shoe${spelledOut}size✕`, 'caf\u0065\u0301 size✕',
  ])
})
