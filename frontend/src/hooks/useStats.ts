import { keepPreviousData, useQuery } from '@tanstack/react-query'
import { getFindings, getHeatmap, getHistogram, getIngestRejections, getIngestionLag, getLatency, getOperations, getPropertyValues, getQueries, getServices, getServiceStatus, getSlowOperations, getSummary, getTopErrors, getTopExceptions, getTraffic, getUserActivity } from '../api/stats'
import type { StatsRangeParams } from '../api/stats'

// refetch keeps the previous render instead of flashing a skeleton (dataviz interaction rules)
const KEEP_PREVIOUS = { placeholderData: keepPreviousData }

/** `enabled` is for the series a chart only draws sometimes: a disabled query costs no request. */
export function useHistogram(params: StatsRangeParams & { buckets: number }, options?: { enabled?: boolean }) {
  return useQuery({
    queryKey: ['stats', 'histogram', params],
    queryFn: () => getHistogram(params),
    enabled: options?.enabled,
    ...KEEP_PREVIOUS,
  })
}

export function usePropertyValues(params: StatsRangeParams & { property: string; limit?: number }) {
  return useQuery({
    queryKey: ['stats', 'property-values', params],
    queryFn: () => getPropertyValues(params),
    ...KEEP_PREVIOUS,
  })
}

export function useHeatmap(params: StatsRangeParams) {
  return useQuery({
    queryKey: ['stats', 'heatmap', params],
    queryFn: () => getHeatmap(params),
    ...KEEP_PREVIOUS,
  })
}

export function useSummary(params: StatsRangeParams) {
  return useQuery({
    queryKey: ['stats', 'summary', params],
    queryFn: () => getSummary(params),
    ...KEEP_PREVIOUS,
  })
}

export function useIngestionLag(params: StatsRangeParams & { lateAfterSeconds?: number }) {
  return useQuery({
    queryKey: ['stats', 'ingestion-lag', params],
    queryFn: () => getIngestionLag(params),
    ...KEEP_PREVIOUS,
  })
}

export function useLatency(params: StatsRangeParams & { buckets: number }) {
  return useQuery({
    queryKey: ['stats', 'latency', params],
    queryFn: () => getLatency(params),
    ...KEEP_PREVIOUS,
  })
}

/** Rejections are an operator concern, not a live metric: a slower poll is plenty. */
export function useIngestRejections(days = 7) {
  return useQuery({
    queryKey: ['stats', 'ingest-rejections', days],
    queryFn: () => getIngestRejections({ days }),
    refetchInterval: 60_000,
    ...KEEP_PREVIOUS,
  })
}

export function useTopErrors(params: StatsRangeParams & { limit?: number }) {
  return useQuery({
    queryKey: ['stats', 'top-errors', params],
    queryFn: () => getTopErrors(params),
    ...KEEP_PREVIOUS,
  })
}

export function useTopExceptions(params: StatsRangeParams & { limit?: number }) {
  return useQuery({
    queryKey: ['stats', 'top-exceptions', params],
    queryFn: () => getTopExceptions(params),
    ...KEEP_PREVIOUS,
  })
}

export function useServices(params: StatsRangeParams & { limit?: number }) {
  return useQuery({
    queryKey: ['stats', 'services', params],
    queryFn: () => getServices(params),
    ...KEEP_PREVIOUS,
  })
}

export function useTraffic(params: { from: string; to: string; stop?: string; buckets: number }) {
  return useQuery({
    queryKey: ['stats', 'traffic', params],
    queryFn: () => getTraffic(params),
    ...KEEP_PREVIOUS,
  })
}

export function useServiceStatus(params: StatsRangeParams & { staleMinutes?: number; limit?: number }) {
  return useQuery({
    queryKey: ['stats', 'service-status', params],
    queryFn: () => getServiceStatus(params),
    ...KEEP_PREVIOUS,
  })
}

export function useOperations(
  params: StatsRangeParams & {
    routeProperty?: string
    methodProperty?: string
    limit?: number
    trendBuckets?: number
  },
) {
  return useQuery({
    queryKey: ['stats', 'operations', params],
    queryFn: () => getOperations(params),
    ...KEEP_PREVIOUS,
  })
}

export function useUserActivity(
  params: StatsRangeParams & { property?: string; limit?: number; trendBuckets?: number },
) {
  return useQuery({
    queryKey: ['stats', 'user-activity', params],
    queryFn: () => getUserActivity(params),
    ...KEEP_PREVIOUS,
  })
}

export function useQueries(params: StatsRangeParams & { property?: string; durationProperty?: string; limit?: number }) {
  return useQuery({
    queryKey: ['stats', 'queries', params],
    queryFn: () => getQueries(params),
    ...KEEP_PREVIOUS,
  })
}

export function useSlowOperations(params: StatsRangeParams & { limit?: number }) {
  return useQuery({
    queryKey: ['stats', 'slow-operations', params],
    queryFn: () => getSlowOperations(params),
    ...KEEP_PREVIOUS,
  })
}

export function useFindings(params: { from: string; to: string }) {
  return useQuery({
    queryKey: ['stats', 'findings', params],
    queryFn: () => getFindings(params),
    ...KEEP_PREVIOUS,
  })
}
