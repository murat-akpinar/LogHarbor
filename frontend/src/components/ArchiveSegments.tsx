import { useCallback, useEffect, useRef, useState } from 'react'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { getHydrationStatus, startHydration } from '../api/archive'
import { useListChange } from '../hooks/useListChange'
import { formatBytes } from '../lib/bytes'
import { useI18n } from '../i18n'
import type { ArchiveSegment, HydrationStatus } from '../types'
import { Button } from './ui/Button'
import { ErrorState } from './ui/States'

const POLL_INTERVAL_MS = 1500

const TH_CLASS = 'pb-2 pr-2 font-medium sm:pr-3'
const TD_CLASS = 'py-2 pr-2 whitespace-nowrap text-fg sm:pr-3'

interface ArchiveSegmentsProps {
  /** Every compressed day the server knows about, newest first. */
  segments: ArchiveSegment[]
  /** Admins may extract; viewers only read the list. */
  canExtract: boolean
}

const startOf = (day: string) => `${day}T00:00:00Z`
const endOf = (day: string) => `${day}T23:59:59Z`
const isExtracting = ({ status }: { status: ArchiveSegment['status'] }) => status === 'hydrating'
const withStatus = (segment: ArchiveSegment, answer: HydrationStatus): ArchiveSegment => ({
  ...segment,
  ...answer.segments.find(({ day }) => day === segment.day),
})

/**
 * The archived days, each extractable on demand. Search covers hot and already-extracted
 * data only, so this list is where a cold day is brought back — it used to be a banner on
 * the Events page, which meant the notice competed with the results it was talking about.
 */
export function ArchiveSegments({ segments, canExtract }: ArchiveSegmentsProps) {
  const { t, lang } = useI18n()
  const queryClient = useQueryClient()
  const startChange = useListChange<ArchiveSegment>(['archive-segments'])
  const [startingDay, setStartingDay] = useState<string | null>(null)
  const [error, setError] = useState<string | null>(null)

  /** What is left to do for days whose extraction is over. */
  const finish = useCallback(
    (ended: { status: ArchiveSegment['status'] }[]) => {
      // the server returns a failed segment to cold
      if (ended.some(({ status }) => status === 'cold')) setError(t.settings.extractionFailed)
      if (ended.some(({ status }) => status === 'hydrated')) void queryClient.invalidateQueries({ queryKey: ['events'] })
    },
    [queryClient, t],
  )

  // from the list, not from who pressed the button: another admin, or this one before a reload
  const extracting = segments.filter(isExtracting).map(({ day }) => day).sort()
  const progress = useQuery({
    queryKey: ['archive-extraction', ...extracting],
    queryFn: async () => {
      const changeSegments = startChange()
      const answer = await getHydrationStatus(startOf(extracting[0]), endOf(extracting[extracting.length - 1]))
      if (answer.segments.some((segment) => extracting.includes(segment.day) && !isExtracting(segment))) {
        await changeSegments((list) => list.map((segment) => (isExtracting(segment) ? withStatus(segment, answer) : segment)))
      }
      return answer
    },
    enabled: extracting.length > 0,
    refetchInterval: POLL_INTERVAL_MS,
    gcTime: 0, // an old error must not greet the next extraction of the same day
  })

  const wasExtracting = useRef<string[]>([])
  useEffect(() => {
    finish(segments.filter((segment) => wasExtracting.current.includes(segment.day) && !isExtracting(segment)))
    wasExtracting.current = segments.filter(isExtracting).map(({ day }) => day)
  }, [segments, finish])

  async function extract(day: string) {
    setStartingDay(day)
    setError(null)
    const changeSegments = startChange()
    try {
      const answer = await startHydration(startOf(day), endOf(day))
      // it may be over already, and then the list never shows it as running
      finish(answer.segments.filter((segment) => !isExtracting(segment)))
      await changeSegments((list) => list.map((segment) => withStatus(segment, answer)))
    } catch (cause) {
      setError(cause instanceof Error ? cause.message : String(cause))
    } finally {
      setStartingDay(null)
    }
  }

  if (segments.length === 0) {
    return <p className="text-sm text-fg-muted">{t.settings.noArchivedDays}</p>
  }

  return (
    <div className="flex flex-col gap-3">
      <p className="text-xs text-fg-muted">{t.settings.archivedDaysHint}</p>
      {error && <p className="text-xs wrap-anywhere text-level-error">{error}</p>}
      {progress.error && (
        <ErrorState message={progress.error.message} onRetry={() => void progress.refetch()} />
      )}
      <div className="overflow-x-auto">
      <table className="w-full text-sm max-sm:text-xs">
        <thead>
          <tr className="border-b border-border text-left text-xs text-fg-muted">
            <th className={TH_CLASS}>{t.settings.colDay}</th>
            <th className={TH_CLASS}>{t.settings.colEvents}</th>
            <th className={TH_CLASS}>{t.settings.colSize}</th>
            <th className={TH_CLASS}>{t.settings.colStatus}</th>
            <th />
          </tr>
        </thead>
        <tbody>
          {segments.map((segment) => (
            <tr key={segment.day} className="border-b border-border last:border-b-0">
              <td className={`${TD_CLASS} tabular`}>{segment.day}</td>
              <td className={`${TD_CLASS} tabular`}>{segment.eventCount.toLocaleString(lang)}</td>
              <td className={`${TD_CLASS} tabular`}>{formatBytes(segment.sizeBytes, lang)}</td>
              <td className="py-2 pr-2 sm:pr-3">
                {segment.fileMissing ? (
                  <span className="text-level-error" title={t.settings.segmentFileMissingHint}>
                    {t.settings.segmentFileMissing}
                  </span>
                ) : (
                  <span className={segment.status === 'hydrated' ? 'text-accent' : 'text-fg-muted'}>
                    {t.settings.segmentStatus[segment.status]}
                  </span>
                )}
              </td>
              <td className="h-12 text-right">
                {canExtract && segment.status === 'cold' && !segment.fileMissing && (
                  <Button
                    onClick={() => void extract(segment.day)}
                    disabled={startingDay !== null}
                  >
                    {startingDay === segment.day ? t.settings.extracting : t.settings.extract}
                  </Button>
                )}
              </td>
            </tr>
          ))}
        </tbody>
      </table>
      </div>
    </div>
  )
}
