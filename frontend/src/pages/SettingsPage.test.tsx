// @vitest-environment jsdom
import { afterEach, expect, it, vi } from 'vitest'
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router-dom'
import { LanguageProvider } from '../i18n'
import { getArchiveSettings, saveArchiveSettings } from '../api/archive'
import { getApiKeys, revokeApiKey } from '../api/settings'
import { SettingsPage } from './SettingsPage'

vi.mock('../api/settings', async (original) => ({
  ...(await original<typeof import('../api/settings')>()),
  getApiKeys: vi.fn(async () => [{ id: 3, title: 'billing\n-app', createdAt: '2026-08-07T09:00:00.0000000Z', isActive: true }]),
  revokeApiKey: vi.fn(async () => undefined),
}))

const SAVED_ARCHIVE = { compressAfterDays: 7, hydrationKeepDays: 1, retentionDays: 365, maxDatabaseBytes: 1_048_576_000 }
const archive = vi.hoisted(() => ({ saved: {} as Record<string, number> }))

vi.mock('../api/archive', async (original) => ({
  ...(await original<typeof import('../api/archive')>()),
  getArchiveSettings: vi.fn(async () => archive.saved),
  getArchiveSegments: vi.fn(async () => []),
  getStorageForecast: vi.fn(() => new Promise(() => {})),
  saveArchiveSettings: vi.fn(async (settings: unknown) => settings),
}))

const auth = vi.hoisted(() => ({ status: undefined as Record<string, unknown> | undefined }))

vi.mock('../hooks/useAuth', () => ({
  useAuthStatus: () => ({ data: auth.status }),
  useIsAdmin: () => true,
  useLogout: () => ({ mutate: vi.fn() }),
}))

vi.mock('../hooks/useHealth', () => ({ HEALTH_POLL_MS: 30_000, useHealth: () => ({ data: undefined, error: null }) }))

afterEach(() => {
  cleanup()
  auth.status = undefined
  localStorage.clear()
  vi.unstubAllGlobals()
  vi.restoreAllMocks()
  vi.clearAllMocks()
})

// the server refuses a second backup while one runs; as a plain link, a double click would
// replace the page with that refusal's JSON
it('downloads the backup instead of navigating to it', () => {
  localStorage.setItem('logharbor-lang', 'en')
  render(
    <QueryClientProvider client={new QueryClient()}>
      <LanguageProvider>
        <MemoryRouter>
          <SettingsPage />
        </MemoryRouter>
      </LanguageProvider>
    </QueryClientProvider>,
  )

  const link = screen.getByRole('link', { name: 'Download backup' })

  expect(link.getAttribute('href')).toBe('/api/admin/backup')
  expect(link.hasAttribute('download')).toBe(true)
})

// a revoked key cannot be turned on again, and everything sending with it is refused from then on
it('revokes an API key only after a confirmation that names it', async () => {
  const confirmed = vi.fn<(message?: string) => boolean>().mockReturnValue(false)
  vi.stubGlobal('confirm', confirmed)
  localStorage.setItem('logharbor-lang', 'en')
  render(
    <QueryClientProvider client={new QueryClient()}>
      <LanguageProvider>
        <MemoryRouter initialEntries={['/settings?tab=ingestion']}>
          <SettingsPage />
        </MemoryRouter>
      </LanguageProvider>
    </QueryClientProvider>,
  )
  const button = await screen.findByRole('button', { name: 'Revoke' })

  fireEvent.click(button)
  expect(confirmed).toHaveBeenCalledTimes(1)
  expect(confirmed.mock.calls[0][0]).toContain('Revoke this API key?')
  expect(confirmed.mock.calls[0][0]).toMatch(/\n\nbilling-app$/)
  // the mutation reaches the api a tick later, so give a wrong call the time to show up
  await new Promise((resolve) => setTimeout(resolve, 20))
  expect(vi.mocked(revokeApiKey)).not.toHaveBeenCalled()

  confirmed.mockReturnValue(true)
  fireEvent.click(button)
  await waitFor(() => expect(vi.mocked(revokeApiKey)).toHaveBeenCalledWith(3))
})

