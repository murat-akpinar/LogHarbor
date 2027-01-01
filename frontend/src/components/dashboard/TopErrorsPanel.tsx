import { useNavigate } from 'react-router-dom'
import type { TopError } from '../../types'
import { useI18n } from '../../i18n'
import { LevelBadge } from '../LevelBadge'
import { errorGroupFilter } from '../../lib/filter'
import { PulsePanel, PulseRow } from './PulsePanel'
import type { PanelQuery } from './PulsePanel'
import { visibleLine } from '../../lib/visibleText'

interface TopErrorsPanelProps {
  query?: PanelQuery
  errors: TopError[]
  from: string
  to: string
}

export function TopErrorsPanel({ query, errors, from, to }: TopErrorsPanelProps) {
  const { t, lang } = useI18n()
  const navigate = useNavigate()

  function openEvents(row: TopError) {
    const params = new URLSearchParams({ from, to, filter: errorGroupFilter(row) })
    navigate(`/events?${params.toString()}`)
  }

  return (
    <PulsePanel query={query} title={t.analysis.topErrors} to="/errors" isEmpty={errors.length === 0} emptyText={t.analysis.noErrors}>
      {errors.map((row) => (
        <PulseRow
          key={`${row.level}\n${row.template}`}
          onClick={() => openEvents(row)}
          left={
            <>
              <LevelBadge level={row.level} />
              <span className="truncate font-mono text-sm text-fg">{visibleLine(row.template)}</span>
            </>
          }
          right={<span className="text-fg-muted">{row.count.toLocaleString(lang)}</span>}
        />
      ))}
    </PulsePanel>
  )
}
