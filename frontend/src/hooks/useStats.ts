import { useContext, useMemo } from 'react'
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

/**
 * Every number on the stats pages. A moved window keeps the numbers of the last one until its own
 * arrive, instead of flashing a skeleton (dataviz interaction rules), but not past a failure: with
 * the server down they would pass for current ones.
 */
function useStatsQuery<T>(
  name: string,
  params: object,
  request: () => Promise<T>,
  options?: { enabled?: boolean; refetchInterval?: number },
): StatsQuery<T> {
  // without a provider there is no window that rolls
  const chosen = useContext(TimeRangeContext)?.chosen
  const asked = JSON.stringify({ ...params, from: undefined, to: undefined })
  // a new object for each question and each pick, so what was asked before is told apart
  const search = useMemo(() => ({ asked, chosen }), [asked, chosen])
  const window = JSON.stringify(params)
  const { failure, failedWindow, watch } = useStandingError(search, window)

  const query = useQuery({
    queryKey: ['stats', name, params],
    queryFn: () => watch(request),
    placeholderData: keepPreviousData,
    ...options,
  })

  const isWaiting = query.isPending || query.isPlaceholderData
  // in the window that failed first a retry may still make it good, and the numbers stay until then;
  // once it has given up, asking it again is no reason to put them back
  const hasGivenUp = query.errorUpdateCount > 0
  const mayStillAnswer = failedWindow === window && !hasGivenUp
  const hasFailed = failedWindow !== null || hasGivenUp
  if (!isWaiting || !hasFailed || mayStillAnswer) return query
  return {
    ...query,
    data: undefined,
    error: failure?.error ?? null,
    isPending: !failure,
    isLoading: !failure && query.isFetching,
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
  return useStatsQuery('summary', params, () => getSummary(params))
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
  return useStatsQuery('top-errors', params, () => getTopErrors(params))
}

export function useTopExceptions(params: StatsRangeParams & { limit?: number }) {
  return useStatsQuery('top-exceptions', params, () => getTopExceptions(params))
}

export function useServices(params: StatsRangeParams & { limit?: number }) {
  return useStatsQuery('services', params, () => getServices(params))
}

export function useTraffic(params: TrafficParams) {
  return useStatsQuery('traffic', params, () => getTraffic(params))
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
  return useStatsQuery('operations', params, () => getOperations(params))
}

export function useUserActivity(
  params: StatsRangeParams & { property?: string; limit?: number; trendBuckets?: number },
) {
  return useStatsQuery('user-activity', params, () => getUserActivity(params))
}

export function useQueries(params: StatsRangeParams & { property?: string; durationProperty?: string; limit?: number }) {
  return useStatsQuery('queries', params, () => getQueries(params))
}

/** The newest events behind one row. Give the component a key of the filter: the events of the last
 * window stay until the next ones arrive, and must not stay for another row. */
export function useLatestEvents(params: { filter: string; from: string; to: string; count: number }) {
  return useStatsQuery('latest-events', params, () => getEvents(params))
}

export function useSlowOperations(params: StatsRangeParams & { limit?: number }) {
  return useStatsQuery('slow-operations', params, () => getSlowOperations(params))
}

export function useFindings(params: { from: string; to: string }) {
  return useStatsQuery('findings', params, () => getFindings(params))
}
