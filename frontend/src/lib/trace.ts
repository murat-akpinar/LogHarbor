import type { SpanRecord, TraceEvent } from '../types'
import { quote } from './filter'

/** One waterfall row; spanId null is the trailing row collecting spanless events. */
export interface TraceSpan {
  spanId: string | null
  service: string | null
  /** First event's message template, falling back to its message. */
  label: string
  /** Ascending by timestamp (id breaks ties — insertion order). */
  events: TraceEvent[]
  startMs: number
  endMs: number
  hasError: boolean
}

export interface TraceLayout {
  /** Ordered by start time; the spanless row, when present, is last. */
  spans: TraceSpan[]
  startMs: number
  endMs: number
}

/** Where a trace is shown. Every link to one goes here. */
export const traceUrl = (traceId: string) =>
  `/events?${new URLSearchParams({ filter: `@TraceId = ${quote(traceId)}` }).toString()}`

/**
 * The trace id when the search text is exactly what "View trace" applies —
 * @TraceId = '<32 lowercase hex>' — optionally in the one pair of parens
 * combineFilter adds. Any extra clause means the page is not showing a single trace.
 *
 * Give this the search text, not the combined filter: level chips and active signals are
 * AND-ed into that string and narrow the list, but they do not change which trace is open.
 */
export function matchTraceFilter(filter: string | undefined): string | null {
  if (!filter) return null
  let text = filter.trim()
  if (text.startsWith('(') && text.endsWith(')')) text = text.slice(1, -1).trim()
  const match = /^@TraceId\s*=\s*'([0-9a-f]{32})'$/.exec(text)
  return match ? match[1] : null
}

export function buildTraceLayout(events: TraceEvent[]): TraceLayout | null {
  if (events.length === 0) return null

  const ascending = [...events].sort(
    (a, b) => Date.parse(a.timestamp) - Date.parse(b.timestamp) || a.id - b.id,
  )

  const groups = new Map<string | null, TraceEvent[]>()
  for (const event of ascending) {
    const group = groups.get(event.spanId)
    if (group) group.push(event)
    else groups.set(event.spanId, [event])
  }

  const spans: TraceSpan[] = [...groups.entries()].map(([spanId, group]) => ({
    spanId,
    service: group.find((event) => event.service !== null)?.service ?? null,
    label: group[0].messageTemplate ?? group[0].message,
    events: group,
    startMs: Date.parse(group[0].timestamp),
    endMs: Date.parse(group[group.length - 1].timestamp),
    hasError: group.some((event) => event.level === 'Error' || event.level === 'Fatal'),
  }))

  spans.sort((a, b) => {
    // the spanless bucket always sinks to the bottom
    if ((a.spanId === null) !== (b.spanId === null)) return a.spanId === null ? 1 : -1
    return a.startMs - b.startMs
  })

  return {
    spans,
    startMs: Date.parse(ascending[0].timestamp),
    endMs: Date.parse(ascending[ascending.length - 1].timestamp),
  }
}

/** One waterfall row: a span at a tree depth, plus the trace's log events on it. */
export interface SpanWaterfallRow {
  span: SpanRecord
  depth: number
  startMs: number
  endMs: number
  events: TraceEvent[]
}

export interface SpanWaterfall {
  rows: SpanWaterfallRow[]
  startMs: number
  endMs: number
  /** Log events whose spanId matches no span (or is null). */
  orphanEvents: TraceEvent[]
}

/**
 * Orders spans as a depth-first tree: roots (no parent, or a parent absent from the set)
 * first by start time, each followed by its children. Spans whose parents run in a circle have
 * no root, so each circle is opened at one of its own spans and follows. Log events attach to the row whose
 * spanId matches; the rest are orphans. Returns null when there are no spans.
 */
export function buildSpanWaterfall(spans: SpanRecord[], events: TraceEvent[]): SpanWaterfall | null {
  if (spans.length === 0) return null

  const ids = new Set(spans.map((span) => span.spanId))
  const childrenOf = new Map<string, SpanRecord[]>()
  const roots: SpanRecord[] = []
  for (const span of spans) {
    const parent = span.parentSpanId
    if (parent !== null && ids.has(parent)) {
      const siblings = childrenOf.get(parent)
      if (siblings) siblings.push(span)
      else childrenOf.set(parent, [span])
    } else {
      roots.push(span)
    }
  }

  const byStart = (a: SpanRecord, b: SpanRecord) =>
    Date.parse(a.startTimestamp) - Date.parse(b.startTimestamp) || a.spanId.localeCompare(b.spanId)

  const eventsBySpan = new Map<string, TraceEvent[]>()
  const orphanEvents: TraceEvent[] = []
  for (const event of events) {
    if (event.spanId !== null && ids.has(event.spanId)) {
      const group = eventsBySpan.get(event.spanId)
      if (group) group.push(event)
      else eventsBySpan.set(event.spanId, [event])
    } else {
      orphanEvents.push(event)
    }
  }

  const rows: SpanWaterfallRow[] = []
  const seen = new Set<string>()
  // a stack of its own: recursion overflowed the browser's on a trace nested thousands deep
  const visit = (root: SpanRecord) => {
    const pending = [{ span: root, depth: 0 }]
    for (let next = pending.pop(); next; next = pending.pop()) {
      const { span, depth } = next
      if (seen.has(span.spanId)) continue // guard against a parent cycle
      seen.add(span.spanId)
      const startMs = Date.parse(span.startTimestamp)
      rows.push({
        span,
        depth,
        startMs,
        endMs: startMs + span.durationMs,
        events: eventsBySpan.get(span.spanId) ?? [],
      })
      const children = (childrenOf.get(span.spanId) ?? []).sort(byStart)
      // last in, first out: the earliest child goes on top
      for (const child of children.reverse()) pending.push({ span: child, depth: depth + 1 })
    }
  }
  for (const root of roots.sort(byStart)) visit(root)

  if (seen.size < ids.size) {
    const byId = new Map(spans.map((span) => [span.spanId, span]))
    for (const span of [...spans].sort(byStart)) {
      if (seen.has(span.spanId)) continue
      // up to the circle itself, so what merely hangs off it still lands under its parent
      const climbed = new Set<string>()
      let top = span
      while (!climbed.has(top.spanId)) {
        climbed.add(top.spanId)
        top = byId.get(top.parentSpanId!)!
      }
      visit(top)
    }
  }

  const startMs = Math.min(...rows.map((row) => row.startMs))
  const endMs = Math.max(...rows.map((row) => row.endMs))
  return { rows, startMs, endMs, orphanEvents }
}

/**
 * The step a failed request failed in: from a failed top span down through the failed child that
 * ended last, since an earlier failure was retried or survived. Null when no top span failed — a
 * failure the request recovered from is not what went wrong with it.
 */
export function failedStep(rows: SpanWaterfallRow[]): SpanWaterfallRow | null {
  const lastFailedChild = new Map<string, SpanWaterfallRow>()
  for (const row of rows) {
    // a top row can still name a parent, when the parents run in a circle
    if (row.depth === 0 || row.span.parentSpanId === null || row.span.statusCode !== 'error') continue
    const last = lastFailedChild.get(row.span.parentSpanId)
    if (!last || row.endMs >= last.endMs) lastFailedChild.set(row.span.parentSpanId, row)
  }

  let step = rows.find((row) => row.depth === 0 && row.span.statusCode === 'error') ?? null
  for (let next = step; next; next = lastFailedChild.get(next.span.spanId) ?? null) step = next
  return step
}
