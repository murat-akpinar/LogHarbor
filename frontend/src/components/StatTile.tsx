import type { CSSProperties, ReactNode } from 'react'
import { InfoIcon, PageIcon } from './icons'
import type { PageIconName } from './icons'
import { TrendLine } from './Sparkline'
import { Card } from './ui/Card'
import { Delta } from './ui/Delta'
import { Skeleton } from './ui/States'
import { Tooltip } from './ui/Tooltip'
import { useI18n } from '../i18n'

const PLATE_CLASS = {
  accent: 'bg-accent/12 text-accent ring-1 ring-accent/20',
  error: 'bg-level-error/12 text-level-error ring-1 ring-level-error/20',
  warning: 'bg-level-warning/12 text-level-warning ring-1 ring-level-warning/20',
  info: 'bg-level-information/12 text-level-information ring-1 ring-level-information/20',
} as const

/**
 * How much of the tile the shape occupies along its floor, and the bottom padding that keeps
 * the text off it. The two have to be the same number: the shape is absolutely positioned, so
 * nothing reflows around it, and a floor taller than the padding runs straight under the delta.
 */
const TREND_HEIGHT = 'h-11'
const TREND_CLEARANCE = 'pb-11'

interface StatTileProps {
  label: string
  /** Already formatted: the tile does not know whether it holds events, seconds or a count. */
  value: string
  icon?: PageIconName
  plate?: keyof typeof PLATE_CLASS
  /** The figure's shape over the same window, drawn as a line. Omitted when it has none; empty while
   *  it is not known, which keeps its place. */
  trend?: number[]
  trendColor?: string
  /** Percent change against the previous window of equal length. */
  delta?: number | null
  /** The change is not known yet, which is not the same as having nothing to compare with. */
  isDeltaPending?: boolean
  /** For counts where more is worse (errors), so the arrow's colour tells the truth. */
  upIsBad?: boolean
  /** Position in the band: the tiles arrive left to right rather than all at once. */
  index?: number
  /**
   * What this figure measures and what it hides. A tile is a number and a word; the word cannot
   * carry "only events with an Elapsed property are timed at all", and that sentence is the
   * difference between reading the p95 and believing it.
   */
  help?: ReactNode
}

/**
 * One glanceable figure: what it is, what it reads now, the shape it took getting there, and
 * whether that is more or less than the window before it.
 *
 * The line matters as much as the number. A p95 of 240ms means nothing on its own; a p95 of
 * 240ms that has been climbing all hour is the thing worth knowing, and no single figure can
 * say it. So the shape is not an ornament tucked in a corner at 20px — it is the floor of the
 * tile, full width, edge to edge, drawn in the series' own colour with the wash under it. The
 * number sits above its own history rather than beside a thumbnail of it.
 *
 * The hairline along the top edge carries the same colour, which is what makes five tiles in a
 * row read as five different measurements instead of five copies of one card.
 *
 * A plate, not a well (2026-08-07). These five stand directly on the canvas — nothing encloses
 * them — and Panel is defined as what a card *becomes inside a SectionBlock*: black at 30%, cut
 * into a plate that is holding it. There was no plate here to cut into, so the tiles were black
 * on the canvas. It went unnoticed while the canvas carried a green and an indigo wash, which
 * showed through the 30% and passed for tinted glass; the moment that wash went neutral the
 * tiles read as five black boxes. Free-standing object -> Card.
 */
export function StatTile({
  label,
  value,
  icon,
  plate = 'accent',
  trend,
  trendColor,
  delta,
  isDeltaPending = false,
  upIsBad,
  index = 0,
  help,
}: StatTileProps) {
  const { t } = useI18n()
  const color = trendColor ?? 'var(--color-accent)'
  const hasTrend = trend !== undefined && trend.length > 0

  return (
    <Card
      className={`animate-rise group relative overflow-hidden px-4 pt-3 ${trend ? TREND_CLEARANCE : 'pb-4'}`}
      style={{ '--delay': `${index * 26}ms` } as CSSProperties}
    >
      {/* drawn even for a figure that has no shape, so a tile without one still belongs to the
          band rather than reading as an empty card that wandered in */}
      <span
        className="pointer-events-none absolute inset-x-0 top-0 h-px"
        style={{ background: `linear-gradient(90deg, ${color}, transparent 70%)` }}
        aria-hidden="true"
      />

      <p className="relative flex min-w-0 items-center gap-2 text-[0.625rem] font-semibold tracking-[0.12em] text-fg-muted uppercase">
        {icon && (
          <span
            className={`flex size-6 shrink-0 items-center justify-center rounded-md ${PLATE_CLASS[plate]}`}
            aria-hidden="true"
          >
            <PageIcon name={icon} className="size-3.5" />
          </span>
        )}
        <span className="truncate">{label}</span>
        {help && (
          <Tooltip content={help}>
            {/* the affordance stays quiet until the tile is approached: an explanation nobody
                needs should not compete with the number it sits beside */}
            <button
              type="button"
              aria-label={t.dashboard.help.explain}
              className="text-fg-subtle hover:text-fg focus-visible:ring-accent/40 flex cursor-help items-center rounded opacity-50 transition-opacity group-hover:opacity-100 focus-visible:opacity-100 focus-visible:ring-2 focus-visible:outline-none"
            >
              <InfoIcon />
            </button>
          </Tooltip>
        )}
      </p>

      {/* the tile's width decides whether the change gets a line of its own, and the line is there
          without one: with wrapping, the tile grew and shrank with its numbers */}
      <div className="@container relative mt-2">
        <div className="flex flex-col justify-between gap-x-3 @3xs:flex-row @3xs:items-baseline">
          <p className="tabular text-2xl font-semibold text-fg">{value}</p>
          {delta !== undefined && (
            <div className="min-h-4">
              {isDeltaPending ? <Skeleton className="h-3 w-24" /> : <Delta value={delta} upIsBad={upIsBad} />}
            </div>
          )}
        </div>
      </div>

      {/* full bleed, so the shape is the tile's floor rather than a thumbnail parked in a corner */}
      {hasTrend && (
        <TrendLine
          series={[{ values: trend, color }]}
          className={`pointer-events-none absolute inset-x-0 bottom-0 w-full ${TREND_HEIGHT}`}
          fill
        />
      )}
    </Card>
  )
}
