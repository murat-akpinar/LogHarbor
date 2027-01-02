// @vitest-environment jsdom
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { api, shouldRetry } from './client'
import { validateFilter } from './events'
import { en } from '../i18n/en'

let clock: AbortController

beforeEach(() => {
  clock = new AbortController()
  vi.spyOn(AbortSignal, 'timeout').mockReturnValue(clock.signal)
  localStorage.setItem('logharbor-lang', 'en')
})

afterEach(() => {
  vi.restoreAllMocks()
  vi.unstubAllGlobals()
  localStorage.clear()
})

const timeUp = () => clock.abort(new DOMException('signal timed out', 'TimeoutError'))

/** A server that never answers: like the real fetch, it settles only when its signal aborts. */
function silentServer() {
  vi.stubGlobal('fetch', vi.fn((_path: string, init?: RequestInit) => new Promise((_resolve, reject) => {
    init?.signal?.addEventListener('abort', () => reject(init.signal?.reason))
  })))
}

const failureOf = (request: Promise<unknown>): Promise<unknown> =>
  Promise.race([
    request.then(() => 'answered', (error: unknown) => error),
    new Promise((resolve) => setTimeout(() => resolve('still waiting'), 50)),
  ])

it('gives up on a server that does not answer, after 30 seconds', async () => {
  silentServer()
  const failure = failureOf(api.post('/api/query/validate', { filter: 'a = 1' }))
  timeUp()

  expect(await failure).toMatchObject({ message: 'No answer from the server in 30 seconds.' })
  expect(AbortSignal.timeout).toHaveBeenCalledWith(30_000)
})

it('gives up when the answer starts but its body never ends', async () => {
  vi.stubGlobal('fetch', vi.fn(async (_path: string, init?: RequestInit) => ({
    ok: true,
    status: 200,
    json: () => new Promise((_resolve, reject) => {
      init?.signal?.addEventListener('abort', () => reject(init.signal?.reason))
    }),
  })))
  const failure = failureOf(api.get('/api/events'))
  await new Promise((resolve) => setTimeout(resolve, 0)) // the headers are in, the body is being read
  timeUp()

  expect(await failure).toMatchObject({ message: 'No answer from the server in 30 seconds.' })
})

it('says so in the language of the page', async () => {
  localStorage.setItem('logharbor-lang', 'tr')
  silentServer()
  const failure = failureOf(api.get('/api/events'))
  timeUp()

  expect(await failure).toMatchObject({ message: 'Sunucu 30 saniye içinde yanıt vermedi.' })
})

// the browser's own text for it is English in every browser, and different in each
it.each([
  ['en', 'The server could not be reached.'],
  ['tr', 'Sunucuya ulaşılamadı.'],
])('says in the language of the page (%s) that the server could not be reached', async (lang, message) => {
  localStorage.setItem('logharbor-lang', lang)
  vi.stubGlobal('fetch', vi.fn(async () => { throw new TypeError('NetworkError when attempting to fetch resource.') }))
  const failure = await failureOf(api.post('/api/signals', {}))

  expect(failure).toMatchObject({ message })
  expect(shouldRetry(0, failure as Error)).toBe(true)
})

it('says the same when the connection drops in the middle of an answer', async () => {
  const body = new ReadableStream({ start: (stream) => stream.error(new TypeError('network error')) })
  vi.stubGlobal('fetch', vi.fn(async () => new Response(body)))

  expect(await failureOf(api.get('/api/events'))).toMatchObject({ message: 'The server could not be reached.' })
})

it('gives the status in the language of the page when the answer holds no reason', async () => {
  localStorage.setItem('logharbor-lang', 'tr')
  vi.stubGlobal('fetch', vi.fn(async () => new Response('{"status":"degraded"}', { status: 503 })))

  expect(await failureOf(api.get('/healthz'))).toMatchObject({ message: 'İstek başarısız oldu: 503' })
})

it('leaves other failures as they are', async () => {
  vi.stubGlobal('fetch', vi.fn(async () => new Response('{"detail":"Bad filter"}', { status: 400 })))
  expect(await failureOf(api.get('/api/events'))).toMatchObject({ message: 'Bad filter' })
})

// the title of every one of these is "One or more validation errors occurred."
it('says what the server found wrong, each reason once', async () => {
  vi.stubGlobal('fetch', vi.fn(async () => new Response(JSON.stringify({
    title: 'One or more validation errors occurred.',
    errors: { upnSuffix: ['Set one of the two.'], userDnPattern: ['Set one of the two.'], port: ['Out of range.'] },
  }), { status: 400 })))

  expect(await failureOf(api.get('/api/events'))).toMatchObject({ message: 'Set one of the two. Out of range.' })
})

