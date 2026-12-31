import { useEffect, useState } from 'react'

/** How long a replay takes, whatever the trace took: 3 ms and 3 s are equally unwatchable at
 *  their own speed. */
const REPLAY_MS = 6000

export interface Playback {
  /** Milliseconds into the trace; null while the whole of it is shown. */
  atMs: number | null
  playing: boolean
  toggle: () => void
  seek: (ms: number) => void
}

/** Moves a playhead across a trace of totalMs. Keep it in a component keyed by the trace, so
 *  opening another one starts over and cancels the frame that was due. */
export function usePlayback(totalMs: number): Playback {
  const [atMs, setAtMs] = useState<number | null>(null)
  const [playing, setPlaying] = useState(false)

  useEffect(() => {
    if (!playing) return
    let last: number | null = null
    let frame = requestAnimationFrame(function step(now) {
      const elapsed = last === null ? 0 : now - last
      last = now
      setAtMs((current) => Math.min(totalMs, (current ?? 0) + (elapsed / REPLAY_MS) * totalMs))
      frame = requestAnimationFrame(step)
    })
    return () => cancelAnimationFrame(frame)
  }, [playing, totalMs])

  // reaching the end is not a stop halfway: the trace goes back to being shown whole
  if (playing && atMs !== null && atMs >= totalMs) {
    setPlaying(false)
    setAtMs(null)
  }

  return {
    atMs,
    playing,
    toggle: () => setPlaying((current) => !current),
    seek: (ms) => {
      setPlaying(false)
      setAtMs(ms >= totalMs ? null : ms)
    },
  }
}
