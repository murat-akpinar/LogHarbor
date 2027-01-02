import { HEALTH_POLL_MS, useHealth } from '../../hooks/useHealth'
import { useI18n } from '../../i18n'
import type { Messages } from '../../i18n/en'
import { formatBytes } from '../../lib/bytes'
import { formatTimestamp } from '../../lib/dates'
import { readHealth } from '../../lib/health'
import { visibleLine } from '../../lib/visibleText'
import type { Health } from '../../types'
import { Button } from '../ui/Button'
import { Figure } from '../ui/Figure'
import { Panel } from '../ui/Panel'
import { Skeleton } from '../ui/States'

// one poll, and the 30 s a request may take (api/client.ts)
const HEALTH_MAX_AGE_MS = HEALTH_POLL_MS + 31_000

type Tone = 'good' | 'bad' | 'unsure'

interface Verdict {
  tone: Tone
  title: string
  detail: string
}

/** What a 503 of /healthz says is wrong (HealthEndpoints.cs); empty when it does not say. */
function healthReason(found: Health, t: Messages): string {
  const reasons = [
    found.writable === false && t.settings.healthNotWritable,
    found.roomForABatch === false && t.settings.healthDiskFull,
  ].filter(Boolean)
  // may be an old failure, so it is the reason only when there is no other
  if (reasons.length === 0 && found.lastWriteFailure) return t.settings.healthWriteFailed
  return reasons.join(' ')
}

/** The health answer a failed request came with. One that says "ok" contradicts the failure, so it is none. */
function answerIn(problem: Error | null): Health | null {
  const health = readHealth(problem?.cause)
  return health?.status === 'ok' ? null : health
}

/** `fallback` is what to say of a problem the answer does not explain. */
function judge(health: Health, t: Messages, fallback = ''): Verdict {
  if (health.status === 'ok') return { tone: 'good', title: t.settings.healthOk, detail: t.settings.healthOkDetail }
  if (health.status === 'degraded') {
    return { tone: 'bad', title: t.settings.healthDegraded, detail: healthReason(health, t) || fallback }
  }
  return { tone: 'unsure', title: visibleLine(health.status) || '—', detail: t.settings.healthUnknown }
}

const MARK_CLASS: Record<Tone, string> = {
  good: 'bg-accent/12 text-accent ring-accent/20',
  bad: 'bg-level-error/12 text-level-error ring-level-error/20',
  unsure: 'bg-fg/10 text-fg-muted ring-fg/15',
}

const MARK_PATH: Record<Tone, string> = {
  good: 'm5 12.5 4.5 4.5L19 7.5',
  bad: 'M12 5v9M12 18.5v.01',
  unsure: 'M9 9a3 3 0 1 1 4.2 2.7c-.8.4-1.2 1-1.2 1.8v.5M12 18v.01',
}

function Mark({ tone }: { tone: Tone }) {
  return (
    <span
      className={`flex size-11 shrink-0 items-center justify-center rounded-full ring-1 ${MARK_CLASS[tone]}`}
      aria-hidden="true"
    >
      <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2.2" strokeLinecap="round" strokeLinejoin="round" className="size-6">
        <path d={MARK_PATH[tone]} />
      </svg>
    </span>
  )
}

/** What is known now: the verdict, the figures to show with it, and whether those are from an older answer. */
function useVerdict(t: Messages) {
  const {
    data: health, error, failureReason, refetch, fetchStatus, failureCount, dataUpdatedAt,
  } = useHealth(HEALTH_POLL_MS)
  // a 503 is an answer, so it counts from the first one on and not only after the retries
  const problem = error ?? failureReason
  const refusal = answerIn(problem)
  // the numbers of the last answer stay, its "ok" does not: a server that is not answering would read as
  // healthy. An answer too old to come from the last poll is one from before the tab was hidden
  const isCurrent = !problem && failureCount === 0 && fetchStatus !== 'paused'
    && Date.now() - dataUpdatedAt < HEALTH_MAX_AGE_MS
  // without a session a 503 brings its verdict only
  const figures = refusal?.eventCount === undefined ? health : refusal

  function verdict(): Verdict | null {
    if (refusal) return judge(refusal, t, problem?.message)
    if (error) return { tone: 'bad', title: t.settings.healthUnread, detail: error.message }
    if (!health) return null
    if (!isCurrent) return { tone: 'unsure', title: t.settings.healthOutdated, detail: '' }
    return judge(health, t)
  }

  return {
    verdict: verdict(),
    figures,
    answeredAt: dataUpdatedAt,
    isOld: !!health && figures === health && !isCurrent,
    isPending: !figures && !refusal && !error,
    retry: problem ? () => void refetch() : undefined,
  }
}