// three more tries at 30 seconds each would keep a panel on "Loading" for two minutes
it('does not ask a silent server again by itself, but still retries other failures three times', async () => {
  silentServer()
  const failure = failureOf(api.get('/api/events'))
  timeUp()

  expect(shouldRetry(0, await failure as Error)).toBe(false)
  expect(shouldRetry(2, new Error('Request failed: 500'))).toBe(true)
  expect(shouldRetry(3, new Error('Request failed: 500'))).toBe(false)
})

// the same answer three more times would keep the sign-in form away for seven seconds
it('does not ask again when the session has ended', async () => {
  vi.stubGlobal('fetch', vi.fn(async () => new Response('{"title":"Authentication required"}', { status: 401 })))
  const failure = await failureOf(api.get('/api/events'))

  expect(failure).toMatchObject({ message: 'Authentication required' })
  expect(shouldRetry(0, failure as Error)).toBe(false)
})

// Events asks again every 10 seconds with a new window; three retries of the same refusal took
// seven of them, so the reason was on screen for a moment and then gone
it.each([
  [400, false],
  [404, false],
  [414, false],
  [408, true],
  [429, true],
  [500, true],
])('a %i answer is asked for again: %s', async (status, retried) => {
  vi.stubGlobal('fetch', vi.fn(async () => new Response('', { status })))
  const failure = await failureOf(api.get('/api/events'))

  expect(failure).toMatchObject({ message: `Request failed: ${status}` })
  expect(shouldRetry(0, failure as Error)).toBe(retried)
})

const answerOf = (body: unknown, status = 502) =>
  vi.stubGlobal('fetch', vi.fn(async () => new Response(JSON.stringify(body), { status })))

// what answers may be a proxy in between, and its text is as foreign as a log line
it('removes characters that hide or turn text from the reason', async () => {
  answerOf({ detail: 'Bad \u202egateway\u0000\u200b' })
  expect(await failureOf(api.get('/api/events'))).toMatchObject({ message: 'Bad gateway' })

  answerOf({ errors: { host: ['Out of\u202e range.'] } }, 400)
  expect(await failureOf(api.get('/api/events'))).toMatchObject({ message: 'Out of range.' })
})

it('cuts a reason that would fill the page, and shows that it did', async () => {
  answerOf({ title: 'x'.repeat(50_000) })
  const { message } = await failureOf(api.get('/api/events')) as Error

  expect(message.length).toBe(1001)
  expect(message.endsWith('x…')).toBe(true)
})

it.each([
  ['a detail with nothing to see in it', { detail: '\u200b', title: 'Bad gateway' }, 'Bad gateway'],
  ['a detail that is not text', { detail: [{ msg: 'no' }], title: 'Bad gateway' }, 'Bad gateway'],
  ['no readable reason at all', { detail: 7, errors: { a: [null] }, title: '' }, 'Request failed: 502'],
])('still says something for %s', async (_case, body, message) => {
  answerOf(body)
  expect(await failureOf(api.get('/api/events'))).toMatchObject({ message })
})

// a browser says it in English and quotes the start of the body
it.each([
  ['en', 'The answer of the server could not be read.'],
  ['tr', 'Sunucunun yanıtı okunamadı.'],
])('says in the language of the page (%s) that an answer is not JSON', async (lang, message) => {
  localStorage.setItem('logharbor-lang', lang)
  vi.stubGlobal('fetch', vi.fn(async () => new Response('\u202e<!DOCTYPE html>', { status: 200 })))

  expect(await failureOf(api.get('/api/events'))).toMatchObject({ message })
})

// undefined as the answer of a query makes React Query put a message of its own on the screen
it('says that the answer to a read is unreadable when it is an empty 204', async () => {
  vi.stubGlobal('fetch', vi.fn(async () => new Response(null, { status: 204 })))
  expect(await failureOf(api.get('/api/signals'))).toMatchObject({ message: en.common.unreadableAnswer })
  expect(await api.delete('/api/signals/1')).toBeUndefined()
})

// the reason comes with a 200, so it does not pass where the reasons of failures are cleaned
it('cleans and shortens what the filter check says', async () => {
  const error = `un\u202Eexpected ${'x'.repeat(2_000)}`
  vi.stubGlobal('fetch', vi.fn(async () => Response.json({ valid: false, error, position: 3 })))
  const result = await validateFilter('a = = 1')
  expect(result).toMatchObject({ valid: false, position: 3 })
  expect(result.error).toMatch(/^unexpected x+…$/)
  expect(result.error!.length).toBeLessThanOrEqual(1_001)
})
