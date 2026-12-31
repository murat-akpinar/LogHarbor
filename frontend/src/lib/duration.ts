/** 830 -> "830 ms", 4100 -> "4.1 s". A route's p95 can sit in either unit, and reading four
 *  digits of milliseconds next to three is how a slow one gets missed. */
export function formatDuration(ms: number | null, locale: string): string {
  if (ms === null) return '—'
  if (ms < 1000) return `${Math.round(ms).toLocaleString(locale)} ms`
  return `${(ms / 1000).toLocaleString(locale, { maximumFractionDigits: 1 })} s`
}

/** Seconds -> the coarsest unit that still reads honestly: 45s, 3m, 2h, 7d. */
export function formatLag(seconds: number, t: { s: string; m: string; h: string; d: string }): string {
  const value = Math.max(0, seconds)
  if (value < 60) return `${Math.round(value)}${t.s}`
  if (value < 3600) return `${Math.round(value / 60)}${t.m}`
  if (value < 86400) return `${Math.round(value / 3600)}${t.h}`
  return `${Math.round(value / 86400)}${t.d}`
}
