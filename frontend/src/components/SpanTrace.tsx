import { useMemo, useState } from 'react'
import type { SpanRecord, TraceEvent } from '../types'
import type { SpanWaterfall } from '../lib/trace'
import { buildServiceMap, displayName, slowestStep } from '../lib/serviceMap'
import { STOP_COLORS } from '../lib/series'
import { usePlayback } from '../hooks/usePlayback'
import type { Playback } from '../hooks/usePlayback'
import { useI18n } from '../i18n'
import { Button } from './ui/Button'
import { Panel } from './ui/Panel'
import { ServiceMap } from './ServiceMap'
import { SpanTimeline } from './SpanTimeline'
import type { TimelineDot, TimelineRow } from './SpanTimeline'

function useFormatMs(): (value: number) => string {
  const { lang } = useI18n()
  return (value) => `${Math.round(value).toLocaleString(lang)} ms`
}

function ReplayBar({ playback, totalMs }: { playback: Playback; totalMs: number }) {
  const { t } = useI18n()
  const ms = useFormatMs()
  const { atMs, playing, toggle, seek } = playback
  const label = playing ? t.trace.pause : t.trace.play
  return (
    <div className="flex flex-wrap items-center gap-x-3 gap-y-1 text-xs">
      <Button onClick={toggle} aria-label={label} title={label} className="px-2 py-0.5 text-xs">
        {/* drawn, not typed: ▶ and ⏸ come out as colour emoji on some systems */}
        <svg viewBox="0 0 12 12" className="size-3 fill-current" aria-hidden="true">
          {playing ? <path d="M2 1h3v10H2zM7 1h3v10H7z" /> : <path d="M2.5 1v10l8-5z" />}
        </svg>
      </Button>
      <input
        type="range"
        min={0}
        max={totalMs}
        step={totalMs / 1000}
        value={atMs ?? totalMs}
        onChange={(event) => seek(Number(event.target.value))}
        aria-label={t.trace.position}
        aria-valuetext={ms(atMs ?? totalMs)}
        className="h-1 min-w-32 flex-1 cursor-pointer accent-accent"
      />
      <span className="tabular min-w-28 text-right text-fg-muted">{`${ms(atMs ?? totalMs)} / ${ms(totalMs)}`}</span>
    </div>
  )
}

function SlowestStep({ span, ownMs, totalMs }: { span: SpanRecord; ownMs: number; totalMs: number }) {
  const { t } = useI18n()
  const ms = useFormatMs()
  return (
    <p className="mt-2 text-xs text-fg-muted">
      <bdi className="font-mono text-fg">
        {[span.service, span.name].flatMap((name) => (name ? displayName(name) : [])).join(' ')}
      </bdi>{' '}
      {t.trace.slowest(ms(ownMs), Math.round((ownMs / totalMs) * 100))}
    </p>
  )
}

function SpanDetail({ span }: { span: SpanRecord }) {
  const { t } = useI18n()
  return (
    <Panel className="mt-2 p-3">
      <dl className="grid grid-cols-[6rem_1fr] gap-x-3 gap-y-1 text-xs">
        <dt className="text-fg-muted">{t.trace.spanService}</dt>
        <dd className="font-mono text-fg">{span.service ?? '—'}</dd>
        <dt className="text-fg-muted">{t.trace.spanKind}</dt>
        <dd className="font-mono text-fg">{span.kind}</dd>
        <dt className="text-fg-muted">{t.trace.spanStatus}</dt>
        <dd className={span.statusCode === 'error' ? 'font-mono text-level-error' : 'font-mono text-fg'}>
          {`${span.statusCode}${span.statusMessage ? ` — ${span.statusMessage}` : ''}`}
        </dd>
        {span.attributesOmitted && (
          <>
            <dt className="text-fg-muted">{t.trace.spanAttributes}</dt>
            <dd className="text-fg-muted">{t.trace.attributesOmitted}</dd>
          </>
        )}
        {span.attributes && (
          <>
            <dt className="text-fg-muted">{t.trace.spanAttributes}</dt>
            <dd className="overflow-x-auto">
              <pre className="font-mono text-fg-muted">{span.attributes}</pre>
            </dd>
          </>
        )}
      </dl>
    </Panel>
  )
}

interface SpanTraceProps {
  waterfall: SpanWaterfall
  dotsFor: (events: TraceEvent[]) => TimelineDot[]
}

/**
 * A trace that has real spans: the stops it made, a replay of the journey, and the waterfall,
 * all on one clock. Keyed by trace id where it is used, because the playhead and the opened
 * span belong to one trace and mean nothing on the next.
 */
export function SpanTrace({ waterfall, dotsFor }: SpanTraceProps) {
  const { t } = useI18n()
  const ms = useFormatMs()
  const [selectedSpan, setSelectedSpan] = useState<SpanRecord | null>(null)
  const totalMs = waterfall.endMs - waterfall.startMs
  const playback = usePlayback(totalMs)
  const playhead = playback.atMs === null ? null : waterfall.startMs + playback.atMs

  const map = useMemo(() => buildServiceMap(waterfall.rows), [waterfall])
  const slowest = useMemo(() => slowestStep(waterfall.rows), [waterfall])
  const colorOf = useMemo(() => {
    const services = map.stops.filter((stop) => !stop.external)
    const colors = new Map(services.map((stop, index) => [stop.name, STOP_COLORS[index]]))
    // past the last colour a service is grey rather than a repeat: two services in one colour
    // would claim to be the same one. The labels still tell them apart.
    return (name: string) => colors.get(name) ?? 'var(--color-chart-line)'
  }, [map])

  const rows: TimelineRow[] = waterfall.rows.map((row) => ({
    key: row.span.spanId,
    depth: row.depth,
    labelTitle: `${row.span.name}${row.span.service ? ` — ${row.span.service}` : ''}`,
    onLabelClick: () => setSelectedSpan(row.span),
    label: (
      <>
        {row.span.service && <span className="mr-1 font-mono text-fg-subtle">{row.span.service}</span>}
        {row.span.name}
      </>
    ),
    bar: {
      startMs: row.startMs,
      endMs: row.endMs,
      error: row.span.statusCode === 'error',
      // without a map there is nothing to match, so the bars keep the plain colour
      color: row.span.service && !map.tooLarge ? colorOf(displayName(row.span.service)) : undefined,
    },
    dots: dotsFor(row.events),
    duration: ms(row.span.durationMs),
  }))

  if (waterfall.orphanEvents.length > 0) {
    rows.push({ key: 'orphans', label: t.trace.noSpan, bar: null, dots: dotsFor(waterfall.orphanEvents), duration: '' })
  }

  return (
    <>
      {map.links.length > 0 && <ServiceMap map={map} colorOf={colorOf} atMs={playhead} />}

      {map.tooLarge && <p className="mb-2 text-xs text-fg-muted">{t.trace.tooLarge}</p>}
      {!map.tooLarge && totalMs > 0 && <ReplayBar playback={playback} totalMs={totalMs} />}

      <SpanTimeline startMs={waterfall.startMs} endMs={waterfall.endMs} rows={rows} playheadMs={playhead} />

      {slowest && waterfall.rows.length > 1 && totalMs > 0 && <SlowestStep {...slowest} totalMs={totalMs} />}
      {selectedSpan && <SpanDetail span={selectedSpan} />}
    </>
  )
}
