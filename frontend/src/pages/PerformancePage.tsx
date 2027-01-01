import { useSearchParams } from 'react-router-dom'
import { LiveRangeControls } from '../components/LiveRangeControls'
import { QueriesTab } from '../components/queries/QueriesTab'
import { RequestsTab } from '../components/requests/RequestsTab'
import { Tabs } from '../components/ui/Tabs'
import { useLiveRange } from '../hooks/useLiveRange'
import { useI18n } from '../i18n'

const TAB_PARAM = 'tab'
const QUERIES = 'queries'

export function PerformancePage() {
  const { t } = useI18n()
  // the app's one window: whatever range the reader picked on any page, they still have here
  const { live, range, presetKey, toggleLive, setRange, setPreset } = useLiveRange()
  const [searchParams, setSearchParams] = useSearchParams()
  const active = searchParams.get(TAB_PARAM) === QUERIES ? QUERIES : 'requests'

  return (
    <div className="flex h-full flex-col gap-4 overflow-y-auto p-4">
      <div className="flex flex-wrap items-center justify-between gap-3">
        <h1 className="text-lg font-semibold text-fg">{t.nav.performance}</h1>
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

      <Tabs
        name="performance"
        tabs={[
          { id: 'requests', label: t.requests.title },
          { id: QUERIES, label: t.queries.title },
        ]}
        active={active}
        // replace, not push: flipping through tabs should not fill the back button
        onChange={(id) => setSearchParams({ [TAB_PARAM]: id }, { replace: true })}
      />

      {/* the queries scroll inside their two halves, so their panel takes what height is left;
          the requests are a page that scrolls */}
      <div
        role="tabpanel"
        id={`performance-panel-${active}`}
        aria-labelledby={`performance-tab-${active}`}
        className={active === QUERIES ? 'flex min-h-0 flex-1 flex-col' : undefined}
      >
        {active === QUERIES ? <QueriesTab /> : <RequestsTab />}
      </div>
    </div>
  )
}
