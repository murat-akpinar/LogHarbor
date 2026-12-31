import { api } from './client'
import type { Finding, HeatmapCell, Histogram, IngestRejectionsResult, IngestionLagResult, LatencyOverview, OperationOverview, PropertyValueCount, QueryOverview, ServiceOverview, ServiceStatusBoard, SlowOperationsResult, StatsSummary, TopError, TopException, Traffic, UserActivity } from '../types'

export interface StatsRangeParams {
  from: string
  to: string
  filter?: string
}

function buildQuery(params: object): string {
  const search = new URLSearchParams()
  for (const [key, value] of Object.entries(params) as [string, string | number | undefined][]) {
    if (value !== undefined) search.set(key, String(value))
  }
  return `?${search.toString()}`
}

export function getHistogram(params: StatsRangeParams & { buckets: number }): Promise<Histogram> {
  return api.get<Histogram>(`/api/stats/histogram${buildQuery(params)}`)
}

export function getHeatmap(params: StatsRangeParams): Promise<{ cells: HeatmapCell[] }> {
  return api.get<{ cells: HeatmapCell[] }>(`/api/stats/heatmap${buildQuery(params)}`)
}

export function getSummary(params: StatsRangeParams): Promise<StatsSummary> {
  return api.get<StatsSummary>(`/api/stats/summary${buildQuery(params)}`)
}

export function getIngestionLag(
  params: StatsRangeParams & { lateAfterSeconds?: number },
): Promise<IngestionLagResult> {
  return api.get<IngestionLagResult>(`/api/stats/ingestion-lag${buildQuery(params)}`)
}

export function getLatency(params: StatsRangeParams & { buckets?: number }): Promise<LatencyOverview> {
  return api.get<LatencyOverview>(`/api/stats/latency${buildQuery(params)}`)
}

export function getIngestRejections(params: { days?: number } = {}): Promise<IngestRejectionsResult> {
  return api.get<IngestRejectionsResult>(`/api/stats/ingest-rejections${buildQuery(params)}`)
}

export function getTopErrors(params: StatsRangeParams & { limit?: number }): Promise<{ errors: TopError[] }> {
  return api.get<{ errors: TopError[] }>(`/api/stats/top-errors${buildQuery(params)}`)
}

export function getTopExceptions(params: StatsRangeParams & { limit?: number }): Promise<{ exceptions: TopException[] }> {
  return api.get<{ exceptions: TopException[] }>(`/api/stats/top-exceptions${buildQuery(params)}`)
}

export function getServices(params: StatsRangeParams & { limit?: number }): Promise<{ services: ServiceOverview[] }> {
  return api.get<{ services: ServiceOverview[] }>(`/api/stats/services${buildQuery(params)}`)
}

export interface TrafficParams {
  from: string
  to: string
  /** Empty for the applications that name no project, left out for all of them. */
  project?: string
  stop?: string
  buckets: number
}

export function getTraffic(params: TrafficParams): Promise<Traffic> {
  return api.get<Traffic>(`/api/stats/traffic${buildQuery(params)}`)
}

export function getServiceStatus(
  params: StatsRangeParams & { staleMinutes?: number; limit?: number },
): Promise<ServiceStatusBoard> {
  return api.get<ServiceStatusBoard>(`/api/stats/service-status${buildQuery(params)}`)
}

export function getOperations(
  params: StatsRangeParams & {
    routeProperty?: string
    methodProperty?: string
    limit?: number
    /** Columns of trend to send down with each row. Omit for callers that draw no strip. */
    trendBuckets?: number
  },
): Promise<{ operations: OperationOverview[] }> {
  return api.get<{ operations: OperationOverview[] }>(`/api/stats/operations${buildQuery(params)}`)
}

export function getPropertyValues(
  params: StatsRangeParams & { property: string; limit?: number },
): Promise<{ values: PropertyValueCount[] }> {
  return api.get<{ values: PropertyValueCount[] }>(`/api/stats/property-values${buildQuery(params)}`)
}

export function getUserActivity(
  params: StatsRangeParams & { property?: string; limit?: number; trendBuckets?: number },
): Promise<{ users: UserActivity[] }> {
  return api.get<{ users: UserActivity[] }>(`/api/stats/user-activity${buildQuery(params)}`)
}

export function getQueries(
  params: StatsRangeParams & { property?: string; durationProperty?: string; limit?: number },
): Promise<{ queries: QueryOverview[] }> {
  return api.get<{ queries: QueryOverview[] }>(`/api/stats/queries${buildQuery(params)}`)
}

export function getSlowOperations(
  params: StatsRangeParams & { property?: string; minSamples?: number; floorMs?: number; factor?: number; limit?: number },
): Promise<SlowOperationsResult> {
  return api.get<SlowOperationsResult>(`/api/stats/slow-operations${buildQuery(params)}`)
}

/** Takes no filter: a findings scan asks what the server noticed, not what you were looking at. */
export function getFindings(
  params: { from: string; to: string; routeProperty?: string; methodProperty?: string },
): Promise<{ findings: Finding[] }> {
  return api.get<{ findings: Finding[] }>(`/api/stats/findings${buildQuery(params)}`)
}
