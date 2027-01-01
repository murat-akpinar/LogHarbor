import { detectLang } from '../i18n/context'
import { en } from '../i18n/en'
import { tr } from '../i18n/tr'

// Longer than the slowest answer that is still one: an LDAP test waits up to 10 s per step.
const TIMEOUT_SECONDS = 30
const MAX_RETRIES = 3

/** The server took the request and never finished answering it. */
class RequestTimeoutError extends Error {}

/** The server read the request and will not serve it. Asked again, it says the same. */
class RefusedError extends Error {}

/** The session is gone: it ran out, or the account or its password changed. */
export class UnauthorizedError extends RefusedError {}

/** The two refusals that pass by themselves: too slow this time, too many for now. */
const PASSING_REFUSALS = [408, 429]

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

interface ProblemDetails {
  title?: string
  detail?: string
  /** What is wrong with each field of a refused request. Comes without a detail. */
  errors?: Record<string, string[]>
}

function problemMessage(problem: ProblemDetails | null): string | undefined {
  // one reason may be given for two fields
  const reasons = [...new Set(Object.values(problem?.errors ?? {}).flat())]
  return problem?.detail ?? (reasons.join(' ') || problem?.title)
}

async function request<T>(path: string, init?: RequestInit): Promise<T> {
  // covers reading the body too: the signal stays attached to the response
  const signal = AbortSignal.timeout(TIMEOUT_SECONDS * 1000)
  try {
    return await send<T>(path, { ...init, signal })
  } catch (error) {
    if (!signal.aborted) throw error
    // no component is at hand to ask for the language; this reads the choice they all follow
    const messages = detectLang() === 'tr' ? tr : en
    throw new RequestTimeoutError(messages.common.requestTimedOut(TIMEOUT_SECONDS), { cause: error })
  }
}

async function send<T>(path: string, init: RequestInit): Promise<T> {
  const response = await fetch(path, {
    ...init,
    headers: { 'Content-Type': 'application/json', ...init.headers },
  })
  if (!response.ok) {
    const problem: ProblemDetails | null = await response.json().catch(() => null)
    const message = problemMessage(problem) ?? `Request failed: ${response.status}`
    if (response.status !== 401) {
      const isRefusal = response.status < 500 && !PASSING_REFUSALS.includes(response.status)
      throw isRefusal ? new RefusedError(message) : new Error(message)
    }
    // not for the question itself: refused, it would be asked again without end
    if (path !== AUTH_STATUS) sessionEnded()
    throw new UnauthorizedError(message)
  }
  if (response.status === 204) {
    return undefined as T
  }
  return response.json() as Promise<T>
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