// a key that leaked and is believed to be revoked goes on working
it('says so when a key could not be revoked', async () => {
  vi.stubGlobal('confirm', () => true)
  vi.mocked(revokeApiKey).mockRejectedValueOnce(new Error('the database is read-only'))
  localStorage.setItem('logharbor-lang', 'en')
  render(
    <QueryClientProvider client={new QueryClient()}>
      <LanguageProvider>
        <MemoryRouter initialEntries={['/settings?tab=ingestion']}>
          <SettingsPage />
        </MemoryRouter>
      </LanguageProvider>
    </QueryClientProvider>,
  )
  fireEvent.click(await screen.findByRole('button', { name: 'Revoke' }))

  expect(await screen.findByText('the database is read-only')).toBeDefined()
})

// a turned-around name could pass for another key or account on the screen that revokes them
it('shows key names and the signed-in account without hidden or direction characters', async () => {
  auth.status = { authRequired: true, username: 'ad\u202Emin\u0007', role: 'admin' }
  vi.mocked(getApiKeys).mockResolvedValueOnce([
    { id: 4, title: 'check\u202Eout\u0007', createdAt: '2026-08-07T09:00:00.0000000Z', isActive: true },
  ])
  localStorage.setItem('logharbor-lang', 'en')
  render(
    <QueryClientProvider client={new QueryClient()}>
      <LanguageProvider>
        <MemoryRouter initialEntries={['/settings?tab=ingestion']}>
          <SettingsPage />
        </MemoryRouter>
      </LanguageProvider>
    </QueryClientProvider>,
  )
  await screen.findByRole('button', { name: 'Revoke' })

  expect(screen.getAllByRole('cell')[0].textContent).toBe('checkout')
  expect(screen.getByText(/^Signed in as/).textContent).toBe('Signed in as admin (admin)')
})

const RETENTION = /^Delete archives older than/
const CEILING = /^Database size ceiling/
const COMPRESSION = /^Compress events older than/

/** Opens the storage tab on the given stored settings, types the values and presses Save. */
async function saveArchiveForm(
  answer: boolean,
  values: [label: RegExp, value: string][],
  stored: Partial<typeof SAVED_ARCHIVE> = {},
  beforeSave: () => void = () => {},
) {
  archive.saved = { ...SAVED_ARCHIVE, ...stored }
  const confirmed = vi.fn<(message?: string) => boolean>().mockReturnValue(answer)
  vi.stubGlobal('confirm', confirmed)
  localStorage.setItem('logharbor-lang', 'en')
  render(
    <QueryClientProvider client={new QueryClient()}>
      <LanguageProvider>
        <MemoryRouter initialEntries={['/settings?tab=storage']}>
          <SettingsPage />
        </MemoryRouter>
      </LanguageProvider>
    </QueryClientProvider>,
  )
  await waitFor(() => expect(screen.getByLabelText<HTMLInputElement>(RETENTION).value)
    .toBe(String(archive.saved.retentionDays)))
  for (const [label, value] of values) {
    fireEvent.change(screen.getByLabelText(label), { target: { value } })
  }
  beforeSave()
  fireEvent.click(screen.getByRole('button', { name: 'Save archive settings' }))
  // the mutation reaches the api a tick later, so give a wrong call the time to show up
  await new Promise((resolve) => setTimeout(resolve, 20))
  return confirmed
}

// the next maintenance pass deletes what the new value no longer covers, and nothing brings it back
it('does not shorten retention when the confirmation is refused, and keeps what was typed', async () => {
  const confirmed = await saveArchiveForm(false, [[RETENTION, '30']])

  expect(confirmed).toHaveBeenCalledTimes(1)
  expect(confirmed.mock.calls[0][0]).toContain('older than 30 days')
  expect(confirmed.mock.calls[0][0]).toContain('365 days')
  expect(confirmed.mock.calls[0][0]).not.toContain('MB')
  expect(vi.mocked(saveArchiveSettings)).not.toHaveBeenCalled()
  expect(screen.getByLabelText<HTMLInputElement>(RETENTION).value).toBe('30')
  expect(screen.queryByText('Saved')).toBeNull()
})

it('shortens retention once confirmed', async () => {
  const confirmed = await saveArchiveForm(true, [[RETENTION, '30']])

  expect(confirmed).toHaveBeenCalledTimes(1)
  expect(vi.mocked(saveArchiveSettings).mock.calls[0][0]).toEqual({ ...SAVED_ARCHIVE, retentionDays: 30 })
})

