import { useMemo } from 'react'
import { useSearchParams } from 'react-router-dom'
import type { Traffic, TrafficRequest } from '../../types'
import { useTraffic } from '../../hooks/useStats'
import { useLiveRange } from '../../hooks/useLiveRange'
import { useArrivals } from '../../hooks/useArrivals'
import { formatDuration } from '../../lib/duration'
import { formatTimestamp } from '../../lib/dates'
import { SERIES, STOP_COLORS } from '../../lib/series'
import { useI18n } from '../../i18n'
import { StatTile } from '../StatTile'
import { SectionBlock } from '../ui/SectionBlock'
import { Select } from '../ui/Select'
import { EmptyState, ErrorState, Skeleton } from '../ui/States'
import { RecentRequests } from './RecentRequests'
import { MapLegend } from './MapLegend'
import { TrafficMap } from './TrafficMap'

const APP_PARAM = 'app'
const BUCKETS = 30

const percent = (part: number, whole: number) => (whole === 0 ? 0 : (part / whole) * 100)

function Figures({ traffic }: { traffic: Traffic }) {
  const { t, lang } = useI18n()
  const { requests, buckets } = traffic
  const minutes = Math.max(1 / 60, (Date.parse(traffic.to) - Date.parse(traffic.from)) / 60_000)
  return (
    <div className="grid grid-cols-1 gap-3 sm:grid-cols-3">
      <StatTile
        label={t.traffic.rate}
        value={(requests.total / minutes).toLocaleString(lang, { maximumFractionDigits: 1 })}
        icon="requests"
        trend={buckets.map((bucket) => bucket.total)}
        trendColor={SERIES.volume}
        index={0}
      />
      <StatTile
        label={t.traffic.failed}
        value={`${percent(requests.failed, requests.total).toFixed(1)}%`}
        icon="exceptions"
        plate="error"
        trend={buckets.map((bucket) => percent(bucket.failed, bucket.total))}
        trendColor={SERIES.errors}
        index={1}
        help={t.traffic.failedHelp}
      />
      <StatTile
        label={t.traffic.p95}
        value={formatDuration(requests.p95Ms, lang)}
        icon="queries"
        plate="warning"
        trend={buckets.map((bucket) => bucket.p95Ms ?? 0)}
        trendColor={SERIES.p95}
        index={2}
        help={t.traffic.p95Help}
      />
    </div>
  )
}

interface ChoiceProps {
  chosen: string | undefined
  onChoose: (stop: string | undefined) => void
}

/** Which application is on screen, and what the page cannot show about it. */
function Choice({ traffic, chosen, onChoose }: ChoiceProps & { traffic: Traffic | undefined }) {
  const { t, lang } = useI18n()
  // a database chosen on the map, or an application that has gone quiet, still has to be shown
  // as the choice
  const applications = traffic?.applications ?? []
  const options = chosen && !applications.includes(chosen) ? [...applications, chosen] : applications
  return (
    <div className="flex flex-wrap items-center gap-x-4 gap-y-2">
      <label className="flex items-center gap-2 text-sm text-fg-muted">
        {t.traffic.application}
        <Select value={chosen ?? ''} onChange={(event) => onChoose(event.target.value || undefined)} className="max-w-64">
          <option value="">{t.traffic.allApplications}</option>
          {options.map((name) => (
            <option key={name} value={name}>{name}</option>
          ))}
        </Select>
      </label>
      <p className="text-xs text-fg-subtle">{t.traffic.onlyTraces}</p>
      {traffic?.truncated && (
        <p role="status" className="text-xs text-level-warning">
          {t.traffic.truncated(formatTimestamp(traffic.from, lang))}
        </p>
      )}
    </div>
  )
}

function Pictures({ traffic, arrived, chosen, onChoose }: ChoiceProps & { traffic: Traffic; arrived: TrafficRequest[] }) {
  const { t } = useI18n()
  const colorOf = useMemo(() => {
    const colors = new Map((traffic.applications).map((name, index) => [name, STOP_COLORS[index]]))
    // past the last colour an application is grey, for the reason given in SpanTrace
    return (name: string) => colors.get(name) ?? 'var(--color-chart-line)'
  }, [traffic.applications])

  return (
    <>
      <Figures traffic={traffic} />
      <SectionBlock title={t.traffic.map} index={1}>
        {traffic.mapTooLarge ? (
          <EmptyState title={t.traffic.mapTooLarge} />
        ) : (
          <>
            <TrafficMap
              stops={traffic.stops}
              links={traffic.links}
              arrived={arrived}
              colorOf={colorOf}
              chosen={chosen}
              onChoose={onChoose}
            />
            <MapLegend />
          </>
        )}
      </SectionBlock>
      <SectionBlock title={t.traffic.recent} index={2}>
        <RecentRequests requests={traffic.recent} arrived={arrived} colorOf={colorOf} />
      </SectionBlock>
    </>
  )
}

/** All traced requests at once, or those of one application, while they happen. */
export function TrafficPanel() {
  const { t } = useI18n()
  const { live, range, presetKey } = useLiveRange()
  const [searchParams, setSearchParams] = useSearchParams()
  const chosen = searchParams.get(APP_PARAM) || undefined

  const query = useTraffic({ ...range, stop: chosen, buckets: BUCKETS })
  const traffic = query.data
  const current = live && !query.isPlaceholderData ? traffic?.recent : undefined
  const arrived = useArrivals(current, JSON.stringify([chosen, live, presetKey]))

  function choose(stop: string | undefined) {
    setSearchParams((previous) => {
      const next = new URLSearchParams(previous)
      if (stop) next.set(APP_PARAM, stop)
      else next.delete(APP_PARAM)
      return next
    }, { replace: true })
  }

  return (
    <>
      <Choice traffic={traffic} chosen={chosen} onChoose={choose} />

      {query.error && <ErrorState message={query.error.message} onRetry={() => query.refetch()} />}
      {query.isPending && (
        <>
          <Skeleton className="h-28" />
          <Skeleton className="h-64" />
        </>
      )}
      {traffic && traffic.requests.total === 0 && <EmptyState icon="services" title={t.traffic.empty} />}
      {traffic && traffic.requests.total > 0 && (
        <Pictures traffic={traffic} arrived={arrived} chosen={chosen} onChoose={choose} />
      )}
    </>
  )
}
