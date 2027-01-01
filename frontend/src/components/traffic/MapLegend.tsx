import type { ReactNode } from 'react'
import { STOP_COLORS } from '../../lib/series'
import { useI18n } from '../../i18n'

const FAILED = 'var(--color-level-error)'
const NEUTRAL = 'var(--color-fg-muted)'

const box = (x: number, width: number, color: string, dashed = false) => (
  <rect
    x={x} y={2} width={width} height={8} rx={2} fill="none"
    stroke={color} strokeWidth={1.5} strokeDasharray={dashed ? '3 2' : undefined}
  />
)

function Item({ sample, className = '', children }: { sample: ReactNode; className?: string; children: ReactNode }) {
  return (
    <li className={`flex items-center gap-1.5 ${className}`}>
      <svg width={24} height={12} aria-hidden="true" className="shrink-0">{sample}</svg>
      {children}
    </li>
  )
}

/** Only red and the green mark carry a judgement on this map, and nothing about violet or blue says so by itself. */
export function MapLegend() {
  const { t } = useI18n()
  return (
    <ul aria-label={t.traffic.legend} className="mt-2 flex flex-wrap gap-x-4 gap-y-1 text-xs text-fg-muted">
      <Item sample={box(1, 22, FAILED)}>
        <span><span className="text-level-error">✕</span> {t.traffic.legendFailed}</span>
      </Item>
      {/* the mark is text on the map too, so it needs no drawn sample */}
      <li><span className="text-accent">✓</span> {t.traffic.legendRecovered}</li>
      <Item sample={<>{box(1, 9, STOP_COLORS[0])}{box(14, 9, STOP_COLORS[1])}</>}>{t.traffic.legendColors}</Item>
      <Item sample={<path d="M1 6H23" stroke={NEUTRAL} strokeWidth={5} strokeLinecap="round" />}>
        {t.traffic.legendThick}
      </Item>
      <Item sample={box(1, 22, NEUTRAL, true)}>{t.traffic.legendDashed}</Item>
      {/* with reduced motion the map has no dots to explain */}
      <Item className="motion-reduce:hidden" sample={<circle cx={12} cy={6} r={4} fill="var(--color-fg)" />}>
        {t.traffic.legendDot}
      </Item>
    </ul>
  )
}
