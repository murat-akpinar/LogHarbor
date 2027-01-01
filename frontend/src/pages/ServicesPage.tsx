import { useNavigate, useSearchParams } from 'react-router-dom'
import { useServices, useServiceStatus } from '../hooks/useStats'
import { Sparkline } from '../components/Sparkline'
import { ServiceStatusBoard } from '../components/ServiceStatusBoard'
import { LiveRangeControls } from '../components/LiveRangeControls'
import { useLiveRange } from '../hooks/useLiveRange'
import { TrafficPanel } from '../components/traffic/TrafficPanel'
import { Tabs } from '../components/ui/Tabs'
import { SectionBlock } from '../components/ui/SectionBlock'
import { Panel } from '../components/ui/Panel'
import { EmptyState, ErrorState, TableSkeletonBody } from '../components/ui/States'
import { quote } from '../lib/filter'
import { SERIES } from '../lib/series'
import { useI18n } from '../i18n'
import type { ServiceStatusRow } from '../types'
import { visibleText } from '../lib/visibleText'

const ROW_LIMIT = 50
const STATUS_LIMIT = 100

const TH_CLASS = 'px-3 py-2 text-left text-xs font-medium text-fg-muted'
const TD_CLASS = 'px-3 py-2 text-sm text-fg'

/** Events can carry either spelling, so the deep link matches both. */
function serviceFilter(service: string): string {
  return `(service.name = ${quote(service)} or Service = ${quote(service)})`
}

/** The probe's own lowercase schema (docs/service-status.md): one service's whole timeline. */
function probeFilter(row: ServiceStatusRow): string {
  return `Source = 'service-probe' and host = ${quote(row.host)} and service = ${quote(row.service)}`
}

/** What the logs and the host probe say about each service. */
function ServicesOverview() {
  const { t, lang } = useI18n()
  const { range } = useLiveRange()
  const navigate = useNavigate()

  const services = useServices({ ...range, limit: ROW_LIMIT })
  const status = useServiceStatus({ ...range, limit: STATUS_LIMIT })
  const rangeMinutes = Math.max(
    1, (new Date(range.to).getTime() - new Date(range.from).getTime()) / 60_000)

  function openFilter(filter: string) {
    const params = new URLSearchParams({ from: range.from, to: range.to, filter })
    navigate(`/events?${params.toString()}`)
  }

  return (
    <>
      <ServiceStatusBoard
        services={status.data?.services ?? []}
        onOpen={(row) => openFilter(probeFilter(row))}
      />

      <SectionBlock
        icon="services"
        title={t.services.logTraffic}
        meta={(services.data?.services.length ?? 0).toLocaleString(lang)}
      >
        <Panel className="overflow-x-auto">
        {services.error ? (
          <ErrorState className="m-3" message={services.error.message} onRetry={() => services.refetch()} />
        ) : (
        <table className="w-full">
          <thead className="border-b border-border">
            <tr>
              <th className={TH_CLASS}>{t.services.service}</th>
              <th className={`${TH_CLASS} text-right`}>{t.services.rate}</th>
              <th className={`${TH_CLASS} text-right`}>{t.services.errors}</th>
              <th className={`${TH_CLASS} text-right`}>{t.services.p95}</th>
              <th className={TH_CLASS}>{t.services.trend}</th>
            </tr>
          </thead>
          {services.isPending ? (
            <TableSkeletonBody columns={5} />
          ) : (
          <tbody>
            {(services.data?.services ?? []).map((row) => (
              <tr
                key={row.service}
                onClick={() => openFilter(serviceFilter(row.service))}
                className="cursor-pointer border-b border-border last:border-b-0 hover:bg-surface-hover"
              >
                <td className={`${TD_CLASS} font-mono`}>{visibleText(row.service)}</td>
                <td className={`${TD_CLASS} tabular text-right`}>
                  {(row.total / rangeMinutes).toLocaleString(lang, {
                    minimumFractionDigits: 1, maximumFractionDigits: 1,
                  })}
                </td>
                <td className={`${TD_CLASS} tabular text-right ${row.errorCount > 0 ? 'text-level-error' : ''}`}>
                  {((row.errorCount / row.total) * 100).toFixed(1)}%
                </td>
                <td className={`${TD_CLASS} tabular text-right`}>
                  {row.p95ElapsedMs === null ? '—' : `${Math.round(row.p95ElapsedMs).toLocaleString(lang)} ms`}
                </td>
                <td className={TD_CLASS}>
                  <Sparkline
                    filter={serviceFilter(row.service)}
                    color={SERIES.volume}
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
          {services.data?.services.length === 0 && <EmptyState icon="services" title={t.services.empty} />}
        </Panel>
      </SectionBlock>
    </>
  )
}

const TAB_PARAM = 'tab'

export function ServicesPage() {
  const { t } = useI18n()
  // the app's one window: whatever range the reader picked on any page, they still have here
  const { live, range, presetKey, toggleLive, setRange, setPreset } = useLiveRange()
  const [searchParams, setSearchParams] = useSearchParams()
  const active = searchParams.get(TAB_PARAM) === 'traffic' ? 'traffic' : 'overview'

  return (
    <div className="flex h-full flex-col gap-6 overflow-y-auto p-4">
      <div className="flex flex-wrap items-center justify-between gap-3">
        <div className="flex items-center gap-4">
          <h1 className="text-lg font-semibold text-fg">{t.services.title}</h1>
          <Tabs
            name="services"
            tabs={[
              { id: 'overview', label: t.services.tabOverview },
              { id: 'traffic', label: t.services.tabTraffic },
            ]}
            active={active}
            // replace, not push: flipping through tabs should not fill the back button
            onChange={(id) => setSearchParams({ [TAB_PARAM]: id }, { replace: true })}
          />
        </div>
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

      <div
        role="tabpanel"
        id={`services-panel-${active}`}
        aria-labelledby={`services-tab-${active}`}
        className="flex flex-col gap-6"
      >
        {active === 'traffic' ? <TrafficPanel /> : <ServicesOverview />}
      </div>
    </div>
  )
}
