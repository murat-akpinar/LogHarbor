// @vitest-environment jsdom
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { act, cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { LanguageProvider } from '../../i18n'
import type { LdapCertificate, LdapServerTest, LdapSettings, LdapTestResult } from '../../types'
import { forgetLoaded } from '../../hooks/useAuth'
import { LdapCard } from './LdapCard'

vi.mock('../../hooks/useAuth', async (original) => ({
  ...(await original<typeof import('../../hooks/useAuth')>()),
  useIsAdmin: () => true,
}))

const SETTINGS: LdapSettings = {
  enabled: true,
  host: 'dc01.corp.example',
  spareHosts: [],
  port: 636,
  security: 'ldaps',
  baseDn: 'dc=corp,dc=example',
  upnSuffix: 'corp.example',
  userDnPattern: '',
  adminGroup: 'logharbor-admin',
  viewerGroup: 'logharbor-viewer',
  nestedGroups: false,
  allowInvalidCertificate: false,
}
const ROOT: LdapCertificate = {
  subject: 'CN=Corp Root CA, O=Corp',
  issuer: 'CN=Corp Root CA, O=Corp',
  notBefore: '2020-01-01T00:00:00Z',
  notAfter: '2099-06-15T12:00:00Z',
  sha256: 'A1'.repeat(32),
}
const EXPIRED: LdapCertificate = {
  ...ROOT,
  subject: 'CN=Old Issuing CA',
  notAfter: '2021-06-15T12:00:00Z',
  sha256: 'B2'.repeat(32),
}

const CERTIFICATE = '/api/settings/ldap/certificate'
const TEST = '/api/settings/ldap/test'

interface Call {
  method: string
  path: string
  body: BodyInit | null | undefined
}

const SIGNED_IN_RESULT: LdapTestResult = {
  bound: true, succeeded: true, role: 'admin', groups: [], groupsOmitted: 0, nestedGroupsProblem: null,
  detail: null, certificateVerified: true,
}

/** What the server answers, by "METHOD path"; a test replaces the entries it is about. */
let answers: Record<string, () => Response | Promise<Response>>
let calls: Call[]
const confirmed = vi.fn<(message?: string) => boolean>()

const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status })
const callsTo = (method: string, path: string) =>
  calls.filter((call) => call.method === method && call.path === path)

beforeEach(() => {
  calls = []
  answers = {
    'GET /api/settings/ldap': () => json(SETTINGS),
    'PUT /api/settings/ldap': () => json(SETTINGS),
    [`GET ${CERTIFICATE}`]: () => json({ certificates: [] }),
    [`PUT ${CERTIFICATE}`]: () => json({ certificates: [ROOT] }),
    [`DELETE ${CERTIFICATE}`]: () => new Response(null, { status: 204 }),
    [`POST ${TEST}`]: () => json(SIGNED_IN_RESULT),
  }
  vi.stubGlobal('fetch', vi.fn(async (path: string, init?: RequestInit) => {
    const method = init?.method ?? 'GET'
    calls.push({ method, path, body: init?.body })
    return answers[`${method} ${path}`]()
  }))
  confirmed.mockReset().mockReturnValue(true)
  vi.stubGlobal('confirm', confirmed)
  localStorage.setItem('logharbor-lang', 'en')
})

afterEach(() => {
  cleanup()
  vi.unstubAllGlobals()
  localStorage.clear()
})

function mountCard() {
  const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  render(
    <QueryClientProvider client={queryClient}>
      <LanguageProvider>
        <LdapCard />
      </LanguageProvider>
    </QueryClientProvider>,
  )
  return queryClient
}

async function renderCard() {
  const queryClient = mountCard()
  await screen.findByLabelText('Server')
  return queryClient
}

const button = (name: string) => screen.getByRole<HTMLButtonElement>('button', { name })
const fileInput = () => screen.getByLabelText<HTMLInputElement>('Choose CA certificate')

function choose(content = 'abc', name = 'corp-root.cer'): File {
  const file = new File([content], name)
  fireEvent.change(fileInput(), { target: { files: [file] } })
  return file
}

