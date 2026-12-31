/**
 * The colour of a measured series, as opposed to the colour of a severity.
 *
 * Two rules run the charts and they do not conflict, because they apply to different marks:
 *
 *   BARS are neutral by default. A histogram counts things, and if every count had a colour a
 *   busy hour and a broken hour would look equally loud. Only Warning and above take a hue —
 *   see LEVEL_CHART in lib/levels.
 *
 *   LINES are named. A lane holding an average and a p95 has to say which is which, and two
 *   greys cannot; a tile's sparkline has to say what it is the shape of. So every measured
 *   series owns one hue and keeps it wherever it appears — the lane, the tile and the chip all
 *   draw p95 in the same violet, which is what lets a reader carry a series from one to another.
 *
 * These are CSS variable references rather than hex, like LEVEL_HEX: consumers set them as an
 * inline style or an SVG stroke, and pointing at the token keeps the palette in one file.
 */
export const SERIES = {
  /** How much arrived. */
  volume: 'var(--color-series-volume)',
  /** How long it took, on average. */
  avg: 'var(--color-series-avg)',
  /** How long it took for the slow tail — the one people actually feel. */
  p95: 'var(--color-series-p95)',
  /** How much failed. */
  errors: 'var(--color-series-errors)',
} as const

export type SeriesName = keyof typeof SERIES

/** One colour per service on a trace, given out in the order the request reached them. None is
 *  near Error's red, so a failed stop cannot be mistaken for a service that happens to be red. */
export const STOP_COLORS = [
  'var(--color-stop-1)',
  'var(--color-stop-2)',
  'var(--color-stop-3)',
  'var(--color-stop-4)',
  'var(--color-stop-5)',
  'var(--color-stop-6)',
] as const

/**
 * How a bar is painted: its own colour at the cap, fading to a little over half of itself at
 * the floor.
 *
 * A flat rectangle was the last mark in these charts that still looked like it came out of a
 * spreadsheet. The gradient reads as light falling from above — the same direction the canvas
 * and every plate in the app are lit from — and it is what makes a 4px column read as a solid
 * object rather than as a tick mark. One function, so a bar looks the same in the timeline, on
 * the Events histogram, in the Requests chart and in a table row's sparkline.
 */
export function barFill(color: string): string {
  return `linear-gradient(180deg, ${color} 0%, color-mix(in oklab, ${color} 58%, transparent) 100%)`
}

/**
 * The bloom under a bar that means trouble.
 *
 * Only Warning and above take it, which is the whole point: in a healthy window nothing glows,
 * so a bad hour is findable from across the room without reading a single label. Neutral bars
 * get nothing — a chart where everything glows is a chart where nothing does.
 */
export function barGlow(color: string): string {
  return `0 0 10px -2px ${color}`
}
