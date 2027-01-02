// @vitest-environment jsdom
import { afterEach, expect, it, vi } from 'vitest'
import { act, cleanup, render, screen, waitFor } from '@testing-library/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { LanguageProvider } from '../../i18n'
import { HealthCard } from './HealthCard'

// what HealthEndpoints.cs answers to a signed-in reader
const OK = {
  status: 'ok', writable: true, roomForABatch: true, lastWriteFailure: null as string | null,
  eventCount: 1_284_503, dbSizeBytes: 5_368_709_120, freeDiskBytes: 71_940_702_208 as number | null,
}
const FULL_DISK = { ...OK, status: 'degraded', roomForABatch: false, freeDiskBytes: 3_145_728 }
const FAILED_AT = '2026-08-07T09:00:00.0000000Z'

afterEach(() => {
  cleanup()
  localStorage.clear()
  vi.unstubAllGlobals()
})

const answers = (body: unknown, status = 200) => () => Promise.resolve(Response.json(body, { status }))
const unreachable = () => Promise.reject(new TypeError('Failed to fetch'))

function renderCard(fetched: () => Promise<Response>, { retry = false, lang = 'en', client = undefined as QueryClient | undefined } = {}) {
  vi.stubGlobal('fetch', vi.fn(fetched))
  localStorage.setItem('logharbor-lang', lang)
  const queryClient = client ?? new QueryClient({ defaultOptions: { queries: { retry } } })
  const { container } = render(
    <QueryClientProvider client={queryClient}>
      <LanguageProvider><HealthCard /></LanguageProvider>
    </QueryClientProvider>,
  )
  return { queryClient, text: () => container.textContent ?? '', container }
}

it('says that a healthy server can store logs, and how much room is left', async () => {
  const { text } = renderCard(answers(OK))

  await waitFor(() => expect(text()).toContain('Healthy'))
  expect(text()).toContain('New events can be stored.')
  expect(text()).toContain('Free disk space67.0 GB')
  expect(text()).toContain('Database size5.0 GB')
  expect(text()).toContain('Events1,284,503')
  expect(text()).not.toContain('Last failed write')
})

it('says it in Turkish too', async () => {
  const { text } = renderCard(answers(OK), { lang: 'tr' })

  await waitFor(() => expect(text()).toContain('Sağlıklı'))
  expect(text()).toContain('Boş disk alanı67,0 GB')
})

it('claims nothing while the first answer is on its way', () => {
  const { text, container } = renderCard(() => new Promise(() => {}))

  expect(container.querySelectorAll('[data-skeleton]').length).toBeGreaterThan(0)
  expect(text()).not.toContain('Healthy')
  expect(text()).not.toContain('not reported')
})

// the 503 carries the numbers of this moment; the ones from before the disk filled would contradict it
it('shows what is wrong with a degraded server, and the numbers of that answer', async () => {
  const { text, queryClient } = renderCard(answers(OK))
  await waitFor(() => expect(text()).toContain('67.0 GB'))

  vi.stubGlobal('fetch', vi.fn(answers(FULL_DISK, 503)))
  await act(() => queryClient.refetchQueries())

  await waitFor(() => expect(text()).toContain('Problem'))
  expect(text()).toContain('The disk is too full to store new events.')
  expect(text()).toContain('Free disk space3.0 MB')
  expect(text()).not.toContain('Healthy')
  expect(screen.getByRole('alert')).toBeDefined()
})

it('shows the numbers of a degraded server also when that is its first answer', async () => {
  const { text } = renderCard(answers({ ...OK, status: 'degraded', writable: false }, 503))

  await waitFor(() => expect(text()).toContain('The server cannot write to its database.'))
  expect(text()).toContain('Events1,284,503')
})

// React Query tries three more times over seven seconds before it calls it an error
it('does not wait for the retries to say that the server is degraded', async () => {
  const { text } = renderCard(answers(FULL_DISK, 503), { retry: true })

  await waitFor(() => expect(text()).toContain('The disk is too full to store new events.'), { timeout: 900 })
})

