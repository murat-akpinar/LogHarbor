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
 */
export function useStandingError(search: object, window: string) {
  const current = useRef({ search, window })
  current.current = { search, window }
  const answeredAt = useRef(0)
  const [failure, setFailure] = useState<Failure | null>(null)

  /** Sends the request of this window and remembers how it went. */
  async function watch<T>(request: () => Promise<T>): Promise<T> {
    const startedAt = Date.now()
    const isStillAsked = () => current.current.search === search || current.current.window === window
    try {
      const answer = await request()
      if (isStillAsked()) {
        answeredAt.current = Date.now()
        setFailure(null)
      }
      return answer
    } catch (error) {
      // an older window may time out after a newer one was answered
      const isNews = isStillAsked() && startedAt >= answeredAt.current
      if (isNews && error instanceof Error) {
        const asked = current.current.search
        setFailure((last) => ({ search: asked, error, window: last?.search === asked ? last.window : window }))
      }
      throw error
    }
  }

  return { failure: failure?.search === search ? failure : null, watch }
}
