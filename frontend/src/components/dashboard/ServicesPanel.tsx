import { useNavigate } from 'react-router-dom'
import type { ServiceOverview } from '../../types'
import { useI18n } from '../../i18n'
import { formatPercent } from '../../lib/duration'
import { quote } from '../../lib/filter'
import { PulsePanel, PulseRow } from './PulsePanel'
import type { PanelQuery } from './PulsePanel'
import { visibleLine } from '../../lib/visibleText'

interface ServicesPanelProps {
  query?: PanelQuery
  services: ServiceOverview[]
  from: string
  to: string
}

/** Events can carry either spelling, so the deep link matches both (mirrors ServicesPage). */
function serviceFilter(service: string): string {
  return `(service.name = ${quote(service)} or Service = ${quote(service)})`
}

export function ServicesPanel({ query, services, from, to }: ServicesPanelProps) {
  const { t, lang } = useI18n()
  const navigate = useNavigate()

  function openEvents(service: string) {
    const params = new URLSearchParams({ from, to, filter: serviceFilter(service) })
    navigate(`/events?${params.toString()}`)
  }

  return (
    <PulsePanel query={query} title={t.dashboard.serviceHealth} to="/services" isEmpty={services.length === 0} emptyText={t.services.empty}>
      {services.map((row) => {
        const errorPct = row.total > 0 ? (row.errorCount / row.total) * 100 : 0
        return (
          <PulseRow
            key={row.service}
            onClick={() => openEvents(row.service)}
            left={<span className="truncate font-mono text-sm text-fg">{visibleLine(row.service)}</span>}
            right={<span className={errorPct > 0 ? 'text-level-error' : 'text-fg-muted'}>{formatPercent(errorPct, lang)}</span>}
          />
        )
      })}
    </PulsePanel>
  )
}