it('keeps the last numbers of a server that stopped answering, but not its health', async () => {
  const { text, queryClient } = renderCard(answers(OK))
  await waitFor(() => expect(text()).toContain('Healthy'))

  vi.stubGlobal('fetch', vi.fn(unreachable))
  await act(() => queryClient.refetchQueries())

  await waitFor(() => expect(text()).toContain('Status could not be read'))
  expect(text()).toContain('The server could not be reached.')
  expect(text()).toContain('The figures are from the last answer')
  expect(text()).toContain('Free disk space67.0 GB')
  expect(text()).not.toContain('Healthy')
  expect(screen.getByRole('button', { name: 'Try again' })).toBeDefined()
})

it('does not call an old answer healthy', () => {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  client.setQueryData(['health'], OK, { updatedAt: Date.now() - 120_000 })
  const { text } = renderCard(() => new Promise(() => {}), { client })

  expect(text()).toContain('Status is out of date')
  expect(text()).toContain('Events1,284,503')
  expect(text()).not.toContain('Healthy')
})

it.each([['null', { ...OK, freeDiskBytes: null }], ['missing', { ...OK, freeDiskBytes: undefined }]])(
  'says that the free space is unknown when it is %s',
  async (_, body) => {
    const { text } = renderCard(answers(body))

    await waitFor(() => expect(text()).toContain('Healthy'))
    expect(text()).toContain('Free disk spacenot reported')
  },
)

it('shows a status it does not know as it came, and not as healthy', async () => {
  const { text } = renderCard(answers({ ...OK, status: 'read\u202Eonly' }))

  await waitFor(() => expect(text()).toContain('readonly'))
  expect(text()).toContain('does not know')
  expect(text()).not.toContain('Healthy')
  expect(text()).not.toContain('can be stored')
})

it('names the last failed write, also once the server is healthy again', async () => {
  const { text } = renderCard(answers({ ...OK, lastWriteFailure: FAILED_AT }))

  await waitFor(() => expect(text()).toContain('Healthy'))
  expect(text()).toContain(`Last failed write: ${new Date(FAILED_AT).toLocaleString('en')}`)
})

// what a proxy in between may answer with: JSON, but not LogHarbor's
it.each([
  ['a numeric status', { status: 200 }],
  ['a null status', { status: null }],
  ['null', null],
  ['a list', []],
])('says that the status could not be read when the answer is %s', async (_, body) => {
  const { text } = renderCard(answers(body))

  await waitFor(() => expect(text()).toContain('Status could not be read'))
  expect(text()).toContain("The answer of the server could not be read.")
  expect(text()).not.toContain('Healthy')
})

it.each([200, 503])('does not show text that came in place of a figure (%s)', async (httpStatus) => {
  const status = httpStatus === 200 ? 'ok' : 'degraded'
  const { text } = renderCard(answers({ ...OK, status, eventCount: '\u202Eevil', lastWriteFailure: 'evil' }, httpStatus))

  await waitFor(() => expect(text()).toContain(httpStatus === 200 ? 'Healthy' : 'Problem'))
  expect(text()).toContain('Events—')
  expect(text()).not.toContain('evil')
  expect(text()).not.toContain('Invalid Date')
})

it('does not call a failed answer healthy, whatever its body says', async () => {
  const { text } = renderCard(answers(OK, 503))

  await waitFor(() => expect(text()).toContain('Status could not be read'))
  expect(text()).not.toContain('Healthy')
})

// an ended session gets the verdict without the figures (HealthEndpoints.cs)
it('dates the old figures, and gives no old reason, when a degraded answer brings none', async () => {
  const { text, queryClient } = renderCard(answers({ ...OK, lastWriteFailure: FAILED_AT }))
  await waitFor(() => expect(text()).toContain('Healthy'))

  vi.stubGlobal('fetch', vi.fn(answers({ status: 'degraded' }, 503)))
  await act(() => queryClient.refetchQueries())

  await waitFor(() => expect(text()).toContain('Problem'))
  expect(text()).toContain('The figures are from the last answer')
  expect(text()).toContain('Free disk space67.0 GB')
  expect(text()).not.toContain('recently failed to store events')
})