async function runTest(): Promise<Record<string, unknown>> {
  fireEvent.change(screen.getByLabelText('Username'), { target: { value: 'jdoe' } })
  fireEvent.change(screen.getByLabelText('Password'), { target: { value: 'not-a-real-password' } })
  fireEvent.click(button('Test'))
  await waitFor(() => expect(callsTo('POST', TEST)).toHaveLength(1))
  return JSON.parse(String(callsTo('POST', TEST)[0].body)) as Record<string, unknown>
}

it('ties the certificate hint to the Server field, and drops it when nothing is encrypted', async () => {
  await renderCard()
  const describedBy = () => {
    const id = screen.getByLabelText('Server').getAttribute('aria-describedby')
    return id && document.getElementById(id)?.textContent
  }

  expect(describedBy()).toMatch(/must be in the directory's certificate/)
  fireEvent.change(screen.getByLabelText('Connection'), { target: { value: 'none' } })
  expect(describedBy()).toBeNull()
  expect(screen.queryByText(/must be in the directory's certificate/)).toBeNull()
})

it('shows what the server says about a refused Server value', async () => {
  answers['PUT /api/settings/ldap'] = () =>
    json({ title: 'One or more validation errors occurred.', errors: { host: ['Type one DNS name.'] } }, 400)
  await renderCard()
  fireEvent.click(button('Save directory settings'))

  expect(await screen.findByText('Type one DNS name.')).toBeDefined()
})

it('shows every stored certificate and says in words which one has expired', async () => {
  answers[`GET ${CERTIFICATE}`] = () => json({ certificates: [ROOT, EXPIRED] })
  await renderCard()

  const root = (await screen.findByText(ROOT.subject)).closest('li')
  expect(root?.textContent).toMatch(/Expires on 6\/15\/2099/)
  expect(root?.textContent).toContain(ROOT.sha256)

  const expired = screen.getByText(EXPIRED.subject).closest('li')
  expect(expired?.textContent).toMatch(/Expired on 6\/15\/2021/)
  expect(expired?.textContent).toContain(EXPIRED.sha256)
})

it('says so when none is stored, and offers nothing to delete', async () => {
  await renderCard()

  expect(await screen.findByText('No CA certificate is stored.')).toBeDefined()
  expect(screen.queryByRole('button', { name: 'Delete CA certificate' })).toBeNull()
})

it('stores a chosen file only when Upload is pressed, as the raw file', async () => {
  await renderCard()
  const file = choose()

  expect(screen.getByText(/corp-root\.cer is not uploaded yet/)).toBeDefined()
  expect(callsTo('PUT', CERTIFICATE)).toHaveLength(0)

  fireEvent.click(button('Upload'))
  expect(await screen.findByText(ROOT.subject)).toBeDefined()
  expect(callsTo('PUT', CERTIFICATE).map((call) => call.body)).toEqual([file])
  expect(screen.queryByText(/is not uploaded yet/)).toBeNull()
  expect(screen.getByText('Uploaded. The next sign-in uses it.')).toBeDefined()
})

it('tries the chosen file in Test before it is uploaded', async () => {
  await renderCard()
  choose('abc')

  expect((await runTest()).certificate).toBe('YWJj')
  expect(callsTo('PUT', CERTIFICATE)).toHaveLength(0)
})

// left out, the server would quietly test with the stored certificate instead
it('sends an empty file to Test as an empty file', async () => {
  await renderCard()
  choose('')

  expect((await runTest()).certificate).toBe('')
})

it('tests with the stored certificate once the choice is taken back', async () => {
  await renderCard()
  choose()
  fireEvent.click(button('Cancel'))

  expect(screen.queryByText(/is not uploaded yet/)).toBeNull()
  expect(await runTest()).not.toHaveProperty('certificate')
})

it('keeps the chosen file, still not uploaded, when the directory settings are saved', async () => {
  await renderCard()
  choose()
  fireEvent.click(button('Save directory settings'))

  expect(await screen.findByText('Saved')).toBeDefined()
  expect(callsTo('PUT', CERTIFICATE)).toHaveLength(0)
  expect(screen.getByText(/corp-root\.cer is not uploaded yet/)).toBeDefined()
})

it('shows why the server refused the file, until another one is chosen', async () => {
  answers[`PUT ${CERTIFICATE}`] = () =>
    json({ title: 'One or more validation errors occurred.', errors: { certificate: ['The file is empty.'] } }, 400)
  await renderCard()
  choose('')
  fireEvent.click(button('Upload'))

  expect((await screen.findByRole('alert')).textContent).toBe('The file is empty.')
  expect(screen.getByText(/corp-root\.cer is not uploaded yet/)).toBeDefined()

  choose('fixed')
  await waitFor(() => expect(screen.queryByRole('alert')).toBeNull())
})

it('does not take a file over 64 KB, and Test does not use it', async () => {
  await renderCard()
  choose('x'.repeat(64 * 1024 + 1), 'bundle.pem')

  expect(screen.getByRole('alert').textContent).toContain('bundle.pem is larger than 64 KB')
  expect(screen.queryByRole('button', { name: 'Upload' })).toBeNull()
  expect(await runTest()).not.toHaveProperty('certificate')
})

it('takes a file of exactly 64 KB', async () => {
  await renderCard()
  choose('x'.repeat(64 * 1024))

  expect(button('Upload').disabled).toBe(false)
})

it('cannot be sent twice while an upload is running', async () => {
  let finish = (_response: Response) => {}
  answers[`PUT ${CERTIFICATE}`] = () => new Promise((resolve) => { finish = resolve })
  await renderCard()
  choose()
  fireEvent.click(button('Upload'))

  const busy = await screen.findByRole<HTMLButtonElement>('button', { name: 'Uploading…' })
  expect(busy.disabled).toBe(true)
  expect(fileInput().disabled).toBe(true)
  fireEvent.click(busy)
  expect(callsTo('PUT', CERTIFICATE)).toHaveLength(1)

  finish(json({ certificates: [ROOT] }))
  expect(await screen.findByText(ROOT.subject)).toBeDefined()
})

it('deletes only after a confirmation that names the consequence', async () => {
  answers[`GET ${CERTIFICATE}`] = () => json({ certificates: [ROOT] })
  await renderCard()
  await screen.findByText(ROOT.subject)

  confirmed.mockReturnValue(false)
  fireEvent.click(button('Delete CA certificate'))
  expect(confirmed.mock.calls[0][0]).toContain('sign-in over LDAPS or StartTLS stops working')
  expect(callsTo('DELETE', CERTIFICATE)).toHaveLength(0)

  confirmed.mockReturnValue(true)
  fireEvent.click(button('Delete CA certificate'))
  expect(await screen.findByText('No CA certificate is stored.')).toBeDefined()
  expect(callsTo('DELETE', CERTIFICATE)).toHaveLength(1)
})

it('says why a delete failed and keeps showing the certificate', async () => {
  answers[`GET ${CERTIFICATE}`] = () => json({ certificates: [ROOT] })
  answers[`DELETE ${CERTIFICATE}`] = () => json({ detail: 'The database is read-only.' }, 500)
  await renderCard()
  await screen.findByText(ROOT.subject)
  fireEvent.click(button('Delete CA certificate'))

  expect((await screen.findByRole('alert')).textContent).toBe('The database is read-only.')
  expect(screen.getByText(ROOT.subject)).toBeDefined()
})

const damaged = () => json({
  title: 'The stored CA certificate cannot be read',
  detail: 'Directory sign-in is refused until it is uploaded again or deleted.',
}, 500)

it('can delete a stored certificate that cannot be read', async () => {
  answers[`GET ${CERTIFICATE}`] = damaged
  await renderCard()
  expect(await screen.findByText(/refused until it is uploaded again or deleted/)).toBeDefined()

  fireEvent.click(button('Delete CA certificate'))
  expect(await screen.findByText('No CA certificate is stored.')).toBeDefined()
  expect(screen.queryByRole('alert')).toBeNull()
})

it('can replace a stored certificate that cannot be read', async () => {
  answers[`GET ${CERTIFICATE}`] = damaged
  await renderCard()
  await screen.findByRole('alert')
  choose()
  fireEvent.click(button('Upload'))

  expect(await screen.findByText(ROOT.subject)).toBeDefined()
  expect(screen.queryByRole('alert')).toBeNull()
})

it('leaves the certificate out of a connection without encryption', async () => {
  await renderCard()
  choose()
  fireEvent.change(screen.getByLabelText('Connection'), { target: { value: 'none' } })

  expect(fileInput().disabled).toBe(true)
  expect(button('Upload').disabled).toBe(true)
  expect(screen.queryByText(/is not uploaded yet/)).toBeNull()
  expect(await runTest()).not.toHaveProperty('certificate')
})

const SIGNED_IN = 'Signed in. This account would be a admin.'

const inputChanges: [string, () => void][] = [
  ['a file is chosen', () => void choose()],
  ['a setting changes', () => fireEvent.change(screen.getByLabelText('Server'), { target: { value: 'dc02' } })],
  ['the connection changes', () => fireEvent.change(screen.getByLabelText('Connection'), { target: { value: 'starttls' } })],
  ['the username changes', () => fireEvent.change(screen.getByLabelText('Username'), { target: { value: 'other' } })],
  ['the password changes', () => fireEvent.change(screen.getByLabelText('Password'), { target: { value: 'other' } })],
  ['the stored certificate is deleted', () => fireEvent.click(button('Delete CA certificate'))],
]

it.each(inputChanges)('takes the Test result away when %s', async (_name, change) => {
  answers[`GET ${CERTIFICATE}`] = () => json({ certificates: [ROOT] })
  await renderCard()
  await screen.findByText(ROOT.subject)
  await runTest()
  await screen.findByText(SIGNED_IN)

  change()
  await waitFor(() => expect(screen.queryByText(SIGNED_IN)).toBeNull())
})

it.each<[string, Partial<LdapTestResult>, RegExp]>([
  ['a success', {}, /^Signed in/],
  ['an accepted password without a role', { succeeded: false, role: null }, /^The password was accepted/],
])('warns beside %s when the certificate was not checked', async (_name, result, message) => {
  answers[`POST ${TEST}`] = () => json({ ...SIGNED_IN_RESULT, ...result, certificateVerified: false })
  await renderCard()
  await runTest()

  await screen.findByText(message)
  const warning = screen.getByText(/certificate was not checked/).textContent
  expect(warning).toContain('Turn off “Accept an untrusted certificate”')
  expect(warning).toContain('restart the server once')
})

it('has no such warning when the certificate was checked', async () => {
  await renderCard()
  await runTest()

  await screen.findByText(SIGNED_IN)
  expect(screen.queryByText(/certificate was not checked/)).toBeNull()
})

it('has no such warning beside a failure, which proves nothing anyway', async () => {
  answers[`POST ${TEST}`] = () => json({
    bound: false, succeeded: false, role: null, groups: [], detail: 'LDAP error 81', certificateVerified: false,
  })
  await renderCard()
  await runTest()

  await screen.findByText('LDAP error 81')
  expect(screen.queryByText(/certificate was not checked/)).toBeNull()
})

it('leaves a connection without encryption to the warning it already has', async () => {
  answers[`POST ${TEST}`] = () => json({ ...SIGNED_IN_RESULT, certificateVerified: false })
  await renderCard()
  fireEvent.change(screen.getByLabelText('Connection'), { target: { value: 'none' } })
  await runTest()

  await screen.findByText(SIGNED_IN)
  expect(screen.getByText(/Passwords cross the network in the clear/)).toBeDefined()
  expect(screen.queryByText(/certificate was not checked/)).toBeNull()
})

it('says how many groups were left out, and nothing when none were', async () => {
  const groups = ['cn=a,dc=corp', 'cn=b,dc=corp']
  answers[`POST ${TEST}`] = () => json({ ...SIGNED_IN_RESULT, groups, groupsOmitted: 203 })
  await renderCard()
  await runTest()
  expect(await screen.findByText(/^203 more not shown/)).toBeDefined()

  answers[`POST ${TEST}`] = () => json({ ...SIGNED_IN_RESULT, groups })
  fireEvent.click(button('Test'))
  await waitFor(() => expect(screen.queryByText(/more not shown/)).toBeNull())
  expect(await screen.findByText('cn=b,dc=corp')).toBeDefined()
})

it('warns with the reason when nested groups could not all be read, and not otherwise', async () => {
  answers[`POST ${TEST}`] = () => json({ ...SIGNED_IN_RESULT, nestedGroupsProblem: 'LDAP result 50' })
  await renderCard()
  await runTest()
  const warning = await screen.findByText(/^Not all nested groups could be read/)
  expect(warning.textContent).toContain('LDAP result 50')

  answers[`POST ${TEST}`] = () => json(SIGNED_IN_RESULT)
  fireEvent.click(button('Test'))
  await waitFor(() => expect(screen.queryByText(/nested groups could be read/)).toBeNull())
  expect(await screen.findByText(SIGNED_IN)).toBeDefined()
})

it('takes a Test error away when a file is chosen', async () => {
  answers[`POST ${TEST}`] = () => json({ detail: 'Port out of range.' }, 400)
  await renderCard()
  await runTest()
  await screen.findByText('Port out of range.')

  choose()
  expect(screen.queryByText('Port out of range.')).toBeNull()
})

it('drops the answer of a Test whose inputs changed while it ran, and can test again', async () => {
  const finish: ((response: Response) => void)[] = []
  answers[`POST ${TEST}`] = () => new Promise((resolve) => finish.push(resolve))
  await renderCard()
  await runTest()
  choose()

  expect(button('Test').disabled).toBe(false)
  finish[0](json({ bound: true, succeeded: true, role: 'admin', groups: [], detail: null }))
  await new Promise((resolve) => setTimeout(resolve, 20)) // the late answer has arrived
  expect(screen.queryByText(SIGNED_IN)).toBeNull()

  fireEvent.click(button('Test'))
  await waitFor(() => expect(finish).toHaveLength(2))
  finish[1](json({ bound: false, succeeded: false, role: null, groups: [], detail: 'LDAP error 81' }))
  expect(await screen.findByText('LDAP error 81')).toBeDefined()
})

it('keeps the Test result when the tested settings are saved', async () => {
  await renderCard()
  await runTest()
  await screen.findByText(SIGNED_IN)
  fireEvent.click(button('Save directory settings'))

  await screen.findByText('Saved')
  expect(screen.getByText(SIGNED_IN)).toBeDefined()
})

it('shows a file name without characters that reorder the text, and cuts a long one', async () => {
  await renderCard()
  choose('abc', `corp\u202Egnp.cer${'x'.repeat(200)}`)
  const unsaved = screen.getByText(/is not uploaded yet/).textContent ?? ''
  expect(unsaved).toContain(`corpgnp.cer${'x'.repeat(89)} is not`)

  choose('x'.repeat(64 * 1024 + 1), 'big\u202Emep.cer')
  expect(screen.getByRole('alert').textContent).toContain('bigmep.cer is larger')
})

it('asks before an upload replaces what is stored, and keeps the file when that is declined', async () => {
  answers[`GET ${CERTIFICATE}`] = () => json({ certificates: [EXPIRED] })
  await renderCard()
  await screen.findByText(EXPIRED.subject)
  choose()

  confirmed.mockReturnValue(false)
  fireEvent.click(button('Upload'))
  expect(confirmed.mock.calls[0]?.[0]).toContain('no longer be trusted')
  expect(callsTo('PUT', CERTIFICATE)).toHaveLength(0)
  expect(screen.getByText(/corp-root\.cer is not uploaded yet/)).toBeDefined()

  confirmed.mockReturnValue(true)
  fireEvent.click(button('Upload'))
  expect(await screen.findByText(ROOT.subject)).toBeDefined()
})

it('asks before an upload replaces a stored certificate that cannot be read', async () => {
  answers[`GET ${CERTIFICATE}`] = damaged
  await renderCard()
  await screen.findByRole('alert')
  choose()
  confirmed.mockReturnValue(false)
  fireEvent.click(button('Upload'))

  expect(confirmed).toHaveBeenCalledTimes(1)
  expect(callsTo('PUT', CERTIFICATE)).toHaveLength(0)
})

it('does not ask before the first upload', async () => {
  await renderCard()
  await screen.findByText('No CA certificate is stored.')
  choose()
  fireEvent.click(button('Upload'))

  await screen.findByText(ROOT.subject)
  expect(confirmed).not.toHaveBeenCalled()
})

it('shows why a delete failed after a file that was too large', async () => {
  answers[`GET ${CERTIFICATE}`] = () => json({ certificates: [ROOT] })
  answers[`DELETE ${CERTIFICATE}`] = () => json({ detail: 'The database is read-only.' }, 500)
  await renderCard()
  await screen.findByText(ROOT.subject)
  choose('x'.repeat(64 * 1024 + 1))
  fireEvent.click(button('Delete CA certificate'))

  await waitFor(() => expect(screen.getByRole('alert').textContent).toBe('The database is read-only.'))
})

const SETTINGS_PATH = '/api/settings/ldap'
const serverField = () => screen.queryByLabelText<HTMLInputElement>('Server')
const typeServer = (host: string) => fireEvent.change(serverField()!, { target: { value: host } })
const refuseSettings = () => json({ detail: 'The database is locked.' }, 500)
const settled = () => act(() => new Promise((resolve) => setTimeout(resolve, 50)))

/** What React Query does when the reader comes back to the tab. */
async function readAgain() {
  const before = callsTo('GET', SETTINGS_PATH).length
  act(() => { window.dispatchEvent(new Event('visibilitychange')) })
  await waitFor(() => expect(callsTo('GET', SETTINGS_PATH)).toHaveLength(before + 1))
  await settled()
}

// the save went through; an error in its place reads as if it had not
it('shows what the save answered when nothing can be read after it', async () => {
  await renderCard()
  typeServer(' dc02.corp.example ')
  answers[`GET ${SETTINGS_PATH}`] = refuseSettings
  // the server trims what it stores
  answers[`PUT ${SETTINGS_PATH}`] = () => json({ ...SETTINGS, host: 'dc02.corp.example' })
  fireEvent.click(button('Save directory settings'))
  await waitFor(() => expect(callsTo('PUT', SETTINGS_PATH)).toHaveLength(1))
  await settled()

  expect(screen.queryByText('The database is locked.')).toBeNull()
  expect(serverField()?.value).toBe('dc02.corp.example')
  expect(screen.getByText('Saved')).toBeDefined()
})

it('keeps what was typed when the directory settings cannot be read again, and after a retry', async () => {
  await renderCard()
  typeServer('dc02.corp.example')
  answers[`GET ${SETTINGS_PATH}`] = refuseSettings
  await readAgain()
  expect(screen.getByRole('alert').textContent).toContain('The database is locked.')
  expect(serverField()?.value).toBe('dc02.corp.example')

  // somebody else changed them meanwhile
  answers[`GET ${SETTINGS_PATH}`] = () => json({ ...SETTINGS, host: 'dc03.corp.example' })
  fireEvent.click(button('Try again'))
  await waitFor(() => expect(screen.queryByRole('alert')).toBeNull())
  expect(serverField()?.value).toBe('dc02.corp.example')
})

it('offers a retry when the directory settings were never read', async () => {
  answers[`GET ${SETTINGS_PATH}`] = refuseSettings
  mountCard()
  await screen.findByText('The database is locked.')
  expect(serverField()).toBeNull()

  answers[`GET ${SETTINGS_PATH}`] = () => json(SETTINGS)
  fireEvent.click(button('Try again'))
  await waitFor(() => expect(serverField()?.value).toBe(SETTINGS.host))
})

it('keeps saved directory settings when a read from before the save answers after it', async () => {
  await renderCard()
  typeServer('dc02.corp.example')
  let finish = (_response: Response) => {}
  answers[`GET ${SETTINGS_PATH}`] = () => new Promise((resolve) => { finish = resolve })
  await readAgain()
  answers[`PUT ${SETTINGS_PATH}`] = () => json({ ...SETTINGS, host: 'dc02.corp.example' })
  fireEvent.click(button('Save directory settings'))
  await screen.findByText('Saved')
  finish(json(SETTINGS))
  await settled()

  expect(serverField()?.value).toBe('dc02.corp.example')
})

const adminGroup = () => screen.getByLabelText<HTMLInputElement>('Admin group')
const viewerGroup = () => screen.getByLabelText<HTMLInputElement>('Viewer group')

// saving sends every field: an old value of one nobody touched here would undo somebody else's change
it('shows and saves the latest value of every field that was not edited', async () => {
  await renderCard()
  typeServer('dc02.corp.example')
  const changed = { ...SETTINGS, enabled: false, adminGroup: '' }
  answers[`GET ${SETTINGS_PATH}`] = () => json(changed)
  await readAgain()
  expect(adminGroup().value).toBe('')
  expect(serverField()?.value).toBe('dc02.corp.example')

  fireEvent.click(button('Save directory settings'))
  await waitFor(() => expect(callsTo('PUT', SETTINGS_PATH)).toHaveLength(1))
  expect(JSON.parse(String(callsTo('PUT', SETTINGS_PATH)[0].body))).toEqual({ ...changed, host: 'dc02.corp.example' })
})

it('keeps only what was typed while the save was on its way', async () => {
  let finish = (_response: Response) => {}
  answers[`PUT ${SETTINGS_PATH}`] = () => new Promise((resolve) => { finish = resolve })
  await renderCard()
  typeServer('dc02.corp.example')
  fireEvent.change(viewerGroup(), { target: { value: 'readers' } })
  fireEvent.click(button('Save directory settings'))
  await waitFor(() => expect(callsTo('PUT', SETTINGS_PATH)).toHaveLength(1))
  typeServer('dc03.corp.example') // edited again
  fireEvent.change(adminGroup(), { target: { value: 'owners' } }) // edited for the first time
  const saved = { ...SETTINGS, host: 'dc02.corp.example', viewerGroup: 'readers' }
  finish(json(saved))
  await settled()
  expect(serverField()?.value).toBe('dc03.corp.example')
  expect(adminGroup().value).toBe('owners')
  expect(viewerGroup().value).toBe('readers')

  // the viewer group was saved, so it follows the server again
  answers[`GET ${SETTINGS_PATH}`] = () => json({ ...saved, viewerGroup: 'everyone' })
  await readAgain()
  expect(viewerGroup().value).toBe('everyone')
  expect(serverField()?.value).toBe('dc03.corp.example')
  expect(adminGroup().value).toBe('owners')
})

it('does not say Saved while something typed is not', async () => {
  await renderCard()
  fireEvent.click(button('Save directory settings'))
  await screen.findByText('Saved')

  typeServer('dc02.corp.example')
  expect(screen.queryByText('Saved')).toBeNull()
})

// the server keeps both from a viewer, who may be the next to sign in on this tab
it.each<[string, string, unknown, () => void]>([
  ['directory settings', 'PUT /api/settings/ldap', SETTINGS, () => {
    fireEvent.change(screen.getByLabelText('Server'), { target: { value: 'dc02.corp.example' } })
    fireEvent.click(button('Save directory settings'))
  }],
  ['CA certificate', `PUT ${CERTIFICATE}`, { certificates: [ROOT] }, () => {
    choose()
    fireEvent.click(button('Upload'))
  }],
])('does not keep saved %s that are answered after the account has changed', async (_, request, saved, send) => {
  let answer = () => {}
  answers[request] = () => new Promise((resolve) => { answer = () => resolve(json(saved)) })
  const client = await renderCard()
  await screen.findByText('No CA certificate is stored.')
  send()
  const [method, path] = request.split(' ')
  await waitFor(() => expect(callsTo(method, path)).toHaveLength(1))

  cleanup()
  forgetLoaded(client)
  answer()
  await new Promise((resolve) => setTimeout(resolve, 20))
  expect(client.getQueryCache().getAll().map((query) => query.state.data)).toEqual([])
})

// --- several servers ---

const spareField = (name: 'Second' | 'Third') => screen.getByLabelText<HTMLInputElement>(new RegExp(`^${name} server`))
const type = (field: HTMLElement, value: string) => fireEvent.change(field, { target: { value } })
const savedBody = () => JSON.parse(String(callsTo('PUT', SETTINGS_PATH)[0].body)) as LdapSettings

it('saves what is typed into the second and third server, and shows the answer with the gap closed', async () => {
  await renderCard()
  type(spareField('Third'), 'dc03.corp.example')
  answers[`PUT ${SETTINGS_PATH}`] = () => json({ ...SETTINGS, spareHosts: ['dc03.corp.example'] })
  fireEvent.click(button('Save directory settings'))

  await screen.findByText('Saved')
  expect(savedBody()).toEqual({ ...SETTINGS, spareHosts: ['', 'dc03.corp.example'] })
  expect(spareField('Second').value).toBe('dc03.corp.example')
  expect(spareField('Third').value).toBe('')
})

it('says when a further server is used, and about its certificate only while there is one', async () => {
  await renderCard()
  const hint = () => document.getElementById(spareField('Second').getAttribute('aria-describedby') ?? '')?.textContent
  expect(hint()).toMatch(/One server is enough.*cannot be reached.*certificate/)
  fireEvent.change(screen.getByLabelText('Connection'), { target: { value: 'none' } })
  expect(hint()).toMatch(/One server is enough/)
  expect(hint()).not.toMatch(/certificate/)
})

it('names every server in the summary', async () => {
  answers[`GET ${SETTINGS_PATH}`] = () => json({ ...SETTINGS, spareHosts: ['dc02.corp.example'] })
  await renderCard()
  expect(screen.getByText(/via dc01\.corp\.example:636, dc02\.corp\.example:636\./)).toBeDefined()
})

it.each([
  ['a save', `PUT ${SETTINGS_PATH}`, () => fireEvent.click(button('Save directory settings'))],
  ['a test', `POST ${TEST}`, () => void runTest()],
])('ties the error of %s to the field it is about, until a server is edited', async (_name, request, send) => {
  answers[request] = () => json({
    title: 'One or more validation errors occurred.',
    errors: { 'spareHosts[1]': ['This server is already in a field above.'], baseDn: ['A base DN is required.'] },
  }, 400)
  await renderCard()
  type(spareField('Third'), 'dc01.corp.example')
  send()

  const error = await screen.findByText('This server is already in a field above.')
  expect(spareField('Third').getAttribute('aria-invalid')).toBe('true')
  expect(spareField('Third').getAttribute('aria-describedby')?.split(' ')).toContain(error.id)
  expect(spareField('Second').getAttribute('aria-invalid')).toBeNull()
  // beside the button, which may be far from the field
  expect(screen.getByText('Check the server fields above. A base DN is required.')).toBeDefined()

  type(spareField('Third'), 'dc03.corp.example')
  expect(screen.queryByText('This server is already in a field above.')).toBeNull()
  expect(spareField('Third').getAttribute('aria-invalid')).toBeNull()
})

it('shows what each server said, and why one was not sent the password', async () => {
  const failed = { ...SIGNED_IN_RESULT, bound: false, succeeded: false, role: null, certificateVerified: false }
  const servers: LdapServerTest[] = [
    { ...failed, host: 'dc01', detail: 'LDAP error 81', passwordWithheld: false },
    { ...failed, host: 'dc02', detail: 'rejected the credentials', passwordWithheld: false },
    { ...failed, host: 'dc03', detail: 'not sent', passwordWithheld: true },
  ]
  answers[`POST ${TEST}`] = () => json({ ...servers[1], servers })
  await renderCard()
  await runTest()

  const block = async (host: string) => (await screen.findByRole('listitem', { name: host })).textContent
  expect(await block('dc01')).toContain('LDAP error 81')
  expect(await block('dc02')).toContain('rejected the credentials')
  const withheld = await block('dc03')
  expect(withheld).toMatch(/The server is ready\. The password was not sent/)
  expect(withheld).toMatch(/certificate was not checked/)
  expect(withheld).not.toContain('refused the sign-in')
  expect(screen.getAllByText('rejected the credentials')).toHaveLength(1)
})
