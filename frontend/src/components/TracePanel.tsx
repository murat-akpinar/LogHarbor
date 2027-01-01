import { useMemo } from 'react'
import type { TraceEvent } from '../types'
import { useTraceEvents } from '../hooks/useTraceEvents'
import { useTrace } from '../hooks/useTrace'
import { buildTraceLayout, buildSpanWaterfall } from '../lib/trace'
import { ALERT_LEVELS, LEVEL_HEX } from '../lib/levels'
import { visibleLine } from '../lib/visibleText'
import { useI18n } from '../i18n'
import { SpanTimeline } from './SpanTimeline'
import type { TimelineDot, TimelineRow } from './SpanTimeline'
import { SpanTrace } from './SpanTrace'
import { TraceFrame } from './TraceFrame'
import { ErrorState } from './ui/States'

interface TracePanelProps {
  traceId: string
  onSelectEvent: (id: number) => void
}

/**
 * One request, laid out end to end.
 *
 * Two modes behind the same waterfall: real OTLP spans when the trace has them (nested, with
 * each span's own duration), and a layout inferred from the logs' timestamps when it does not —
 * there the bounds are the earliest and latest event per span, which is a lower bound on the
 * real duration rather than the thing itself.
 */
export function TracePanel({ traceId, onSelectEvent }: TracePanelProps) {
  const { t, lang } = useI18n()
  const traceEvents = useTraceEvents(traceId)
  const spanQuery = useTrace(traceId)
  const events = useMemo(() => traceEvents.data?.events ?? [], [traceEvents.data])
  const layout = useMemo(() => buildTraceLayout(events), [events])
  const waterfall = useMemo(() => buildSpanWaterfall(spanQuery.data?.spans ?? [], events), [spanQuery.data, events])

  const failures = events.filter((event) => ALERT_LEVELS.includes(event.level) && event.level !== 'Warning').length

  const dotsFor = (list: TraceEvent[]): TimelineDot[] =>
    list.map((event) => ({
      key: String(event.id),
      atMs: Date.parse(event.timestamp),
      color: LEVEL_HEX[event.level],
      label: t.trace.dotAria(event.level, visibleLine(event.message)),
      // the one thing a reader scanning a trace is looking for is where it went wrong
      lit: ALERT_LEVELS.includes(event.level),
      onClick: () => onSelectEvent(event.id),
    }))

  const ms = (value: number) => `${Math.round(value).toLocaleString(lang)} ms`

  // an answer already on screen stays true when refreshing it fails, so only a missing one is reported
  const logsError = traceEvents.data ? null : traceEvents.error
  const spansError = spanQuery.data ? null : spanQuery.error
  const loadErrors = (logsError || spansError) && (
    <div className="mb-2 flex flex-col gap-2">
      {logsError && (
        <ErrorState message={t.trace.logsFailed(logsError.message)} onRetry={() => traceEvents.refetch()} />
      )}
      {spansError && (
        <ErrorState message={t.trace.spansFailed(spansError.message)} onRetry={() => spanQuery.refetch()} />
      )}
    </div>
  )

  if (waterfall) {
    return (
      <TraceFrame
        traceId={traceId}
        subtitle={waterfall.rows[0]?.span.name}
        totalMs={waterfall.endMs - waterfall.startMs}
        spanCount={waterfall.rows.length}
        failures={failures}
        notes={
          <>
            {loadErrors}
            {spanQuery.data?.hasMore && <p className="mb-2 text-xs text-fg-muted">{t.trace.spansTruncated}</p>}
            {traceEvents.data?.hasMore && <p className="mb-2 text-xs text-fg-muted">{t.trace.truncated}</p>}
          </>
        }
      >
        <SpanTrace
          key={traceId}
          waterfall={waterfall}
          dotsFor={dotsFor}
          logsComplete={traceEvents.data?.hasMore === false}
        />
      </TraceFrame>
    )
  }

  if (!layout) return loadErrors && <div className="shrink-0 px-3 pt-3">{loadErrors}</div>

  const allSpanless = layout.spans.every((span) => span.spanId === null)

  // when the whole trace is spanless the noSpanIds message already explains the
  // single row, so the "(no span)" label would be noise
  const rowLabel = (spanId: string | null, label: string) =>
    spanId === null ? (allSpanless ? '' : t.trace.noSpan) : visibleLine(label)

  const rows: TimelineRow[] = layout.spans.map((span) => ({
    key: span.spanId ?? 'no-span',
    labelTitle: span.spanId ? `${visibleLine(span.label)} — ${span.spanId}` : rowLabel(span.spanId, span.label),
    label: (
      <>
        {span.service && <span className="mr-1 font-mono text-fg-subtle">{visibleLine(span.service)}</span>}
        {rowLabel(span.spanId, span.label)}
      </>
    ),
    bar: { startMs: span.startMs, endMs: span.endMs, error: span.hasError },
    dots: dotsFor(span.events),
    duration: span.endMs > span.startMs ? ms(span.endMs - span.startMs) : '—',
  }))

  return (
    <TraceFrame
      traceId={traceId}
      totalMs={layout.endMs - layout.startMs}
      spanCount={layout.spans.length}
      failures={failures}
      notes={
        <>
          {loadErrors}
          {(allSpanless || traceEvents.data?.hasMore) && (
            <div className="mb-2 flex flex-col gap-0.5 text-xs text-fg-muted">
              {allSpanless && <p>{t.trace.noSpanIds}</p>}
              {traceEvents.data?.hasMore && <p>{t.trace.truncated}</p>}
            </div>
          )}
        </>
      }
    >
      <SpanTimeline startMs={layout.startMs} endMs={layout.endMs} rows={rows} maxHeightClass="max-h-56" />
    </TraceFrame>
  )
}
