import { useRef } from 'react'
import { keepPreviousData, useInfiniteQuery } from '@tanstack/react-query'
import type { InfiniteData } from '@tanstack/react-query'
import { getEvents } from '../api/events'
import type { Event, EventPage } from '../types'
import type { ChosenWindow } from './useLiveRange'
import { isOutdated, useQuestion, useStandingError } from './useStandingError'

const PAGE_SIZE = 100
/** The most the server hands out at once. */
const MAX_PAGE_SIZE = 1000
// ponytail: a reader loses their place when more than 5,000 events come in between two answers
const MAX_GAP_REQUESTS = 5

interface UseEventSearchParams {
  filter: string | undefined
  from: string | undefined
  to: string | undefined
  /** What the reader picked. It stays the same while from and to follow now. */
  chosen: ChosenWindow
  /** Scrolled down: every loaded row stays. At the top only as many as there were. */
  isReading: boolean
  /** First-run onboarding: while the result is empty, poll so the first event appears on its own. */
  pollWhenEmpty?: boolean
}

interface Continuation {
  from: string | undefined
  isReading: boolean
  askAfter: (id: number) => Promise<EventPage>
}

/**
 * The first page of a moved window, with the rows loaded before it underneath. Ids only grow, so what
 * is new is above them; asking for all of them again every 10 seconds would cost a request per page.
 */
async function continuePage(first: EventPage, shown: Event[], { from, isReading, askAfter }: Continuation): Promise<EventPage> {
  const newestShown = shown[0]?.id
  if (newestShown === undefined) return first
  let page = first
  let last = page.events.at(-1)?.id
  for (let asked = 0; isReading && asked < MAX_GAP_REQUESTS && page.hasMore && last !== undefined && last > newestShown; asked++) {
    const next = await askAfter(last)
    page = { ...page, events: [...page.events, ...next.events], hasMore: next.hasMore }
    last = page.events.at(-1)?.id
  }
  // without more to come the page is the whole window; with a gap left the old rows cannot follow it
  if (!page.hasMore || last === undefined || last > newestShown) return page
  const oldestShown = last
  const start = from ? Date.parse(from) : -Infinity
  const older = shown.filter((event) => event.id < oldestShown && Date.parse(event.timestamp) >= start)
  const room = isReading ? older.length : Math.max(0, shown.length - page.events.length)
  return { ...page, events: [...page.events, ...older.slice(0, room)] }
}

/**
 * The rows stay while the same question rolls on, by the rule of useStatsQuery; another one starts
 * from the loading state. The error of a failed search stays until an answer comes: see useStandingError.
 */
export function useEventSearch({ filter, from, to, chosen, isReading, pollWhenEmpty = false }: UseEventSearchParams) {
  const { search, question } = useQuestion(filter ?? '', chosen)
  const window = JSON.stringify([filter, from, to])
  const { failure, failedWindow, watch } = useStandingError(search, window)
  const answered = useRef<{ question: object; pages: EventPage[] } | null>(null)
  // read when the answer comes: the reader may have scrolled since the request left
  const reading = useRef(isReading)
  reading.current = isReading

  const query = useInfiniteQuery({
    queryKey: ['events', filter, from, to],
    queryFn: ({ pageParam, client, queryKey }) =>
      watch(async () => {
        const ask = (count: number, afterId: number | undefined) => getEvents({ filter, from, to, count, afterId })
        const page = await ask(PAGE_SIZE, pageParam)
        if (pageParam !== undefined) return page
        // asked again, this window goes on from its own first page; the others are asked for after it
        const own = client.getQueryData<InfiniteData<EventPage>>(queryKey)?.pages.slice(0, 1)
        const before = answered.current?.question === question ? answered.current.pages : []
        return continuePage(page, (own ?? before).flatMap(({ events }) => events), {
          from,
          isReading: reading.current,
          askAfter: (id) => ask(MAX_PAGE_SIZE, id),
        })
      }),
    initialPageParam: undefined as number | undefined,
    getNextPageParam: (lastPage) => (lastPage.hasMore ? lastPage.events.at(-1)?.id : undefined),
    placeholderData: answered.current?.question === question ? keepPreviousData : undefined,
    refetchInterval: pollWhenEmpty
      ? (query) => (query.state.data?.pages[0]?.events.length === 0 ? 5000 : false)
      : false,
  })
  if (query.data && !query.isPlaceholderData) answered.current = { question, pages: query.data.pages }

  const isEmpty = query.data?.pages.every(({ events }) => events.length === 0) === true
  // "nothing matches" goes at the first failure, because it reads as an answer
  const isUnprovenEmpty = query.isPlaceholderData && failedWindow !== null && isEmpty
  const hasOutdated = isUnprovenEmpty || isOutdated(query, window, failedWindow)
  const standing = (query.isPending || hasOutdated) && failure ? failure.error : null
  const error = query.error ?? standing
  return {
    ...query,
    question,
    data: hasOutdated ? undefined : query.data,
    error,
    isLoading: (query.isLoading || hasOutdated) && !error,
  }
}
