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
 * `search` is what the reader asked for: the same object while only the window moves.
 */
export function useStandingError(search: object) {
  const currentSearch = useRef(search)
  currentSearch.current = search
  const answeredAt = useRef(0)
  const [failure, setFailure] = useState<Failure | null>(null)

  /** Sends the request of one window and remembers how it went. */
  async function watch<T>(window: string, request: () => Promise<T>): Promise<T> {
    const startedAt = Date.now()
    try {
      const answer = await request()
      if (currentSearch.current === search) {
        answeredAt.current = Date.now()
        setFailure(null)
      }
      return answer
    } catch (error) {
      // an older window may time out after a newer one was answered
      const isNews = currentSearch.current === search && startedAt >= answeredAt.current
      if (isNews && error instanceof Error) {
        setFailure((last) => ({ search, error, window: last?.search === search ? last.window : window }))
      }
      throw error
    }
  }

  return { failure: failure?.search === search ? failure : null, watch }
}
