import { useEffect } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { getHydrationStatus, startHydration } from '../api/archive'
import { useI18n } from '../i18n'
import type { HydrationStatus } from '../types'

const POLL_MS = 2000

const has = (answer: HydrationStatus | undefined, status: string) =>
  answer?.segments.some((segment) => segment.status === status) ?? false

/**
 * The API reports which days of a range live in cold storage (`archivedDays`), and without this
 * the page just renders an empty list — the events exist, compressed on disk, and nothing said so.
 * Bounds come from the days themselves rather than the page's range, so this works for an
 * open-ended range too.
 */
export function ArchivedDaysBanner({ days }: { days: string[] }) {
  const { t } = useI18n()
  const queryClient = useQueryClient()
  const sorted = [...days].sort()
  const from = `${sorted[0]}T00:00:00Z`
  const to = `${sorted[sorted.length - 1]}T23:59:59Z`

  // from the server, not from who pressed the button: the range can change while a day is extracted,
  // and a background worker does the work, so the POST only queues it
  const progress = useQuery({
    queryKey: ['archive-extraction', 'range', from, to],
    queryFn: () => getHydrationStatus(from, to),
    enabled: days.length > 0,
    refetchInterval: (query) => (has(query.state.data, 'hydrating') ? POLL_MS : false),
  })
  const start = useMutation({
    mutationFn: (range: { from: string; to: string }) => startHydration(range.from, range.to),
    onSuccess: (answer, range) =>
      queryClient.setQueryData(['archive-extraction', 'range', range.from, range.to], answer),
  })

  // what was asked for another range says nothing about this one
  const isAsked = start.variables?.from === from && start.variables.to === to
  const isWorking = (isAsked && start.isPending) || has(progress.data, 'hydrating')
  // the server returns a day it could not extract to cold
  const hasFailed = isAsked && start.isSuccess && !isWorking && has(progress.data, 'cold')
  const startError = isAsked ? start.error : null

  // the rows are in events_cache now, so every range-scoped read can see them
  const isListOld = days.length > 0 && !isWorking && has(progress.data, 'hydrated')
  useEffect(() => {
    if (isListOld) void queryClient.invalidateQueries()
  }, [isListOld, queryClient])

  if (days.length === 0) return null
  return (
    <div className="flex shrink-0 flex-wrap items-center gap-x-3 gap-y-1 border-b border-border bg-level-warning/10 px-3 py-1.5 text-sm text-fg">
      <span>{t.events.archivedDays(days.length)}</span>
      <span className="font-mono text-xs text-fg-muted">{sorted.join(', ')}</span>
      {isWorking ? (
        <span className="text-xs text-fg-muted">{t.events.extractingArchived}</span>
      ) : (
        <button
          type="button"
          onClick={() => start.mutate({ from, to })}
          className="rounded-lg bg-accent px-2 py-0.5 text-xs font-medium text-accent-fg transition-colors duration-150 hover:bg-accent-hover"
        >
          {t.events.extractArchived}
        </button>
      )}
      {hasFailed && <span className="text-xs text-level-error">{t.settings.extractionFailed}</span>}
      {startError && <span className="text-xs text-level-error">{t.events.extractArchivedFailed}</span>}
      {(startError ?? progress.error) && (
        <span className="text-xs wrap-anywhere text-level-error">{(startError ?? progress.error)?.message}</span>
      )}
    </div>
  )
}