it('asks before lowering the database size ceiling', async () => {
  const confirmed = await saveArchiveForm(false, [[CEILING, '500']])

  expect(confirmed).toHaveBeenCalledTimes(1)
  expect(confirmed.mock.calls[0][0]).toContain('500 MB')
  expect(confirmed.mock.calls[0][0]).not.toContain('older than')
  expect(vi.mocked(saveArchiveSettings)).not.toHaveBeenCalled()
})

// 0 is "no ceiling", so any number after it is a reduction although it is larger
it('asks before turning the database size ceiling on', async () => {
  const confirmed = await saveArchiveForm(false, [[CEILING, '5000']], { maxDatabaseBytes: 0 })

  expect(confirmed).toHaveBeenCalledTimes(1)
  expect(vi.mocked(saveArchiveSettings)).not.toHaveBeenCalled()
})

// set through the API or appsettings, a ceiling need not be a whole number of MB
it('keeps a ceiling that was only rounded for display, and does not ask about it', async () => {
  const confirmed = await saveArchiveForm(false, [], { maxDatabaseBytes: 1_048_900_000 })

  expect(confirmed).not.toHaveBeenCalled()
  expect(vi.mocked(saveArchiveSettings).mock.calls[0][0]).toEqual({ ...SAVED_ARCHIVE, maxDatabaseBytes: 1_048_900_000 })
})

// over the ceiling a day that is due is archived first; one that is not due is deleted instead
it.each([['turned off', '0'], ['cleared', ''], ['delayed', '300']])(
  'asks when compression is %s while a ceiling is set',
  async (_, days) => {
    const confirmed = await saveArchiveForm(false, [[COMPRESSION, days]])

    expect(confirmed).toHaveBeenCalledTimes(1)
    expect(confirmed.mock.calls[0][0]).toContain('instead of archived')
    expect(vi.mocked(saveArchiveSettings)).not.toHaveBeenCalled()
  },
)

it('does not ask about compression when there is no ceiling', async () => {
  const confirmed = await saveArchiveForm(false, [[COMPRESSION, '0']], { maxDatabaseBytes: 0 })

  expect(confirmed).not.toHaveBeenCalled()
  expect(vi.mocked(saveArchiveSettings)).toHaveBeenCalledTimes(1)
})

it('compares with what the server holds now, not with what the page loaded', async () => {
  const confirmed = await saveArchiveForm(false, [[RETENTION, '400']], {}, () => {
    archive.saved = { ...SAVED_ARCHIVE, retentionDays: 900 }
  })

  expect(confirmed).toHaveBeenCalledTimes(1)
  expect(confirmed.mock.calls[0][0]).toContain('900 days')
  expect(vi.mocked(saveArchiveSettings)).not.toHaveBeenCalled()
})

// saving sends every field, so a page opened before someone else's change would undo it
it.each([['longer', 900], ['shorter', 30]])(
  'keeps a %s retention set by someone else meanwhile, and does not ask about it',
  async (_, retentionDays) => {
    const confirmed = await saveArchiveForm(true, [[/^Keep extracted/, '3']], {}, () => {
      archive.saved = { ...SAVED_ARCHIVE, retentionDays }
    })

    expect(vi.mocked(saveArchiveSettings).mock.calls[0]?.[0])
      .toEqual({ ...SAVED_ARCHIVE, hydrationKeepDays: 3, retentionDays })
    expect(confirmed).not.toHaveBeenCalled()
  },
)

it('asks about the values it sends, someone else\'s new ceiling included', async () => {
  const confirmed = await saveArchiveForm(true, [[COMPRESSION, '300']], { maxDatabaseBytes: 0 }, () => {
    archive.saved = { ...SAVED_ARCHIVE }
  })

  expect(confirmed).toHaveBeenCalledTimes(1)
  expect(confirmed.mock.calls[0][0]).toContain('instead of archived')
  expect(vi.mocked(saveArchiveSettings).mock.calls[0]?.[0]).toEqual({ ...SAVED_ARCHIVE, compressAfterDays: 300 })
})

it('keeps a value typed while the save was running', async () => {
  let answer = () => {}
  vi.mocked(saveArchiveSettings).mockImplementationOnce((sent) => new Promise((resolve) => {
    answer = () => resolve(sent)
  }))
  await saveArchiveForm(true, [[RETENTION, '400']])
  fireEvent.change(screen.getByLabelText(RETENTION), { target: { value: '500' } })
  answer()

  await waitFor(() => expect(screen.getByRole<HTMLButtonElement>('button', { name: 'Save archive settings' }).disabled).toBe(false))
  expect(screen.queryByText('Saved')).toBeNull()
  expect(screen.getByLabelText<HTMLInputElement>(RETENTION).value).toBe('500')
})

