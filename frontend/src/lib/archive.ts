import type { ArchiveSettings, StorageForecast } from '../types'
import { formatBytes } from './bytes'

/**
 * What the three numbers mean together, from the values currently in the form.
 *
 * They interact in ways three separate inputs cannot show: retention shorter than the
 * compression delay would compress a day to a file and delete it on the same pass, which the
 * API rejects — so say what will happen before the user finds out from a validation error.
 * Returns null while the form holds anything unparseable.
 */
export function describeArchiveTimeline(
  // only the two fields it reads: the size ceiling is a separate policy, not part of the
  // time story this line tells
  form: { compressAfterDays: string; retentionDays: string },
  t: {
    hot: (days: string) => string
    compressed: (from: string, to: string) => string
    deleted: (days: string) => string
    noArchiving: (days: string) => string
    retentionTooShort: string
  },
): { text: string; warning: boolean } | null {
  const compress = Number(form.compressAfterDays)
  const retention = Number(form.retentionDays)
  if (!Number.isFinite(compress) || !Number.isFinite(retention)) return null
  if (form.compressAfterDays === '' || form.retentionDays === '') return null

  if (compress <= 0) {
    return { text: t.noArchiving(String(retention)), warning: false }
  }
  if (retention < compress) {
    return { text: t.retentionTooShort, warning: true }
  }
  return {
    text: [
      t.hot(String(compress)),
      t.compressed(String(compress), String(retention)),
      t.deleted(String(retention)),
    ].join(' → '),
    warning: false,
  }
}

export const BYTES_PER_MB = 1024 * 1024

/** The smallest ceiling the server accepts. */
export const MIN_CEILING_BYTES = 64 * BYTES_PER_MB

/** The ceiling in the unit the form shows. A negative one is off, like 0. */
export function ceilingMb(settings: Pick<ArchiveSettings, 'maxDatabaseBytes'>): number {
  return Math.round(Math.max(0, settings.maxDatabaseBytes) / BYTES_PER_MB)
}

/** The server deletes nothing while a stored value is one of these (docs/archiving.md). */
function deletesNothing(stored: ArchiveSettings): boolean {
  return stored.retentionDays < 1 || stored.hydrationKeepDays < 1 || stored.compressAfterDays < 0
    || (stored.maxDatabaseBytes > 0 && stored.maxDatabaseBytes < MIN_CEILING_BYTES)
}

/**
 * The question to ask before saving settings that delete more than the stored ones do, or null
 * when they do not. A ceiling of 0 is no ceiling, so turning one on counts as lowering it.
 */
export function archiveLossQuestion(
  stored: ArchiveSettings,
  next: ArchiveSettings,
  t: {
    question: string
    retention: (days: string, storedDays: string) => string
    resumed: (days: string) => string
    ceiling: (mb: string) => string
    uncompressed: string
  },
): string | null {
  const losses: string[] = []
  const halted = deletesNothing(stored)
  if (halted) {
    losses.push(t.resumed(String(next.retentionDays)))
  } else if (next.retentionDays < stored.retentionDays) {
    losses.push(t.retention(String(next.retentionDays), String(stored.retentionDays)))
  }
  const hasCeiling = next.maxDatabaseBytes > 0
  if (hasCeiling && (halted || stored.maxDatabaseBytes <= 0 || next.maxDatabaseBytes < stored.maxDatabaseBytes)) {
    losses.push(t.ceiling(String(ceilingMb(next))))
  }
  // over the ceiling the server archives the days that are due and deletes the ones that are not
  const compressesLess = stored.compressAfterDays > 0
    && (next.compressAfterDays === 0 || next.compressAfterDays > stored.compressAfterDays)
  if (hasCeiling && compressesLess) {
    losses.push(t.uncompressed)
  }
  return losses.length > 0 ? [t.question, ...losses].join('\n\n') : null
}

/** Below this many days left, the countdown stops being background information. */
const FORECAST_WARNING_DAYS = 7

/**
 * The size ceiling as a date rather than a number.
 *
 * MaxDatabaseBytes says when the server starts dropping the oldest day; without this line the
 * operator sets a ceiling and then waits to be surprised by it. Everything here comes from the
 * sizes the hourly maintenance pass has already been recording, so a fresh install honestly
 * says it is still measuring instead of extrapolating from one reading.
 */
export function describeStorageForecast(
  forecast: StorageForecast,
  t: {
    measuring: string
    steady: (window: string) => string
    growing: (perDay: string, window: string) => string
    untilFull: (days: string) => string
    firstToGo: (day: string) => string
    atCeiling: string
    days: (value: string) => string
    underADay: string
    hours: (value: string) => string
  },
  locale: string,
): { text: string; warning: boolean } {
  const window = forecast.observedHours >= 48
    ? t.days(String(Math.round(forecast.observedHours / 24)))
    : t.hours(String(Math.round(forecast.observedHours)))

  if (forecast.status === 'measuring' || forecast.dailyGrowthBytes === null) {
    return { text: t.measuring, warning: false }
  }
  if (forecast.status === 'at-ceiling') {
    const dropped = forecast.oldestDay ? ` ${t.firstToGo(forecast.oldestDay)}` : ''
    return { text: `${t.atCeiling}${dropped}`, warning: true }
  }
  if (forecast.status === 'steady') {
    return { text: t.steady(window), warning: false }
  }

  const sentences = [t.growing(formatBytes(forecast.dailyGrowthBytes, locale), window)]
  if (forecast.daysUntilFull !== null) {
    sentences.push(t.untilFull(
      forecast.daysUntilFull < 1 ? t.underADay : t.days(String(Math.round(forecast.daysUntilFull))),
    ))
    if (forecast.oldestDay) {
      sentences.push(t.firstToGo(forecast.oldestDay))
    }
  }
  return {
    text: sentences.join(' '),
    warning: forecast.daysUntilFull !== null && forecast.daysUntilFull < FORECAST_WARNING_DAYS,
  }
}
