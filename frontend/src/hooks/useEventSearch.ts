import { useMemo, useRef, useState } from 'react'
import { useInfiniteQuery } from '@tanstack/react-query'
import { getEvents } from '../api/events'
import type { ChosenWindow } from './useLiveRange'

const PAGE_SIZE = 100

interface UseEventSearchParams {
  filter: string | undefined
  from: string | undefined
  to: string | undefined
  /** What the reader picked. It stays the same while from and to follow now. */
  chosen: ChosenWindow
  /** First-run onboarding: while the result is empty, poll so the first event appears on its own. */
  pollWhenEmpty?: boolean
}

/**
 * A rolling window is a new query every 10 seconds, and a new query knows of no error: its retries
 * outlast most of the window, and a request that times out after 30 seconds outlasts all of it. So
 * a failure belongs to the search, not to one window of it, and stands until an answer comes.
 */
export function useEventSearch({ filter, from, to, chosen, pollWhenEmpty = false }: UseEventSearchParams) {
  // a new object for each filter and each pick, so what was asked before is told apart
  const search = useMemo(() => ({ filter, chosen }), [filter, chosen])
  const currentSearch = useRef(search)
  currentSearch.current = search
  const answeredAt = useRef(0)
  const [failure, setFailure] = useState<{ search: object; error: Error } | null>(null)

  const query = useInfiniteQuery({
    queryKey: ['events', filter, from, to],
    queryFn: async ({ pageParam }) => {
      const startedAt = Date.now()
      try {
        const page = await getEvents({ filter, from, to, count: PAGE_SIZE, afterId: pageParam })
        if (currentSearch.current === search) {
          answeredAt.current = Date.now()
          setFailure(null)
        }
        return page
      } catch (error) {
        // an older window may time out after a newer one was answered
        const isNews = currentSearch.current === search && startedAt >= answeredAt.current
        if (isNews && error instanceof Error) setFailure({ search, error })
        throw error
      }
    },
    initialPageParam: undefined as number | undefined,
    getNextPageParam: (lastPage) => (lastPage.hasMore ? lastPage.events.at(-1)?.id : undefined),
    refetchInterval: pollWhenEmpty
      ? (query) => (query.state.data?.pages[0]?.events.length === 0 ? 5000 : false)
      : false,
  })

  const standing = query.isPending && failure?.search === search ? failure.error : null
  const error = query.error ?? standing
  return { ...query, error, isLoading: query.isLoading && !error }
}
