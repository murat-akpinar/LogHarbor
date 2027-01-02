import { Fragment, useState } from 'react'
import { useTopExceptions } from '../hooks/useStats'
import { LiveRangeControls } from '../components/LiveRangeControls'
import { useLiveRange } from '../hooks/useLiveRange'
import { TopErrorsTable } from '../components/errors/TopErrorsTable'
import { ExceptionContextPanel } from '../components/exceptions/ExceptionContextPanel'
import { Sparkline } from '../components/Sparkline'
import { SectionBlock } from '../components/ui/SectionBlock'
import { Panel } from '../components/ui/Panel'
import { EmptyState, ErrorState, TableSkeletonBody } from '../components/ui/States'
import { formatTimestamp } from '../lib/dates'
import { exceptionOfType } from '../lib/filter'
import { SERIES } from '../lib/series'
import { useI18n } from '../i18n'
import { visibleLine } from '../lib/visibleText'

const ROW_LIMIT = 50
// baseline window start: anything before this predates the server itself
const BASELINE_START = '2000-01-01T00:00:00.000Z'

const TH_CLASS = 'px-3 py-2 text-left text-xs font-medium text-fg-muted'
const TD_CLASS = 'px-3 py-2 text-sm text-fg'

/** One row per exception type; a row opens on its latest occurrence and what surrounded it. */
function ExceptionsTable() {
  const { t, lang } = useI18n()
  const { range } = useLiveRange()
  const [expandedType, setExpandedType] = useState<string | null>(null)

  const exceptions = useTopExceptions({ ...range, limit: ROW_LIMIT })
  const rows = exceptions.data?.exceptions ?? []
  // Which of these is new is the question this page gets asked every morning, and it is
  // answerable out of the data already stored: a type that never occurred before the window
  // is new in it. Same baseline query TopErrorsTable uses for error templates, capped the same way —
  // a type rarer than the top hundred of all time flags as new.
  const baseline = useTopExceptions({ from: BASELINE_START, to: range.from, limit: 100 })
  const knownTypes = new Set((baseline.data?.exceptions ?? []).map((row) => row.type))

  function isNew(type: string): boolean {
    return baseline.data !== undefined && !knownTypes.has(type)
  }
  const total = rows.reduce((sum, row) => sum + row.count, 0)

  return (
    <SectionBlock icon="exceptions" title={t.exceptions.title} meta={exceptions.data && !exceptions.error ? rows.length.toLocaleString(lang) : '—'}>
      {exceptions.data && (
        <p className="mb-3 px-2 pt-1 text-xl font-semibold text-fg">{t.exceptions.headline(total)}</p>
      )}
      <Panel className="overflow-x-auto">
      {!exceptions.error && rows.length > 0 && baseline.error && !baseline.data && (
        <ErrorState className="m-3" message={t.analysis.newNotChecked(baseline.error.message)} onRetry={() => baseline.refetch()} />
      )}
      {exceptions.error ? (
        <ErrorState className="m-3" message={exceptions.error.message} onRetry={() => exceptions.refetch()} />
      ) : (
      <table className="w-full">
        <thead className="border-b border-border">
          <tr>
            <th className={TH_CLASS}>
              {t.analysis.exceptionType}
              {exceptions.data && baseline.isPending && (
                <span className="ml-2 font-normal text-fg-subtle">{t.analysis.checkingNew}</span>
              )}
            </th>
            <th className={TH_CLASS}>{t.exceptions.source}</th>
            <th className={`${TH_CLASS} text-right`}>{t.analysis.count}</th>
            <th className={TH_CLASS}>{t.analysis.trend}</th>
            <th className={TH_CLASS}>{t.analysis.firstSeen}</th>
            <th className={TH_CLASS}>{t.analysis.lastSeen}</th>
          </tr>
        </thead>
        {exceptions.isPending ? (
          <TableSkeletonBody columns={6} />
        ) : (
        <tbody>
          {rows.map((row) => (
            <Fragment key={row.type}>
              <tr
                onClick={() => setExpandedType(expandedType === row.type ? null : row.type)}
                className="cursor-pointer border-b border-border last:border-b-0 hover:bg-surface-hover"
              >
                <td className={`${TD_CLASS} font-mono`} title={visibleLine(row.type)}>
                  <div className="flex items-center gap-2">
                    <span className="max-w-60 sm:max-w-xl truncate">{visibleLine(row.type)}</span>
                    {isNew(row.type) && (
                      <span className="shrink-0 rounded border border-accent/30 bg-accent/15 px-1.5 py-0.5 text-xs font-medium text-accent">
                        {t.analysis.newBadge}
                      </span>
                    )}
                  </div>
                </td>
                <td className={`${TD_CLASS} max-w-48 truncate font-mono text-xs text-fg-muted`} title={row.location ? visibleLine(row.location) : undefined}>
                  {row.location ? visibleLine(row.location) : '—'}
                </td>
                <td className={`${TD_CLASS} tabular text-right`}>{row.count.toLocaleString(lang)}</td>
                <td className={TD_CLASS}>
                  <Sparkline
                    filter={exceptionOfType(row.type)}
                    color={SERIES.errors}
                    from={range.from}
                    to={range.to}
                  />
                </td>
                <td className={`${TD_CLASS} whitespace-nowrap`}>{formatTimestamp(row.firstSeen, lang)}</td>
                <td className={`${TD_CLASS} whitespace-nowrap`}>{formatTimestamp(row.lastSeen, lang)}</td>
              </tr>
              {expandedType === row.type && (
                <tr className="border-b border-border last:border-b-0">
                  <td colSpan={6} className="p-0">
                    <ExceptionContextPanel type={row.type} from={range.from} to={range.to} />
                  </td>
                </tr>
              )}
            </Fragment>
          ))}
        </tbody>
        )}
      </table>
      )}
        {exceptions.data && rows.length === 0 && (
          <EmptyState icon="exceptions" title={t.analysis.noExceptions} />
        )}
      </Panel>
    </SectionBlock>
  )
}

export function ErrorsPage() {
  const { t } = useI18n()
  // the app's one window: whatever range the reader picked on any page, they still have here
  const { live, range, presetKey, toggleLive, setRange, setPreset } = useLiveRange()

  return (
    <div className="flex h-full flex-col gap-6 overflow-y-auto p-4">
      <div className="flex flex-wrap items-center justify-between gap-3">
        <h1 className="text-lg font-semibold text-fg">{t.nav.errors}</h1>
        <LiveRangeControls
          live={live}
          onToggleLive={toggleLive}
          from={range.from}
          to={range.to}
          presetKey={presetKey}
          onRangeChange={setRange}
          onPreset={setPreset}
        />
      </div>

      {/* one child of the scroller, or a page taller than the window squeezes its placeholders */}
      <div className="flex flex-col gap-6">
        <TopErrorsTable />
        <ExceptionsTable />
      </div>
    </div>
  )
}
