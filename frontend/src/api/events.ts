import { api } from './client'
import { visibleReason } from '../lib/visibleText'
import type { Event, EventPage, ValidateResult } from '../types'

export interface EventQueryParams {
  filter?: string
  from?: string
  to?: string
  count?: number
  afterId?: number
}

function buildQuery(params: EventQueryParams): string {
  const search = new URLSearchParams()
  if (params.filter) search.set('filter', params.filter)
  if (params.from) search.set('from', params.from)
  if (params.to) search.set('to', params.to)
  if (params.count) search.set('count', String(params.count))
  if (params.afterId !== undefined) search.set('afterId', String(params.afterId))
  const query = search.toString()
  return query ? `?${query}` : ''
}

export function getEvents(params: EventQueryParams): Promise<EventPage> {
  return api.get<EventPage>(`/api/events${buildQuery(params)}`)
}

export function getEvent(id: number): Promise<Event> {
  return api.get<Event>(`/api/events/${id}`)
}

export async function validateFilter(filter: string): Promise<ValidateResult> {
  const result = await api.post<ValidateResult>('/api/query/validate', { filter })
  // the reason comes with a 200, and client.ts cleans only those of failures
  return { ...result, error: visibleReason(result.error) || undefined }
}

export interface SuggestParams {
  property?: string
  prefix: string
}

/** Property names, or with `property` its values as literals of the query language: 42, '42'. */
export function suggest({ property, prefix }: SuggestParams): Promise<{ suggestions: string[] }> {
  const search = new URLSearchParams({ prefix })
  if (property) search.set('property', property)
  return api.get(`/api/search/suggest?${search.toString()}`)
}

/** GET-able URL for a file download; the browser follows Content-Disposition, no fetch/blob needed. */
export function buildExportUrl(params: EventQueryParams & { format: 'json' | 'csv' }): string {
  const search = new URLSearchParams()
  if (params.filter) search.set('filter', params.filter)
  if (params.from) search.set('from', params.from)
  if (params.to) search.set('to', params.to)
  search.set('format', params.format)
  return `/api/events/export?${search.toString()}`
}
