import { useNavigate } from 'react-router-dom'
import { useSlowOperations } from '../../hooks/useStats'
import { useLiveRange } from '../../hooks/useLiveRange'
import { Sparkline } from '../Sparkline'
import { SectionBlock } from '../ui/SectionBlock'
import { Panel } from '../ui/Panel'
import { ErrorState, HeldSpace, TableSkeletonBody } from '../ui/States'
import { formatSpan } from '../../lib/dates'
import { formatDuration, formatFactor } from '../../lib/duration'
import { quote } from '../../lib/filter'
import { LEVEL_CHART } from '../../lib/levels'
import { useI18n } from '../../i18n'
import { visibleLine } from '../../lib/visibleText'

const ROW_LIMIT = 20
// the frontend never overrides the endpoint's `property` default, so the timed message names it
const SLOW_PROPERTY = 'Elapsed'

const TH_CLASS = 'px-3 py-2 text-left text-xs font-medium text-fg-muted'
const TD_CLASS = 'px-3 py-2 text-sm text-fg'

/** ms with locale thousands grouping: 2559 -> "2.559 ms" (tr) / "2,559 ms" (en). */
/** Operations whose p95 left their own baseline behind: the slowdown nobody reported yet. */
export function SlowerThanUsual() {
  const { t, lang } = useI18n()
  const { range } = useLiveRange()
  const navigate = useNavigate()

  const slow = useSlowOperations({ ...range, limit: ROW_LIMIT })

  return (
    <SectionBlock
      icon="analysis"
      title={t.analysis.slowerThanUsual}
      meta={slow.data && !slow.error ? slow.data.operations.length.toLocaleString(lang) : '—'}
    >
      <Panel className="overflow-x-auto">
        <HeldSpace isWaiting={slow.isPending}>
        {slow.error ? (
          <ErrorState className="m-3" message={slow.error.message} onRetry={() => slow.refetch()} />
        ) : (
        <table className="w-full">
          <thead className="border-b border-border">
            <tr>
              <th className={TH_CLASS}>{t.analysis.operation}</th>
              <th className={`${TH_CLASS} text-right`}>{t.analysis.usualP95}</th>
              <th className={`${TH_CLASS} text-right`}>{t.analysis.nowP95}</th>
              <th className={`${TH_CLASS} text-right`}>{t.analysis.slowerFactor}</th>
              <th className={`${TH_CLASS} text-right`}>{t.analysis.count}</th>
              <th className={TH_CLASS}>{t.analysis.trend}</th>
            </tr>
          </thead>
          {slow.isPending ? (
            <TableSkeletonBody columns={6} />
          ) : (
          <tbody>
            {(slow.data?.operations ?? []).map((op) => (
              <tr
                key={op.template}
                onClick={() =>
                  navigate(
                    `/events?${new URLSearchParams({ from: range.from, to: range.to, filter: `@MessageTemplate = ${quote(op.template)}` }).toString()}`,
                  )
                }
                className="cursor-pointer border-b border-border last:border-b-0 hover:bg-surface-hover"
              >
                <td className={`${TD_CLASS} font-mono`} title={visibleLine(op.template)}>
                  <div className="line-clamp-3 max-w-60 sm:max-w-xl break-words">{visibleLine(op.template)}</div>
                </td>
                <td className={`${TD_CLASS} tabular text-right`}>{formatDuration(op.baselineP95, lang)}</td>
                <td className={`${TD_CLASS} tabular text-right`}>{formatDuration(op.currentP95, lang)}</td>
                <td className={`${TD_CLASS} tabular text-right font-medium text-level-warning`}>
                  {formatFactor(op.currentP95 / op.baselineP95, lang)}
                </td>
                <td className={`${TD_CLASS} tabular text-right`}>{op.count}</td>
                <td className={TD_CLASS}>
                  <Sparkline
                    filter={`@MessageTemplate = ${quote(op.template)}`}
                    color={LEVEL_CHART.Warning}
                    from={range.from}
                    to={range.to}
                  />
                </td>
              </tr>
            ))}
          </tbody>
          )}
        </table>
        )}
        {slow.data && slow.data.operations.length > 0 && (
          // the column is headed "Usual p95" and the server decides what usual is — a bounded
          // stretch of recent history, which the reader has no way to know from the number
          <p className="border-t border-border px-3 py-2 text-xs text-fg-subtle">
            {t.analysis.usualMeans(
              formatSpan(
                (new Date(range.from).getTime() - new Date(slow.data.baselineFrom).getTime()) / 1000,
                lang,
              ),
            )}
          </p>
        )}
        {slow.data && slow.data.operations.length === 0 && (
          <p className="px-4 py-10 text-center text-sm text-fg-muted">
            {slow.data.timedOperationCount === 0 ? (
              <>
                {t.analysis.noTimedOpsBefore}
                <span className="font-mono">{SLOW_PROPERTY}</span>
                {t.analysis.noTimedOpsAfter}
              </>
            ) : slow.data.comparableOperationCount === 0 ? (
              t.analysis.noBaselineToCompare
            ) : (
              t.analysis.noSlowOps
            )}
          </p>
        )}
        </HeldSpace>
      </Panel>
    </SectionBlock>
  )
}
