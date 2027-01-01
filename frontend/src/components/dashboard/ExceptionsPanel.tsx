import type { TopException } from '../../types'
import { useI18n } from '../../i18n'
import { PulsePanel, PulseRow } from './PulsePanel'
import type { PanelQuery } from './PulsePanel'
import { visibleLine } from '../../lib/visibleText'

interface ExceptionsPanelProps {
  query?: PanelQuery
  exceptions: TopException[]
}

// There is no @ExceptionType query builtin, so rows aren't individually deep-linked; the
// header link opens the Errors page, where a row opens on its latest occurrence.
export function ExceptionsPanel({ query, exceptions }: ExceptionsPanelProps) {
  const { t, lang } = useI18n()
  return (
    <PulsePanel
      query={query}
      title={t.analysis.topExceptions}
      to="/errors"
      isEmpty={exceptions.length === 0}
      emptyText={t.analysis.noExceptions}
    >
      {exceptions.map((row) => (
        <PulseRow
          key={row.type}
          left={<span className="truncate font-mono text-sm text-fg">{visibleLine(row.type)}</span>}
          right={<span className="text-fg-muted">{row.count.toLocaleString(lang)}</span>}
        />
      ))}
    </PulsePanel>
  )
}
