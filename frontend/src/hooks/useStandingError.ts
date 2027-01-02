import { useRef, useState } from 'react'

interface Failure {
  search: object
  /** The window that failed first since the last answer. */
  window: string
  error: Error
}

/**
 * A rolling window is a new query every 10 seconds, and a new query knows of no error: its retries
 * outlast most of the window, and a request that times out after 30 seconds outlasts all of it. So
 * a failure belongs to the search, not to one window of it, and stands until an answer comes.
 *
 * `search` is what the reader asked for: the same object while only the window moves. `window` names
 * the one request on screen; pausing starts a new search but may keep that request.
 *
 * `failure` is the error of this search. `failedWindow` is set while anything has failed since the
 * last answer, for an earlier search too: older numbers must not fill in then.
 */
export function useStandingError(search: object, window: string) {
  const current = useRef({ search, window })
  current.current = { search, window }
  const answered = useRef<{ search: object | null; at: number }>({ search: null, at: 0 })
  const [failure, setFailure] = useState<Failure | null>(null)

  /** Sends the request of this window and remembers how it went. */
  async function watch<T>(request: () => Promise<T>): Promise<T> {
    const startedAt = Date.now()
    const isStillAsked = () => current.current.search === search || current.current.window === window
    try {
      const answer = await request()
      if (isStillAsked()) {
        answered.current = { search: current.current.search, at: Date.now() }
        setFailure(null)
      }
      return answer
    } catch (error) {
      const asked = current.current.search
      const isAnswered = answered.current.search === asked
      const isAfterAnswer = startedAt >= answered.current.at
      // an older window may time out after a newer one was answered; an answer to another search says
      // nothing about this one, and a failure of another search counts until this one is answered
      const isNews = isStillAsked() ? !isAnswered || isAfterAnswer : !isAnswered && isAfterAnswer
      if (isNews && error instanceof Error) {
        const failed = isStillAsked() ? asked : search
        setFailure((last) =>
          last && failed !== asked ? last : { search: failed, error, window: last?.window ?? window },
        )
      }
      throw error
    }
  }

  return {
    failure: failure?.search === search ? failure : null,
    failedWindow: failure?.window ?? null,
    watch,
  }
}
