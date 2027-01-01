import { useNavigate } from 'react-router-dom'
import { useSlowOperations } from '../hooks/useStats'
import { Sparkline } from '../components/Sparkline'
import { LiveRangeControls } from '../components/LiveRangeControls'
import { useLiveRange } from '../hooks/useLiveRange'
import { SectionBlock } from '../components/ui/SectionBlock'
import { Panel } from '../components/ui/Panel'
import { ErrorState, TableSkeletonBody } from '../components/ui/States'
import { formatSpan } from '../lib/dates'
import { quote } from '../lib/filter'
import { LEVEL_CHART } from '../lib/levels'
import { useI18n } from '../i18n'
import { visibleText } from '../lib/visibleText'

const ROW_LIMIT = 20
// the frontend never overrides the endpoint's `property` default, so the timed message names it
const SLOW_PROPERTY = 'Elapsed'

const TH_CLASS = 'px-3 py-2 text-left text-xs font-medium text-fg-muted'
const TD_CLASS = 'px-3 py-2 text-sm text-fg'

/** ms with locale thousands grouping: 2559 -> "2.559 ms" (tr) / "2,559 ms" (en). */
function formatMs(ms: number, locale: string): string {
  return `${Math.round(ms).toLocaleString(locale)} ms`
}

export function AnalysisPage() {
  const { t, lang } = useI18n()
  // the app's one window: whatever range the reader picked on any page, they still have here
  const { live, range, presetKey, toggleLive, setRange, setPreset } = useLiveRange()
  const navigate = useNavigate()

  const slow = useSlowOperations({ ...range, limit: ROW_LIMIT })

  return (
    <div className="flex h-full flex-col gap-6 overflow-y-auto p-4">
      <div className="flex items-center justify-between">
        <h1 className="text-lg font-semibold text-fg">{t.analysis.title}</h1>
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

      <SectionBlock
        icon="analysis"
        title={t.analysis.slowerThanUsual}
        meta={(slow.data?.operations.length ?? 0).toLocaleString(lang)}
        to="/requests"
        linkLabel={t.dashboard.viewAll}
      >
        <Panel className="overflow-x-auto">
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
              <TableSkeletonBody columns={5} />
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
                  <td className={`${TD_CLASS} font-mono`}>{visibleText(op.template)}</td>
                  <td className={`${TD_CLASS} tabular text-right`}>{formatMs(op.baselineP95, lang)}</td>
                  <td className={`${TD_CLASS} tabular text-right`}>{formatMs(op.currentP95, lang)}</td>
                  <td className={`${TD_CLASS} tabular text-right font-medium text-level-warning`}>
                    {(op.currentP95 / op.baselineP95).toFixed(1)}×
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
        </Panel>
      </SectionBlock>
    </div>
  )
}
