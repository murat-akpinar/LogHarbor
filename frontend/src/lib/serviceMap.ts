import type { SpanRecord } from '../types'
import type { SpanWaterfallRow } from './trace'

export interface Visit {
  startMs: number
  endMs: number
  error: boolean
}

export interface Stop {
  name: string
  /** Seen only from the caller's side: a database, a broker, somebody else's API. */
  external: boolean
  /** Steps from the entry, along the longest way there, so every caller sits to its left. */
  column: number
  visits: Visit[]
}

export interface Link {
  from: string
  to: string
  visits: Visit[]
}

export interface ServiceMap {
  /** In the order the request first reached them. */
  stops: Stop[]
  links: Link[]
  /** Nothing is drawn: see MAX_ROWS. */
  tooLarge: boolean
}

export type VisitState = 'ahead' | 'visiting' | 'behind'

/** Span kinds that call out of the process they run in. */
const OUTGOING_KINDS = ['client', 'producer']

/** OTel's names for the far end of a call, the most specific first. db.system is the older
 *  spelling of db.system.name and still what most instrumentation sends. */
const PEER_ATTRIBUTES = ['peer.service', 'db.system.name', 'db.system', 'messaging.system']

const NO_SERVICE = '—'

/** Spans come from whoever holds an ingestion key. Lanes grow with links times stops and a
 *  replay redraws every row each frame, so past these a trace could freeze the tab, and a map
 *  of forty boxes has stopped being readable anyway. */
const MAX_ROWS = 500
const MAX_STOPS = 40
const MAX_LINKS = 120

const MAX_NAME = 100

/** A sender's name made safe to put in a sentence: control and bidi characters can reorder the
 *  text around them, and nothing limits the length. */
export function displayName(name: string, maxLength = MAX_NAME): string {
  return name.slice(0, maxLength * 2).replace(/[\p{Cc}\p{Cf}\p{Zl}\p{Zp}]/gu, '').slice(0, maxLength)
}

/** displayName for a value or a filter: it can be several lines, and their words stay apart. */
export function displayValue(text: string, maxLength = MAX_NAME): string {
  return displayName(text.slice(0, maxLength * 2).replace(/[\r\n\t]+/g, ' '), maxLength)
}

const serviceName = (span: SpanRecord) => (span.service && displayName(span.service)) || NO_SERVICE

/** What an outgoing call went to, when nothing on the far end reported a span of its own. */
function peerOf(span: SpanRecord): string | null {
  if (!OUTGOING_KINDS.includes(span.kind) || !span.attributes) return null
  try {
    const attributes = JSON.parse(span.attributes) as Record<string, unknown> | null
    const names = PEER_ATTRIBUTES.map((key) => attributes?.[key])
    const name = names.find((candidate): candidate is string => typeof candidate === 'string' && candidate !== '')
    return (name && displayName(name)) || null
  } catch {
    return null // attributes are the sender's text; a map without one stop beats no map
  }
}

/** Outgoing calls that another service picked up and reported itself. */
function answeredCalls(rows: SpanWaterfallRow[], serviceOf: Map<string, string>): Set<string> {
  const answered = new Set<string>()
  for (const { span } of rows) {
    const caller = span.parentSpanId === null ? undefined : serviceOf.get(span.parentSpanId)
    if (caller !== undefined && caller !== serviceOf.get(span.spanId)) answered.add(span.parentSpanId!)
  }
  return answered
}

/**
 * The stops a request made and the calls between them.
 *
 * Built from spans alone: a stop is a service that reported one, or the far end of a client
 * call that nothing answered with a span, which is how databases and third parties show up.
 * Rows arrive parents first (buildSpanWaterfall), so a parent's path is always known.
 */
export function buildServiceMap(rows: SpanWaterfallRow[]): ServiceMap {
  const none: ServiceMap = { stops: [], links: [], tooLarge: true }
  if (rows.length > MAX_ROWS) return none

  const stops = new Map<string, Stop>()
  const links = new Map<string, Link>()
  const serviceOf = new Map(rows.map((row) => [row.span.spanId, serviceName(row.span)]))
  const pathTo = new Map<string, string[]>()
  const answered = answeredCalls(rows, serviceOf)

  function arrive(name: string, path: string[], visit: Visit, external: boolean): string[] {
    // a call back into an earlier stop does not move it further along
    const next = path.includes(name) ? path : [...path, name]
    const column = next.indexOf(name)
    const stop = stops.get(name)
    if (stop) {
      stop.visits.push(visit)
      stop.column = Math.max(stop.column, column)
      stop.external &&= external
    } else {
      stops.set(name, { name, external, column, visits: [visit] })
    }
    return next
  }

  function connect(from: string, to: string, visit: Visit) {
    if (from === to) return
    const key = JSON.stringify([from, to])
    const link = links.get(key)
    if (link) link.visits.push(visit)
    else links.set(key, { from, to, visits: [visit] })
  }

  for (const { span, startMs, endMs } of rows) {
    const visit = { startMs, endMs, error: span.statusCode === 'error' }
    const service = serviceName(span)
    const parentPath = (span.parentSpanId !== null && pathTo.get(span.parentSpanId)) || []
    const path = arrive(service, parentPath, visit, false)
    pathTo.set(span.spanId, path)
    if (parentPath.length > 0) connect(serviceOf.get(span.parentSpanId!)!, service, visit)

    const peer = answered.has(span.spanId) ? null : peerOf(span)
    if (peer !== null && peer !== service) {
      arrive(peer, path, visit, true)
      connect(service, peer, visit)
    }
    if (stops.size > MAX_STOPS || links.size > MAX_LINKS) return none
  }

  return { stops: [...stops.values()], links: [...links.values()], tooLarge: false }
}

/** Where a set of visits stands at a moment; null means the whole trace has been shown. */
export function stateAt(visits: Visit[], atMs: number | null): VisitState {
  if (atMs === null) return 'behind'
  if (visits.some((visit) => visit.startMs <= atMs && atMs < visit.endMs)) return 'visiting'
  return visits.some((visit) => visit.startMs <= atMs) ? 'behind' : 'ahead'
}

/**
 * The span that spent the most time on its own work.
 *
 * The longest span is always the root, which says nothing: it is long because it waited for
 * the others. What counts is a span's duration minus the time its children were running,
 * overlapping children counted once.
 */
export function slowestStep(rows: SpanWaterfallRow[]): { span: SpanRecord; ownMs: number } | null {
  const childrenOf = new Map<string, SpanWaterfallRow[]>()
  for (const row of rows) {
    // a top row can still name a parent, when the parents run in a circle
    if (row.depth === 0 || row.span.parentSpanId === null) continue
    const siblings = childrenOf.get(row.span.parentSpanId)
    if (siblings) siblings.push(row)
    else childrenOf.set(row.span.parentSpanId, [row])
  }

  let slowest: { span: SpanRecord; ownMs: number } | null = null
  for (const row of rows) {
    const children = [...(childrenOf.get(row.span.spanId) ?? [])].sort((a, b) => a.startMs - b.startMs)
    let ownMs = row.endMs - row.startMs
    let coveredTo = row.startMs
    for (const child of children) {
      const from = Math.max(child.startMs, coveredTo)
      const to = Math.min(child.endMs, row.endMs)
      if (to > from) {
        ownMs -= to - from
        coveredTo = to
      }
    }
    if (!slowest || ownMs > slowest.ownMs) slowest = { span: row.span, ownMs }
  }
  return slowest
}
