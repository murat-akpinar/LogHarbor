import { useMemo } from 'react'
import { useSearchParams } from 'react-router-dom'
import type { Traffic, TrafficRequest } from '../../types'
import { useTraffic } from '../../hooks/useStats'
import { useLiveRange } from '../../hooks/useLiveRange'
import { useArrivals } from '../../hooks/useArrivals'
import { formatDuration, formatPercent } from '../../lib/duration'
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

const PROJECT_PARAM = 'project'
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
        value={formatPercent(percent(requests.failed, requests.total), lang)}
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

interface ProjectChoiceProps {
  /** Empty for the applications that name no project, undefined for all of them. */
  project: string | undefined
  onChooseProject: (project: string | undefined) => void
}

function ProjectSelect({ projects, project, onChooseProject }: ProjectChoiceProps & { projects: string[] }) {
  const { t } = useI18n()
  const named = projects.filter((name) => name !== '')
  if (project && !named.includes(project)) named.push(project)
  // nobody who names no projects has to wonder what the list is for
  if (named.length === 0 && project === undefined) return null
  const options = projects.includes('') || project === '' ? [...named, ''] : named
  return (
    <label className="flex items-center gap-2 text-sm text-fg-muted">
      {t.traffic.project}
      {/* "=" keeps the empty name apart from no choice at all */}
      <Select
        value={project === undefined ? '' : `=${project}`}
        onChange={(event) => onChooseProject(event.target.value === '' ? undefined : event.target.value.slice(1))}
        className="max-w-64"
      >
        <option value="">{t.traffic.allProjects}</option>
        {options.map((name) => (
          <option key={name} value={`=${name}`}>{name || t.traffic.noProject}</option>
        ))}
      </Select>
    </label>
  )
}

/** Which project and application are on screen, and what the page cannot show about them. */
function Choice({ traffic, chosen, onChoose, ...projectChoice }: ChoiceProps & ProjectChoiceProps & {
  traffic: Traffic | undefined
}) {
  const { t, lang } = useI18n()
  // a database chosen on the map, or an application that has gone quiet, still has to be shown
  // as the choice
  const applications = traffic?.applications ?? []
  const options = chosen && !applications.includes(chosen) ? [...applications, chosen] : applications
  return (
    <div className="flex flex-wrap items-center gap-x-4 gap-y-2">
      <ProjectSelect projects={traffic?.projects ?? []} {...projectChoice} />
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
  const project = searchParams.get(PROJECT_PARAM) ?? undefined
  const chosen = searchParams.get(APP_PARAM) || undefined

  const query = useTraffic({ ...range, project, stop: chosen, buckets: BUCKETS })
  const traffic = query.data
  const current = live && !query.isPlaceholderData ? traffic?.recent : undefined
  const arrived = useArrivals(current, JSON.stringify([project ?? null, chosen, live, presetKey]))

  function choose(stop: string | undefined) {
    setSearchParams((previous) => {
      const next = new URLSearchParams(previous)
      if (stop) next.set(APP_PARAM, stop)
      else next.delete(APP_PARAM)
      return next
    }, { replace: true })
  }

  function chooseProject(next: string | undefined) {
    setSearchParams((previous) => {
      const params = new URLSearchParams(previous)
      if (next === undefined) params.delete(PROJECT_PARAM)
      else params.set(PROJECT_PARAM, next)
      // the application belonged to the project before this one
      params.delete(APP_PARAM)
      return params
    }, { replace: true })
  }

  return (
    <>
      <Choice traffic={traffic} chosen={chosen} onChoose={choose} project={project} onChooseProject={chooseProject} />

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
