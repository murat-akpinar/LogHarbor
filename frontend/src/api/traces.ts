import { api } from './client'
import type { SpanRecord, TraceEvent } from '../types'

export function getTrace(traceId: string): Promise<{ spans: SpanRecord[] }> {
  return api.get<{ spans: SpanRecord[] }>(`/api/traces/${encodeURIComponent(traceId)}`)
}

export function getTraceEvents(traceId: string): Promise<{ events: TraceEvent[]; hasMore: boolean }> {
  return api.get<{ events: TraceEvent[]; hasMore: boolean }>(`/api/traces/${encodeURIComponent(traceId)}/events`)
}
