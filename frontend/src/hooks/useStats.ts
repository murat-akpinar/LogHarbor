import { useContext, useMemo, useRef } from 'react'
import { keepPreviousData, useQuery } from '@tanstack/react-query'
import type { UseQueryResult } from '@tanstack/react-query'
import { getFindings, getHeatmap, getHistogram, getIngestRejections, getIngestionLag, getLatency, getOperations, getPropertyValues, getQueries, getServices, getServiceStatus, getSlowOperations, getSummary, getTopErrors, getTopExceptions, getTraffic, getUserActivity } from '../api/stats'
import type { StatsRangeParams, TrafficParams } from '../api/stats'
import { getEvents } from '../api/events'
import { TimeRangeContext } from './useLiveRange'
import { useStandingError } from './useStandingError'

type StatsQuery<T> = Pick<
  UseQueryResult<T>,
  'data' | 'error' | 'isPending' | 'isLoading' | 'isFetching' | 'isPlaceholderData' | 'refetch'
>

interface StatsOptions<T> {
  enabled?: boolean
  refetchInterval?: number
  /** Set where the page says "none" for such an answer. */
  isEmpty?: (answer: T) => boolean
}

/**
 * Every number on the stats pages. A moved window keeps the numbers of the last one until its own
 * arrive, instead of flashing a skeleton (dataviz interaction rules). Another question does not:
 * they would stand under its name. Nor do they stay past a failure: with the server down they would
 * pass for current ones. "None" goes at the first failure, because it reads as an all-clear.
 */
function useStatsQuery<T>(
  name: string,
  params: object,
  request: () => Promise<T>,
  { isEmpty, ...options }: StatsOptions<T> = {},
): StatsQuery<T> {
  // without a provider there is no window that rolls
  const chosen = useContext(TimeRangeContext)?.chosen
  const asked = JSON.stringify({ ...params, from: undefined, to: undefined })
  // a new object for each question and each pick, so what was asked before is told apart
  const search = useMemo(() => ({ asked, chosen }), [asked, chosen])
  const picked = chosen?.kind === 'fixed' ? (chosen.pausedFrom ?? chosen) : chosen
  // as `search`, except that a pause is still the same question
  const question = useMemo(() => ({ asked, picked }), [asked, picked])
  const answered = useRef<object | null>(null)
  const window = JSON.stringify(params)
  const { failure, failedWindow, watch } = useStandingError(search, window)

  const query = useQuery({
    queryKey: ['stats', name, params],
    queryFn: () => watch(request),
    placeholderData: answered.current === question ? keepPreviousData : undefined,
    ...options,
  })
  if (query.data !== undefined && !query.isPlaceholderData) answered.current = question

  const isWaiting = query.isPending || query.isPlaceholderData
  // in the window that failed first a retry may still make it good, and the numbers stay until then;
  // once it has given up, asking it again is no reason to put them back
  const hasGivenUp = query.errorUpdateCount > 0
  const mayStillAnswer = failedWindow === window && !hasGivenUp
  const hasFailed = failedWindow !== null || hasGivenUp
  const isOutdated = isWaiting && hasFailed && !mayStillAnswer
  const isInDoubt = query.error !== null || (failedWindow !== null && query.isFetching)
  const isUnprovenEmpty = isInDoubt && query.data !== undefined && isEmpty?.(query.data) === true
  if (!isOutdated && !isUnprovenEmpty) return query
  const error = isOutdated ? (failure?.error ?? null) : query.error
  return {
    ...query,
    data: undefined,
    error,
    isPending: !error,
    isLoading: !error && query.isFetching,
    isPlaceholderData: false,
  }
}

/** `enabled` is for the series a chart only draws sometimes: a disabled query costs no request. */
export function useHistogram(params: StatsRangeParams & { buckets: number }, options?: { enabled?: boolean }) {
  return useStatsQuery('histogram', params, () => getHistogram(params), options)
}

export function usePropertyValues(params: StatsRangeParams & { property: string; limit?: number }) {
  return useStatsQuery('property-values', params, () => getPropertyValues(params))
}

export function useHeatmap(params: StatsRangeParams) {
  return useStatsQuery('heatmap', params, () => getHeatmap(params))
}

export function useSummary(params: StatsRangeParams) {
  return useStatsQuery('summary', params, () => getSummary(params), { isEmpty: (answer) => answer.total === 0 })
}

export function useIngestionLag(params: StatsRangeParams & { lateAfterSeconds?: number }) {
  return useStatsQuery('ingestion-lag', params, () => getIngestionLag(params))
}

export function useLatency(params: StatsRangeParams & { buckets: number }) {
  return useStatsQuery('latency', params, () => getLatency(params))
}

/** Rejections are an operator concern, not a live metric: a slower poll is plenty. */
export function useIngestRejections(days = 7) {
  return useStatsQuery('ingest-rejections', { days }, () => getIngestRejections({ days }), { refetchInterval: 60_000 })
}

export function useTopErrors(params: StatsRangeParams & { limit?: number }) {
  return useStatsQuery('top-errors', params, () => getTopErrors(params), { isEmpty: (answer) => answer.errors.length === 0 })
}

export function useTopExceptions(params: StatsRangeParams & { limit?: number }) {
  return useStatsQuery('top-exceptions', params, () => getTopExceptions(params), { isEmpty: (answer) => answer.exceptions.length === 0 })
}

export function useServices(params: StatsRangeParams & { limit?: number }) {
  return useStatsQuery('services', params, () => getServices(params), { isEmpty: (answer) => answer.services.length === 0 })
}

export function useTraffic(params: TrafficParams) {
  return useStatsQuery('traffic', params, () => getTraffic(params), { isEmpty: (answer) => answer.requests.total === 0 })
}

export function useServiceStatus(params: StatsRangeParams & { staleMinutes?: number; limit?: number }) {
  return useStatsQuery('service-status', params, () => getServiceStatus(params))
}

export function useOperations(
  params: StatsRangeParams & {
    routeProperty?: string
    methodProperty?: string
    limit?: number
    trendBuckets?: number
  },
) {
  return useStatsQuery('operations', params, () => getOperations(params), { isEmpty: (answer) => answer.operations.length === 0 })
}

export function useUserActivity(
  params: StatsRangeParams & { property?: string; limit?: number; trendBuckets?: number },
) {
  return useStatsQuery('user-activity', params, () => getUserActivity(params), { isEmpty: (answer) => answer.users.length === 0 })
}

export function useQueries(params: StatsRangeParams & { property?: string; durationProperty?: string; limit?: number }) {
  return useStatsQuery('queries', params, () => getQueries(params), { isEmpty: (answer) => answer.queries.length === 0 })
}

/** The newest events behind one row. Give the component a key of the filter: the events of the last
 * window stay until the next ones arrive, and must not stay for another row. */
export function useLatestEvents(params: { filter: string; from: string; to: string; count: number }) {
  return useStatsQuery('latest-events', params, () => getEvents(params))
}

export function useSlowOperations(params: StatsRangeParams & { limit?: number }) {
  return useStatsQuery('slow-operations', params, () => getSlowOperations(params), { isEmpty: (answer) => answer.operations.length === 0 })
}

export function useFindings(params: { from: string; to: string }) {
  return useStatsQuery('findings', params, () => getFindings(params))
}