function VerdictPanel({ verdict, notes, retry }: { verdict: Verdict | null; notes: string[]; retry?: () => void }) {
  const { t } = useI18n()
  const isBad = verdict?.tone === 'bad'
  return (
    <Panel className="flex flex-wrap items-center gap-x-4 gap-y-3 p-4">
      {verdict ? (
        <>
          <Mark tone={verdict.tone} />
          <div role={isBad ? 'alert' : 'status'} className="min-w-52 flex-1">
            <p className={`text-lg font-semibold wrap-anywhere ${isBad ? 'text-level-error' : 'text-fg'}`}>
              {verdict.title}
            </p>
            {verdict.detail && <p className="text-sm wrap-anywhere text-fg">{verdict.detail}</p>}
            {notes.map((note) => <p key={note} className="mt-0.5 text-xs text-fg-muted">{note}</p>)}
          </div>
          {retry && <Button onClick={retry} className="shrink-0 max-sm:ml-15">{t.common.retry}</Button>}
        </>
      ) : (
        <>
          <Skeleton className="size-11 rounded-full" />
          <div className="flex h-11.5 flex-1 flex-col justify-center gap-2">
            <Skeleton className="h-4 w-28" />
            <Skeleton className="h-3 w-48" />
          </div>
        </>
      )}
    </Panel>
  )
}

function HealthFigures({ figures, isPending, isOld }: { figures?: Health; isPending: boolean; isOld: boolean }) {
  const { t, lang } = useI18n()
  const valueClassName = isOld ? 'text-fg-muted' : 'text-fg'
  const size = (bytes?: number) => (bytes === undefined ? '—' : formatBytes(bytes, lang))
  return (
    <dl className="grid grid-cols-2 gap-2 sm:grid-cols-3">
      <Figure
        label={t.settings.freeDisk}
        isPending={isPending}
        className="max-sm:col-span-2"
        valueClassName={figures?.roomForABatch === false ? 'text-level-error' : valueClassName}
        value={figures && figures.freeDiskBytes === undefined
          ? <span className="text-sm font-normal text-fg-muted">{t.settings.freeDiskUnknown}</span>
          : size(figures?.freeDiskBytes)}
      />
      <Figure
        label={t.settings.dbSize}
        isPending={isPending}
        valueClassName={valueClassName}
        value={size(figures?.dbSizeBytes)}
      />
      <Figure
        label={t.settings.events}
        isPending={isPending}
        valueClassName={valueClassName}
        value={figures?.eventCount?.toLocaleString(lang) ?? '—'}
      />
    </dl>
  )
}

/** Whether LogHarbor itself is well and can store logs, and how much room it has left. */
export function HealthCard() {
  const { t, lang } = useI18n()
  const { verdict, figures, answeredAt, isOld, isPending, retry } = useVerdict(t)
  const failedAt = figures?.lastWriteFailure
  const notes = [
    ...(isOld ? [t.settings.healthOldFigures(formatTimestamp(new Date(answeredAt).toISOString(), lang))] : []),
    ...(failedAt ? [t.settings.healthLastFailure(formatTimestamp(failedAt, lang))] : []),
  ]
  return (
    <div className="flex flex-col gap-2">
      <VerdictPanel verdict={verdict} notes={notes} retry={retry} />
      <HealthFigures figures={figures} isPending={isPending} isOld={isOld} />
    </div>
  )
}
