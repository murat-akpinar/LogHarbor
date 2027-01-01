import type { ReactNode } from 'react'
import { LEVEL_HEX } from '../lib/levels'
import { useI18n } from '../i18n'
import { formatDuration } from '../lib/duration'
import { PageIcon } from './icons'
import { SeriesChip } from './ui/SeriesChip'

interface TraceFrameProps {
  traceId: string
  subtitle?: string
  totalMs: number
  spanCount: number
  failures: number
  notes?: ReactNode
  children: ReactNode
}

/**
 * The plate: what this trace is, how long the whole of it took, how many calls it made and
 * how many of them failed — the three numbers somebody opens a trace to find, before they
 * start reading bars.
 */
export function TraceFrame({ traceId, subtitle, totalMs, spanCount, failures, notes, children }: TraceFrameProps) {
  const { t, lang } = useI18n()
  return (
    <div className="glass shrink-0 border-b border-border bg-surface px-3 pt-3 pb-3">
      <div className="mb-2 flex flex-wrap items-center justify-between gap-x-3 gap-y-2">
        <div className="flex min-w-0 items-center gap-2.5">
          <span
            className="flex size-7 shrink-0 items-center justify-center rounded-lg bg-accent/12 text-accent ring-1 ring-accent/20"
            aria-hidden="true"
          >
            <PageIcon name="requests" className="size-4" />
          </span>
          <div className="min-w-0">
            <h2 className="truncate text-sm font-medium text-fg">{subtitle ?? t.trace.title}</h2>
            <p className="truncate font-mono text-[0.625rem] text-fg-subtle" title={traceId}>
              {traceId}
            </p>
          </div>
        </div>
        <div className="flex flex-wrap items-center gap-1.5">
          <SeriesChip label={t.trace.total} value={formatDuration(totalMs, lang)} />
          <SeriesChip label={t.trace.spans} value={spanCount.toLocaleString(lang)} />
          {failures > 0 && (
            <SeriesChip color={LEVEL_HEX.Error} label={t.trace.failures} value={failures.toLocaleString(lang)} />
          )}
        </div>
      </div>
      {notes}
      {children}
    </div>
  )
}