it('says saved only until the next edit', async () => {
  await saveArchiveForm(true, [[RETENTION, '400']])
  await screen.findByText('Saved')

  fireEvent.change(screen.getByLabelText(RETENTION), { target: { value: '500' } })
  expect(screen.queryByText('Saved')).toBeNull()
})

/** Shortens retention to 30 days; someone else saves `theirs` while the first question is open. */
async function changeDuringQuestion(theirs: Partial<typeof SAVED_ARCHIVE>, secondAnswer: boolean) {
  return saveArchiveForm(true, [[RETENTION, '30']], {}, () => {
    vi.mocked(window.confirm)
      .mockImplementationOnce(() => {
        archive.saved = { ...SAVED_ARCHIVE, ...theirs }
        return true
      })
      .mockReturnValueOnce(secondAnswer)
  })
}

it('asks again when the stored settings changed the question while it was open', async () => {
  const confirmed = await changeDuringQuestion({ retentionDays: 900, hydrationKeepDays: 3 }, true)

  expect(confirmed).toHaveBeenCalledTimes(2)
  expect(confirmed.mock.calls[1][0]).toContain('900 days')
  expect(vi.mocked(saveArchiveSettings).mock.calls).toEqual([[{ ...SAVED_ARCHIVE, hydrationKeepDays: 3, retentionDays: 30 }]])
})

it('sends nothing when the second question is refused', async () => {
  const confirmed = await changeDuringQuestion({ retentionDays: 900 }, false)

  expect(confirmed).toHaveBeenCalledTimes(2)
  expect(vi.mocked(saveArchiveSettings)).not.toHaveBeenCalled()
})

it('keeps a change made while the question was open, without asking the same again', async () => {
  const confirmed = await changeDuringQuestion({ hydrationKeepDays: 3 }, false)

  expect(confirmed).toHaveBeenCalledTimes(1)
  expect(vi.mocked(saveArchiveSettings).mock.calls).toEqual([[{ ...SAVED_ARCHIVE, hydrationKeepDays: 3, retentionDays: 30 }]])
})

it('saves nothing when the current settings cannot be read', async () => {
  await saveArchiveForm(true, [[RETENTION, '30']], {}, () => {
    vi.mocked(getArchiveSettings).mockRejectedValueOnce(new Error('server unreachable'))
  })

  expect(vi.mocked(saveArchiveSettings)).not.toHaveBeenCalled()
  expect(screen.getByText('server unreachable')).toBeTruthy()
})

// appsettings is not validated, and the server reads any ceiling that is not above 0 as off
it('treats a negative stored ceiling as off when one is turned on', async () => {
  const confirmed = await saveArchiveForm(false, [[CEILING, '5000']], { maxDatabaseBytes: -1 })

  expect(confirmed).toHaveBeenCalledTimes(1)
  expect(vi.mocked(saveArchiveSettings)).not.toHaveBeenCalled()
})

it('sends a negative stored ceiling back as 0, which the server accepts', async () => {
  await saveArchiveForm(false, [], { maxDatabaseBytes: -1 })

  expect(vi.mocked(saveArchiveSettings).mock.calls[0][0]).toEqual({ ...SAVED_ARCHIVE, maxDatabaseBytes: 0 })
})

// maintenance stands still on such a ceiling, and the server refuses it when it comes back
it.each([
  ['1 KB', 1024, 0],
  ['one byte under 64 MB', 67_108_863, 67_108_864],
])('sends an untouched ceiling of %s as the megabytes the form shows', async (_, stored, sent) => {
  await saveArchiveForm(true, [], { maxDatabaseBytes: stored })

  expect(vi.mocked(saveArchiveSettings).mock.calls[0]?.[0]).toEqual({ ...SAVED_ARCHIVE, maxDatabaseBytes: sent })
})

it('shows and sends a large negative ceiling as 0', async () => {
  await saveArchiveForm(true, [], { maxDatabaseBytes: -5_242_880 })

  expect(vi.mocked(saveArchiveSettings).mock.calls[0]?.[0]).toEqual({ ...SAVED_ARCHIVE, maxDatabaseBytes: 0 })
})

