import { useMemo } from 'react'
import { useInfiniteQuery } from '@tanstack/react-query'
import { getEvents } from '../api/events'
import type { ChosenWindow } from './useLiveRange'
import { useStandingError } from './useStandingError'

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

/** The error of a failed search stays until an answer comes: see useStandingError. */
export function useEventSearch({ filter, from, to, chosen, pollWhenEmpty = false }: UseEventSearchParams) {
  // a new object for each filter and each pick, so what was asked before is told apart
  const search = useMemo(() => ({ filter, chosen }), [filter, chosen])
  const { failure, watch } = useStandingError(search, JSON.stringify([filter, from, to]))

  const query = useInfiniteQuery({
    queryKey: ['events', filter, from, to],
    queryFn: ({ pageParam }) =>
      watch(() => getEvents({ filter, from, to, count: PAGE_SIZE, afterId: pageParam })),
    initialPageParam: undefined as number | undefined,
    getNextPageParam: (lastPage) => (lastPage.hasMore ? lastPage.events.at(-1)?.id : undefined),
    refetchInterval: pollWhenEmpty
      ? (query) => (query.state.data?.pages[0]?.events.length === 0 ? 5000 : false)
      : false,
  })

  const standing = query.isPending && failure ? failure.error : null
  const error = query.error ?? standing
  return { ...query, error, isLoading: query.isLoading && !error }
}
