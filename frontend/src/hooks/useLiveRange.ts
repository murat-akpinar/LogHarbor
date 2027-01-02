import { createContext, useContext, useMemo } from 'react'
import { DEFAULT_PRESET, presetMinutes } from '../lib/timeRange'
import type { PresetKey } from '../lib/timeRange'

const DEFAULT_WINDOW_MS = presetMinutes(DEFAULT_PRESET) * 60 * 1000

export function iso(at: number): string {
  return new Date(at).toISOString()
}

/** The window as the picker models it: either end may be open. */
export interface OpenRange {
  from: string | undefined
  to: string | undefined
}

/**
 * A window that follows now, or two ends that hold still.
 *
 * Rolling carries its preset so every page can name it the same way ("Last 6 hours"); a width
 * brushed out of a chart has no preset and gets named by its two ends instead.
 */
export type ChosenWindow =
  | { kind: 'rolling'; minutes: number; preset: PresetKey | null }
  | {
      kind: 'fixed'
      from: string | undefined
      to: string | undefined
      /** The rolling window that a pause holds still: the reader has not asked for another one. */
      pausedFrom?: ChosenWindow
    }

export interface LiveRange {
  live: boolean
  /** Always a closed window: rate and percentile maths cannot work with an open end. */
  range: { from: string; to: string }
  /** Set while the window follows now, so the picker can name it rather than print two dates. */
  presetKey: PresetKey | null
  toggleLive: () => void
  /** Picking two ends by hand leaves live mode — a window that is not "now" contradicts it. */
  setRange: (next: OpenRange) => void
  /** A preset keeps rolling, so it does not leave live mode: it *is* "now", only wider. */
  setPreset: (key: PresetKey) => void
}

export interface TimeRangeStore {
  live: boolean
  chosen: ChosenWindow
  now: number
  toggleLive: () => void
  setRange: (next: OpenRange) => void
  setPreset: (key: PresetKey) => void
}

export const TimeRangeContext = createContext<TimeRangeStore | null>(null)

function useStore(): TimeRangeStore {
  const store = useContext(TimeRangeContext)
  if (!store) {
    throw new Error('useLiveRange must be used inside a TimeRangeProvider')
  }
  return store
}

/**
 * The shared window exactly as the picker holds it, either end possibly open.
 *
 * Events wants this one: it can search without bounds, and "all time" is a real answer there.
 * Every other page needs a closed window and takes useLiveRange below.
 */
export function useSharedRange(): {
  range: OpenRange
  /** The pick behind the range: the same object until the reader makes another one. */
  chosen: ChosenWindow
  setRange: (next: OpenRange) => void
  setPreset: (key: PresetKey) => void
  presetKey: PresetKey | null
  live: boolean
  toggleLive: () => void
} {
  const store = useStore()
  const range = useMemo<OpenRange>(() => {
    if (store.chosen.kind === 'fixed') return { from: store.chosen.from, to: store.chosen.to }
    return { from: iso(store.now - store.chosen.minutes * 60_000), to: iso(store.now) }
  }, [store.chosen, store.now])
  return {
    range,
    chosen: store.chosen,
    setRange: store.setRange,
    setPreset: store.setPreset,
    presetKey: store.chosen.kind === 'rolling' ? store.chosen.preset : null,
    live: store.live,
    toggleLive: store.toggleLive,
  }
}

/**
 * The shared window, closed at both ends, which is what every stats endpoint requires.
 *
 * An open end is pinned to the tick rather than to `Date.now()`: pinning to the wall clock
 * would put a new value in every query key on every render, and React Query would refetch
 * forever. An open start falls back to the default window for the same reason — a page that
 * has to draw a rate needs two bounds, whatever the picker happens to be showing.
 */
export function useLiveRange(): LiveRange {
  const store = useStore()
  const { range: open, setRange, setPreset, presetKey } = useSharedRange()

  const range = useMemo(() => {
    const end = open.to ?? iso(store.now)
    const start = open.from ?? iso(new Date(end).getTime() - DEFAULT_WINDOW_MS)
    return { from: start, to: end }
  }, [open.from, open.to, store.now])

  return { live: store.live, range, presetKey, toggleLive: store.toggleLive, setRange, setPreset }
}
