import { useMemo } from 'react'
import { stateAt } from '../lib/serviceMap'
import type { Link, ServiceMap as Map_, Stop, Visit } from '../lib/serviceMap'
import { STOP_H, STOP_W, layoutServiceMap, linkKey, pointOn, routePath } from '../lib/serviceMapLayout'
import type { Curve, Point } from '../lib/serviceMapLayout'
import { useI18n } from '../i18n'

/** Longer names are cut here and given whole in the stop's tooltip. */
const MAX_LABEL = 14

const FAILED = 'var(--color-level-error)'
const WORKING = 'var(--color-accent)'

interface ServiceMapProps {
  map: Map_
  /** The colour a stop's bars are drawn in below, so the two pictures read as one. */
  colorOf: (stop: string) => string
  /** Same clock as the visits; null shows the finished journey. */
  atMs: number | null
}

/** Out during the first half of a call and back during the second: a call is a round trip, and
 *  how slowly its dot moves is how long it took. */
function tripPosition(visit: Visit, atMs: number): number {
  const progress = (atMs - visit.startMs) / (visit.endMs - visit.startMs)
  return progress < 0.5 ? progress * 2 : 2 - progress * 2
}

const failedBy = (visits: Visit[], atMs: number | null) =>
  visits.some((visit) => visit.error && (atMs === null || visit.startMs <= atMs))

function LinkLine({ link, color, route, atMs }: {
  link: Link
  color: string
  route: Curve[]
  atMs: number | null
}) {
  const state = stateAt(link.visits, atMs)
  const stroke = failedBy(link.visits, atMs) ? FAILED : color
  const travelling = atMs === null ? [] : link.visits.filter((visit) => visit.startMs <= atMs && atMs < visit.endMs)
  return (
    <g data-link={`${link.from} ${link.to}`}>
      <path
        d={routePath(route)}
        fill="none"
        stroke={state === 'ahead' ? 'var(--color-border-strong)' : stroke}
        strokeWidth={state === 'visiting' ? 3 : 2}
        strokeLinecap="round"
        opacity={state === 'behind' && atMs !== null ? 0.6 : 1}
      />
      {travelling.map((visit, index) => {
        const point = pointOn(route, tripPosition(visit, atMs!))
        return <circle key={index} cx={point.x} cy={point.y} r={5} fill="var(--color-fg)" stroke={stroke} strokeWidth={2} />
      })}
    </g>
  )
}

/** The box itself, the same on the map of one trace and on the map of all traffic. */
export function StopFrame({ name, external, color, failed, recovered = false, strong, point }: {
  name: string
  external: boolean
  color: string
  failed: boolean
  /** Failed earlier and works again. */
  recovered?: boolean
  /** The one being visited, or the one chosen. */
  strong: boolean
  point: Point
}) {
  const stroke = failed ? FAILED : color
  const label = name.length > MAX_LABEL ? `${name.slice(0, MAX_LABEL - 1)}…` : name
  return (
    <>
      <rect
        x={point.x}
        y={point.y - STOP_H / 2}
        width={STOP_W}
        height={STOP_H}
        rx={8}
        fill={`color-mix(in oklab, ${stroke} ${strong ? 34 : 12}%, var(--color-bg))`}
        stroke={stroke}
        strokeWidth={strong ? 2.5 : 1.5}
        // what reported nothing itself is drawn as an outline of what its caller saw
        strokeDasharray={external ? '4 3' : undefined}
      />
      <text
        x={point.x + STOP_W / 2}
        y={point.y}
        textAnchor="middle"
        dominantBaseline="central"
        className="fill-fg font-mono text-[11px]"
      >
        {failed && <tspan fill={FAILED}>✕ </tspan>}
        {!failed && recovered && <tspan fill={WORKING}>✓ </tspan>}
        {label}
      </text>
    </>
  )
}

function StopBox({ stop, color, point, atMs }: { stop: Stop; color: string; point: Point; atMs: number | null }) {
  const { t } = useI18n()
  const state = stateAt(stop.visits, atMs)
  const failed = failedBy(stop.visits, atMs)
  return (
    <g data-stop={stop.name} data-state={state} data-failed={failed} opacity={state === 'ahead' ? 0.35 : 1}>
      <title>{t.trace.stopTitle(stop.name, stop.visits.length, failed)}</title>
      <StopFrame
        name={stop.name}
        external={stop.external}
        color={color}
        failed={failed}
        strong={state === 'visiting'}
        point={point}
      />
    </g>
  )
}

/** The request's journey: every stop it made and the calls between them. */
export function ServiceMap({ map, colorOf, atMs }: ServiceMapProps) {
  const { t } = useI18n()
  const { at, routes, width, height } = useMemo(() => layoutServiceMap(map), [map])

  return (
    <div className="mb-2 max-h-72 overflow-auto rounded-well bg-surface-inset">
      <svg
        role="img"
        aria-label={t.trace.mapAria(map.stops.map((stop) => stop.name).join(', '))}
        viewBox={`0 0 ${width} ${height}`}
        className="mx-auto block w-full"
        // grows with the panel, but never so far that two stops fill the screen, nor so small
        // that the names stop being readable
        style={{ maxWidth: `${width * 1.25}px`, minWidth: `${width * 0.85}px` }}
      >
        {map.links.map((link) => (
          <LinkLine
            key={linkKey(link)}
            link={link}
            color={colorOf(link.from)}
            route={routes.get(linkKey(link))!}
            atMs={atMs}
          />
        ))}
        {map.stops.map((stop) => (
          <StopBox key={stop.name} stop={stop} color={colorOf(stop.name)} point={at.get(stop.name)!} atMs={atMs} />
        ))}
      </svg>
    </div>
  )
}
