import { detectLang } from '../i18n/context'
import { en } from '../i18n/en'
import { tr } from '../i18n/tr'
import { visibleReason } from '../lib/visibleText'

// Longer than the slowest answer that is still one: an LDAP test of three servers takes up to 24 s.
const TIMEOUT_SECONDS = 30
const MAX_RETRIES = 3

/** The server took the request and never finished answering it. */
class RequestTimeoutError extends Error {}

/** The server read the request and will not serve it. Asked again, it says the same. */
class RefusedError extends Error {}

/** The session is gone: it ran out, or the account or its password changed. */
export class UnauthorizedError extends RefusedError {}

/** Too many for now. It passes by itself, so asking again is fine. */
export class RateLimitedError extends Error {}

const TOO_MANY_REQUESTS = 429

/** The two refusals that pass by themselves: too slow this time, too many for now. */
const PASSING_REFUSALS = [408, TOO_MANY_REQUESTS]

const AUTH_STATUS = '/api/auth/status'
let sessionEnded = () => {}

/** Who to tell when a request finds no session. Here and not in React Query's caches, because some
 * callers (a typed filter, the suggestions) ask without it. */
export function onSessionEnded(tell: () => void) {
  sessionEnded = tell
}

/** React Query's default of three retries, except after a timeout, where each one would add
 * another full wait before the page could say that anything is wrong, and after a refusal, where
 * each one only keeps the reason, or the sign-in form, away. */
export function shouldRetry(failureCount: number, error: Error): boolean {
  const isFinal = error instanceof RequestTimeoutError || error instanceof RefusedError
  return !isFinal && failureCount < MAX_RETRIES
}

/** Unknown, not string: a proxy in between may answer with JSON of its own. */
interface ProblemDetails {
  title?: unknown
  detail?: unknown
  /** What is wrong with each field of a refused request. Comes without a detail. */
  errors?: Record<string, unknown>
}

function problemMessage(problem: ProblemDetails | null): string {
  // one reason may be given for two fields
  const reasons = new Set(Object.values(problem?.errors ?? {}).flat().map(visibleReason).filter(Boolean))
  return visibleReason(problem?.detail) || visibleReason([...reasons].join(' ')) || visibleReason(problem?.title)
}

/** What is wrong with each field of a refused request, by the server's name for the field. */
export function fieldErrors(error: Error | null): Record<string, string> {
  const problem = error?.cause as ProblemDetails | null | undefined
  return Object.fromEntries(
    Object.entries(problem?.errors ?? {}).map(([field, reasons]) =>
      [field, [reasons].flat().map(visibleReason).filter(Boolean).join(' ')]),
  )
}

/** No component is at hand to ask for the language; this reads the choice they all follow. */
export const messages = () => (detectLang() === 'tr' ? tr : en).common

/** A browser says it in English and each in its own words. */
const unreachable = (cause: unknown) => new Error(messages().serverUnreachable, { cause })

async function request<T>(path: string, init?: RequestInit): Promise<T> {
  // covers reading the body too: the signal stays attached to the response
  const signal = AbortSignal.timeout(TIMEOUT_SECONDS * 1000)
  try {
    return await send<T>(path, { ...init, signal })
  } catch (error) {
    if (!signal.aborted) throw error
    throw new RequestTimeoutError(messages().requestTimedOut(TIMEOUT_SECONDS), { cause: error })
  }
}

async function send<T>(path: string, init: RequestInit): Promise<T> {
  const response = await fetch(path, {
    ...init,
    headers: { 'Content-Type': 'application/json', ...init.headers },
  }).catch((cause: unknown) => {
    throw unreachable(cause)
  })
  if (!response.ok) {
    const problem: ProblemDetails | null = await response.json().catch(() => null)
    const message = problemMessage(problem) || messages().requestFailed(response.status)
    if (response.status !== 401) {
      const isRefusal = response.status < 500 && !PASSING_REFUSALS.includes(response.status)
      // the answer travels along: /healthz says what is wrong in fields of its own
      if (isRefusal) throw new RefusedError(message, { cause: problem })
      const Passing = response.status === TOO_MANY_REQUESTS ? RateLimitedError : Error
      throw new Passing(message, { cause: problem })
    }
    // not for the question itself: refused, it would be asked again without end
    if (path !== AUTH_STATUS) sessionEnded()
    throw new UnauthorizedError(message)
  }
  if (response.status === 204) {
    // a read asks for something, and React Query has an error of its own for undefined
    if (!init.method) throw new Error(messages().unreadableAnswer)
    return undefined as T
  }
  return response.json().catch((cause: Error) => {
    // the connection was lost halfway; what cannot be parsed is a SyntaxError
    if (cause instanceof TypeError) throw unreachable(cause)
    throw new Error(messages().unreadableAnswer, { cause })
  }) as Promise<T>
}

export const api = {
  get: <T>(path: string): Promise<T> => request<T>(path),
  post: <T>(path: string, body: unknown): Promise<T> =>
    request<T>(path, { method: 'POST', body: JSON.stringify(body) }),
  put: <T>(path: string, body: unknown): Promise<T> =>
    request<T>(path, { method: 'PUT', body: JSON.stringify(body) }),
  putFile: <T>(path: string, file: File): Promise<T> =>
    request<T>(path, {
      method: 'PUT',
      body: file,
      headers: { 'Content-Type': 'application/octet-stream' },
    }),
  delete: <T>(path: string): Promise<T> => request<T>(path, { method: 'DELETE' }),
}
