import { useNavigate } from 'react-router-dom'
import type { TopError } from '../../types'
import { useTopErrors } from '../../hooks/useStats'
import { useLiveRange } from '../../hooks/useLiveRange'
import { LevelBadge } from '../LevelBadge'
import { Sparkline } from '../Sparkline'
import { SectionBlock } from '../ui/SectionBlock'
import { Panel } from '../ui/Panel'
import { EmptyState, ErrorState, TableSkeletonBody } from '../ui/States'
import { formatTimestamp } from '../../lib/dates'
import { errorGroupFilter } from '../../lib/filter'
import { LEVEL_CHART } from '../../lib/levels'
import { useI18n } from '../../i18n'
import { visibleLine } from '../../lib/visibleText'

const ROW_LIMIT = 20
// baseline window start: anything before this predates the server itself
const BASELINE_START = '2000-01-01T00:00:00.000Z'

const TH_CLASS = 'px-3 py-2 text-left text-xs font-medium text-fg-muted'
const TD_CLASS = 'px-3 py-2 text-sm text-fg'

/** Errors of the window grouped by message template, so one failure is one row whatever its ids. */
export function TopErrorsTable() {
  const { t, lang } = useI18n()
  const { range } = useLiveRange()
  const navigate = useNavigate()

  const errors = useTopErrors({ ...range, limit: ROW_LIMIT })
  // an error group is "new" when it never occurred before the selected range
  // ponytail: baseline is capped at the top 100 groups; rare templates beyond it flag as new
  const baseline = useTopErrors({ from: BASELINE_START, to: range.from, limit: 100 })
  const knownGroups = new Set((baseline.data?.errors ?? []).map((row) => `${row.level}\n${row.template}`))

  function isNew(row: TopError): boolean {
    return baseline.data !== undefined && !knownGroups.has(`${row.level}\n${row.template}`)
  }

  function openEvents(row: TopError) {
    const params = new URLSearchParams({
      from: range.from,
      to: range.to,
      filter: errorGroupFilter(row),
    })
    navigate(`/events?${params.toString()}`)
  }

  return (
    <SectionBlock icon="exceptions" title={t.analysis.topErrors} meta={errors.data && !errors.error ? errors.data.errors.length.toLocaleString(lang) : '—'}>
      <Panel className="overflow-x-auto">
        {!errors.error && (errors.data?.errors.length ?? 0) > 0 && baseline.error && !baseline.data && (
          <ErrorState className="m-3" message={t.analysis.newNotChecked(baseline.error.message)} onRetry={() => baseline.refetch()} />
        )}
        {errors.error ? (
          <ErrorState className="m-3" message={errors.error.message} onRetry={() => errors.refetch()} />
        ) : (
        <table className="w-full">
          <thead className="border-b border-border">
            <tr>
              <th className={TH_CLASS}>
                {t.analysis.messageTemplate}
                {errors.data && baseline.isPending && (
                  <span className="ml-2 font-normal text-fg-subtle">{t.analysis.checkingNew}</span>
                )}
              </th>
              <th className={TH_CLASS}>{t.analysis.level}</th>
              <th className={`${TH_CLASS} text-right`}>{t.analysis.count}</th>
              <th className={TH_CLASS}>{t.analysis.trend}</th>
              <th className={TH_CLASS}>{t.analysis.firstSeen}</th>
              <th className={TH_CLASS}>{t.analysis.lastSeen}</th>
            </tr>
          </thead>
          {errors.isPending ? (
            <TableSkeletonBody columns={6} />
          ) : (
          <tbody>
            {(errors.data?.errors ?? []).map((row) => (
              <tr
                key={`${row.level}\n${row.template}`}
                onClick={() => openEvents(row)}
                className="cursor-pointer border-b border-border last:border-b-0 hover:bg-surface-hover"
              >
                <td className={`${TD_CLASS} font-mono`} title={visibleLine(row.template)}>
                  <div className="flex items-center gap-2">
                    <span className="line-clamp-3 max-w-60 sm:max-w-xl min-w-0 break-words">{visibleLine(row.template)}</span>
                    {isNew(row) && (
                      <span className="shrink-0 rounded border border-accent/30 bg-accent/15 px-1.5 py-0.5 text-xs font-medium text-accent">
                        {t.analysis.newBadge}
                      </span>
                    )}
                  </div>
                </td>
                <td className={TD_CLASS}>
                  <LevelBadge level={row.level} />
                </td>
                <td className={`${TD_CLASS} tabular text-right`}>{row.count}</td>
                <td className={TD_CLASS}>
                  <Sparkline
                    filter={errorGroupFilter(row)}
                    color={LEVEL_CHART[row.level]}
                    from={range.from}
                    to={range.to}
                  />
                </td>
                <td className={`${TD_CLASS} whitespace-nowrap`}>{formatTimestamp(row.firstSeen, lang)}</td>
                <td className={`${TD_CLASS} whitespace-nowrap`}>{formatTimestamp(row.lastSeen, lang)}</td>
              </tr>
            ))}
          </tbody>
          )}
        </table>
        )}
        {errors.data?.errors.length === 0 && <EmptyState icon="exceptions" title={t.analysis.noErrors} />}
      </Panel>
    </SectionBlock>
  )
}
