import { Link } from 'react-router-dom'
import type { TrafficRequest } from '../../types'
import { formatDuration } from '../../lib/duration'
import { barFill } from '../../lib/series'
import { quote } from '../../lib/filter'
import { useI18n } from '../../i18n'
import { Panel } from '../ui/Panel'

/** No from/to: they would pin the shared window, and coming back would find Live switched off. */
const traceUrl = (traceId: string) =>
  `/events?${new URLSearchParams({ filter: `@TraceId = ${quote(traceId)}` }).toString()}`

interface RecentRequestsProps {
  requests: TrafficRequest[]
  arrived: TrafficRequest[]
  colorOf: (service: string) => string
}

/** The newest requests, each a link to its own map and replay. */
export function RecentRequests({ requests, arrived, colorOf }: RecentRequestsProps) {
  const { t, lang } = useI18n()
  const longest = Math.max(1, ...requests.map((request) => request.durationMs))
  const isNew = new Set(arrived.map((request) => request.traceId))

  return (
    <Panel className="overflow-hidden">
      <ul>
        {requests.map((request) => (
          <li key={request.traceId} className="border-b border-border last:border-b-0">
            <Link
              to={traceUrl(request.traceId)}
              className={`grid grid-cols-[5rem_minmax(0,1fr)_6rem] items-center gap-x-3 px-3 py-2 text-sm text-fg hover:bg-surface-hover focus-visible:ring-2 focus-visible:ring-accent/40 focus-visible:outline-none focus-visible:ring-inset md:grid-cols-[5rem_minmax(0,1fr)_8rem_6rem] ${
                isNew.has(request.traceId) ? 'animate-tail-in' : ''
              }`}
            >
              <time dateTime={request.start} className="tabular text-xs text-fg-muted">
                {new Date(request.start).toLocaleTimeString(lang)}
              </time>
              <span className="flex min-w-0 gap-2 font-mono">
                <span className="truncate text-fg-muted">{request.service}</span>
                <span className="truncate">{request.name}</span>
              </span>
              <span className="hidden h-2 md:block" aria-hidden="true">
                <span
                  className="block h-full rounded-sm"
                  style={{
                    width: `${Math.max(2, (request.durationMs / longest) * 100)}%`,
                    background: barFill(request.failed ? 'var(--color-level-error)' : colorOf(request.service)),
                  }}
                />
              </span>
              <span
                data-failed={request.failed || undefined}
                className={`tabular text-right ${request.failed ? 'text-level-error' : ''}`}
              >
                {request.failed && <>✕ <span className="sr-only">{t.traffic.requestFailed} </span></>}
                {formatDuration(request.durationMs, lang)}
              </span>
            </Link>
          </li>
        ))}
      </ul>
    </Panel>
  )
}
