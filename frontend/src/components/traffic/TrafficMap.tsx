import { useMemo } from 'react'
import type { CSSProperties, KeyboardEvent } from 'react'
import type { Traffic, TrafficRequest, TrafficStop } from '../../types'
import { layoutServiceMap, linkKey, routePath } from '../../lib/serviceMapLayout'
import type { Point } from '../../lib/serviceMapLayout'
import { useI18n } from '../../i18n'
import { StopFrame } from '../ServiceMap'

const FAILED = 'var(--color-level-error)'
const MIN_WIDTH = 1.5
const MAX_WIDTH = 6

/** One hop takes as long as the lh-travel animation in index.css; lh-falter covers its way in that time too. */
const HOP_MS = 700
/** Requests that arrive in one refresh set off one after another, or they would hide each other. */
const APART_MS = 200

interface TrafficMapProps {
  stops: Traffic['stops']
  links: Traffic['links']
  arrived: TrafficRequest[]
  colorOf: (stop: string) => string
  chosen: string | undefined
  /** The figures of this choice are on their way: the boxes stay to hold the focus, without any. */
  isPending: boolean
  /** Undefined when the chosen one is clicked again. */
  onChoose: (stop: string | undefined) => void
}

type Routes = ReturnType<typeof layoutServiceMap>['routes']

/** The way each new request went, one dot a call, the next setting off as the last one lands.
 *  A failed call stops short of what it called, whatever became of the request. */
function Arrivals({ requests, routes }: { requests: TrafficRequest[]; routes: Routes }) {
  return requests.flatMap((request, order) =>
    request.hops.map((hop, step) => {
      const route = routes.get(linkKey(hop))
      return route && (
        <circle
          key={`${request.traceId} ${linkKey(hop)}`}
          data-arrival={request.traceId}
          r={5}
          fill={hop.failed ? FAILED : 'var(--color-fg)'}
          className={`traffic-dot pointer-events-none ${hop.failed ? 'traffic-dot-failed' : ''}`}
          style={{
            offsetPath: `path("${routePath(route)}")`,
            '--delay': `${order * APART_MS + step * HOP_MS}ms`,
          } as CSSProperties}
        />
      )
    }),
  )
}

const NO_FIGURES = { calls: 0, failed: 0, recovered: false }

const isFailing = ({ failed, recovered }: { failed: number; recovered: boolean }) => failed > 0 && !recovered

function StopButton({ stop, label, color, point, chosen, onToggle }: {
  stop: TrafficStop
  label: string
  color: string
  point: Point
  chosen: boolean
  onToggle: () => void
}) {
  function onKeyDown(event: KeyboardEvent) {
    if (event.key !== 'Enter' && event.key !== ' ') return
    event.preventDefault() // space would scroll the page
    onToggle()
  }
  return (
    <g
      role="button"
      tabIndex={0}
      aria-pressed={chosen}
      aria-label={label}
      onClick={onToggle}
      onKeyDown={onKeyDown}
      className="cursor-pointer outline-none [&:focus-visible>rect]:stroke-fg"
    >
      <title>{label}</title>
      <StopFrame
        name={stop.name}
        external={stop.external}
        color={color}
        failed={isFailing(stop)}
        recovered={stop.recovered}
        strong={chosen}
        point={point}
      />
    </g>
  )
}

/** Every request of the window on one map: the busier a call, the thicker its line. */
export function TrafficMap({ stops, links, arrived, colorOf, chosen, isPending, onChoose }: TrafficMapProps) {
  const { t, lang } = useI18n()
  const { at, routes, width, height } = useMemo(() => layoutServiceMap({ stops, links }), [stops, links])
  const busiest = Math.max(1, ...links.map((link) => link.calls))
  const describe = (name: string, { calls, failed, recovered }: { calls: number; failed: number; recovered: boolean }) =>
    isPending ? name : t.traffic.calls(name, calls.toLocaleString(lang), failed.toLocaleString(lang), recovered)
  const figures = isPending ? NO_FIGURES : {}

  return (
    <div
      data-skeleton={isPending ? '' : undefined}
      className={`overflow-x-auto rounded-well bg-surface-inset ${isPending ? 'animate-pulse' : ''}`}
    >
      <svg
        role="group"
        aria-label={t.traffic.mapAria}
        viewBox={`0 0 ${width} ${height}`}
        className="mx-auto block w-full"
        style={{ maxWidth: `${width * 1.4}px`, minWidth: `${width * 0.85}px` }}
      >
        {links.map((link) => ({ ...link, ...figures })).map((link) => (
          <path
            key={linkKey(link)}
            data-link={`${link.from} ${link.to}`}
            data-failed={isFailing(link)}
            d={routePath(routes.get(linkKey(link))!)}
            fill="none"
            stroke={isFailing(link) ? FAILED : colorOf(link.from)}
            strokeWidth={MIN_WIDTH + (MAX_WIDTH - MIN_WIDTH) * (link.calls / busiest)}
            strokeLinecap="round"
            opacity={0.7}
          >
            <title>{describe(`${link.from} → ${link.to}`, link)}</title>
          </path>
        ))}
        <Arrivals requests={arrived} routes={routes} />
        {stops.map((stop) => ({ ...stop, ...figures })).map((stop) => (
          <StopButton
            key={stop.name}
            stop={stop}
            label={describe(stop.name, stop)}
            color={colorOf(stop.name)}
            point={at.get(stop.name)!}
            chosen={stop.name === chosen}
            onToggle={() => onChoose(stop.name === chosen ? undefined : stop.name)}
          />
        ))}
      </svg>
    </div>
  )
}