// the server deletes nothing while a stored value is invalid, so any valid save starts it again
it.each<[string, Partial<typeof SAVED_ARCHIVE>, [RegExp, string][]]>([
  ['retention of 0', { retentionDays: 0 }, [[RETENTION, '365']]],
  ['retention of -1', { retentionDays: -1 }, [[RETENTION, '365']]],
  ['extraction time of 0', { hydrationKeepDays: 0 }, [[/^Keep extracted/, '1']]],
  ['compression delay of -1', { compressAfterDays: -1 }, [[COMPRESSION, '7']]],
  ['ceiling under 64 MB', { maxDatabaseBytes: 1024 }, [[CEILING, '0']]],
  // what the server answers for a row that is not valid JSON
  ['row that cannot be read', { compressAfterDays: 0, hydrationKeepDays: 0, retentionDays: 0, maxDatabaseBytes: 0 },
    [[COMPRESSION, '7'], [/^Keep extracted/, '1'], [RETENTION, '365']]],
])('asks before repairing a stored %s, and says that nothing is deleted now', async (_, stored, values) => {
  const confirmed = await saveArchiveForm(false, values, stored)

  const question = String(confirmed.mock.calls[0]?.[0])
  expect(question).toContain('older than 365 days')
  expect(question).toContain('nothing was deleted')
  expect(question).not.toContain('kept for')
  expect(vi.mocked(saveArchiveSettings)).not.toHaveBeenCalled()
})

it('names a real ceiling that replaces one under 64 MB', async () => {
  const confirmed = await saveArchiveForm(false, [[CEILING, '5000']], { maxDatabaseBytes: 50_000_000 })

  expect(confirmed.mock.calls[0]?.[0]).toContain('5000 MB')
  expect(vi.mocked(saveArchiveSettings)).not.toHaveBeenCalled()
})

it('asks once, naming both, when retention and the ceiling are lowered together', async () => {
  const confirmed = await saveArchiveForm(false, [[RETENTION, '30'], [CEILING, '500']])

  expect(confirmed).toHaveBeenCalledTimes(1)
  expect(confirmed.mock.calls[0][0]).toContain('older than 30 days')
  expect(confirmed.mock.calls[0][0]).toContain('500 MB')
})

it.each<[string, [RegExp, string][]]>([
  ['nothing changed', []],
  ['both were raised', [[RETENTION, '400'], [CEILING, '2000']]],
  ['the ceiling was turned off', [[CEILING, '0']]],
  ['only compression was brought forward', [[COMPRESSION, '3']]],
])('saves archive settings without asking when %s', async (_, values) => {
  const confirmed = await saveArchiveForm(false, values)

  expect(confirmed).not.toHaveBeenCalled()
  expect(vi.mocked(saveArchiveSettings)).toHaveBeenCalledTimes(1)
})

/** Opens the page on a server that gives this answer to the question whether a backup can start. */
async function askForBackup(answer: () => Response) {
  const fetched = vi.fn<(url: string) => Promise<Response>>(async () => answer())
  vi.stubGlobal('fetch', fetched)
  const downloads: string[] = []
  vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(function (this: HTMLAnchorElement) {
    downloads.push(`${this.getAttribute('href')} ${this.hasAttribute('download')}`)
  })
  localStorage.setItem('logharbor-lang', 'en')
  render(
    <QueryClientProvider client={new QueryClient()}>
      <LanguageProvider>
        <MemoryRouter><SettingsPage /></MemoryRouter>
      </LanguageProvider>
    </QueryClientProvider>,
  )
  const isLeftToTheBrowser = fireEvent.click(screen.getByRole('link', { name: 'Download backup' }))
  expect(isLeftToTheBrowser).toBe(false)
  await waitFor(() => expect(fetched).toHaveBeenCalledTimes(1))
  expect(fetched.mock.calls[0][0]).toBe('/api/admin/backup/check')
  return downloads
}

// the browser says nothing useful about a download that the server refuses
it('says on the page why a backup cannot start', async () => {
  const detail = 'Another backup is being prepared or downloaded.'
  const downloads = await askForBackup(() => Response.json({ detail }, { status: 409 }))
  expect(await screen.findByText(detail)).toBeDefined()
  expect(downloads).toEqual([])
})

// a backup can be many GB, so the page must never hold it
it('leaves a backup that can start to the browser', async () => {
  const downloads = await askForBackup(() => Response.json({ canStart: true }))
  await waitFor(() => expect(downloads).toEqual(['/api/admin/backup true']))
})
